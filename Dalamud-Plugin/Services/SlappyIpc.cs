using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Services;

namespace InstantEdit.Services;

/// <summary>Whether Slappy &amp; Grabby can be paired from here: not installed or not loaded, loaded without the IPC this reads, or ready.</summary>
internal enum SlappyAvailability : byte
{
    NotInstalled,
    NoIpc,
    Ready,
}

/// <summary>One of Slappy's GPose DPS pairs: the giver's and receiver's game object indices and the spot (0 vagina to 4 right hand).</summary>
internal readonly record struct SlappyPair(int Giver, int Receiver, int Spot);

/// <summary>Slappy &amp; Grabby's GPose DPS pairs, as the Timeline's Slappy popup uses them. Nothing throws.</summary>
internal interface ISlappy
{
    SlappyAvailability Availability { get; }

    /// <summary>Whether Slappy's master switch is on; true when Slappy has no such call (an older build) or it can't be read.</summary>
    bool Enabled { get; }

    /// <summary>Whether Slappy's DPS is on (its own switch, not the master one); false when it can't be read.</summary>
    bool DpsOn { get; }

    void TurnOn();

    /// <summary>Slappy's pairs now; empty when they can't be read.</summary>
    IReadOnlyList<SlappyPair> Pairs();

    /// <summary>Adds the pair, or moves the giver's pair there: false when Slappy refused it or can't be reached.</summary>
    bool Add(SlappyPair pair);

    bool Remove(SlappyPair pair);

    void Clear();
}

/// <summary>
/// Slappy &amp; Grabby's IPC (InternalName GrabbySlappy). Nothing throws: without Slappy the pairs are empty and every call
/// does nothing, and any other error is logged. Call on the framework thread.
/// </summary>
internal sealed class SlappyIpc : ISlappy
{
    private const string InternalName = "GrabbySlappy";
    // The first IPC version with the pair calls.
    private const int ApiVersion = 1;
    // The installed plugins are looked up at most this often: the button asks every frame.
    private const long CheckEveryMs = 2000;

    private readonly IDalamudPluginInterface pi;
    private readonly IPluginLog log;
    private readonly ICallGateSubscriber<int> apiVersion;
    private readonly ICallGateSubscriber<bool> isEnabled;
    private readonly ICallGateSubscriber<bool> isOn;
    private readonly ICallGateSubscriber<object> turnOn;
    private readonly ICallGateSubscriber<List<(int, int, int)>> pairs;
    private readonly ICallGateSubscriber<int, int, int, bool> add;
    private readonly ICallGateSubscriber<int, int, int, bool> remove;
    private readonly ICallGateSubscriber<object> clear;
    private SlappyAvailability availability;
    // When the availability was last read; null before the first read.
    private long? checkedAt;
    // The calls whose last try threw, logged once until they work again.
    private readonly HashSet<string> failing = [];

    public SlappyIpc(IDalamudPluginInterface pi, IPluginLog log)
    {
        this.pi = pi;
        this.log = log;
        apiVersion = pi.GetIpcSubscriber<int>("GrabbySlappy.Api.Version");
        isEnabled = pi.GetIpcSubscriber<bool>("GrabbySlappy.IsEnabled");
        isOn = pi.GetIpcSubscriber<bool>("GrabbySlappy.Dps.IsOn");
        turnOn = pi.GetIpcSubscriber<object>("GrabbySlappy.Dps.TurnOn");
        pairs = pi.GetIpcSubscriber<List<(int, int, int)>>("GrabbySlappy.Dps.Pose.Pairs");
        add = pi.GetIpcSubscriber<int, int, int, bool>("GrabbySlappy.Dps.Pose.Add");
        remove = pi.GetIpcSubscriber<int, int, int, bool>("GrabbySlappy.Dps.Pose.Remove");
        clear = pi.GetIpcSubscriber<object>("GrabbySlappy.Dps.Pose.Clear");
    }

    public SlappyAvailability Availability
    {
        get
        {
            var now = Environment.TickCount64;
            if (checkedAt is not { } at || now - at >= CheckEveryMs)
            {
                checkedAt = now;
                availability = Read();
            }
            return availability;
        }
    }

    /// <summary>
    /// Not installed unless Slappy is loaded, also when the plugin list can't be read (no telling it is there); loaded, ready
    /// once its IPC version has the pair calls.
    /// </summary>
    private SlappyAvailability Read()
    {
        if (!Call(() => pi.InstalledPlugins.Any(plugin => plugin.IsLoaded && plugin.InternalName == InternalName), false, "list the installed plugins"))
            return SlappyAvailability.NotInstalled;
        return Call(() => apiVersion.HasFunction && apiVersion.InvokeFunc() >= ApiVersion, false, "read Slappy & Grabby's IPC version")
            ? SlappyAvailability.Ready
            : SlappyAvailability.NoIpc;
    }

    public bool Enabled => Call(() => !isEnabled.HasFunction || isEnabled.InvokeFunc(), true, "read whether Slappy is on");

    public bool DpsOn =>Call(() => isOn.InvokeFunc(), false, "read whether Slappy's DPS is on");

    public void TurnOn() => Call(() =>
    {
        turnOn.InvokeAction();
        return true;
    }, false, "turn Slappy's DPS on");

    public IReadOnlyList<SlappyPair> Pairs() =>
        Call<IReadOnlyList<SlappyPair>>(() => pairs.InvokeFunc()?.Select(pair => new SlappyPair(pair.Item1, pair.Item2, pair.Item3)).ToArray() ?? [],
            [], "read Slappy's pairs");

    public bool Add(SlappyPair pair) => Call(() => add.InvokeFunc(pair.Giver, pair.Receiver, pair.Spot), false, "add a Slappy pair");

    public bool Remove(SlappyPair pair) => Call(() => remove.InvokeFunc(pair.Giver, pair.Receiver, pair.Spot), false, "remove a Slappy pair");

    public void Clear() => Call(() =>
    {
        clear.InvokeAction();
        return true;
    }, false, "clear Slappy's pairs");

    /// <summary>
    /// Runs an IPC call: <paramref name="fallback"/> when Slappy isn't ready or the call throws. A throw is logged once until that
    /// call works again: the popup calls every frame.
    /// </summary>
    private T Call<T>(Func<T> call, T fallback, string what)
    {
        try
        {
            var result = call();
            failing.Remove(what);
            return result;
        }
        catch (IpcNotReadyError)
        {
            return fallback;
        }
        catch (Exception e)
        {
            if (failing.Add(what))
                log.Warning(e, $"Could not {what}.");
            return fallback;
        }
    }
}
