using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services;

/// <summary>
/// A modpack built without the build window, for XIV Bridge's build tool: a session and builds of its own over
/// settings that are kept in memory only, so the user's draft, author and other settings are never read back
/// or written. It starts with the user's author, version and website. Driven once per frame by
/// <see cref="StudioHost.Draw"/>, as the build window drives the draft: finished fits go in and a finished build
/// is told to Penumbra. Its builds never open the new mod in a window. Gone when the plugin unloads.
/// </summary>
internal sealed class ScriptedBuild
{
    public ScriptedBuild(StudioHost host)
    {
        var mine = host.Configuration;
        Settings = new StudioSettings
        {
            MaterialLinkLayout = 1,   // nothing older to convert
            OptionCopyLayout   = 1,
            ModAuthor          = mine.ModAuthor,
            ModVersion         = mine.ModVersion,
            ModWebsite         = mine.ModWebsite,
        };
        Pack   = new PortSession(host, new DraftStore(Settings, () => Builds!.ForgetReport()));   // Builds is assigned on the next line; the callback runs later
        Builds = new BuildController(host, Pack);
    }

    /// <summary>The modpack's settings: never attached to the plugin's save.</summary>
    public StudioSettings Settings { get; }

    public PortSession Pack { get; }

    public BuildController Builds { get; }

    /// <summary>Called once per frame from the render thread.</summary>
    public void Update()
    {
        Pack.ApplyFinishedFit();
        Builds.Update();
        Pack.FlushIfDue();
    }
}
