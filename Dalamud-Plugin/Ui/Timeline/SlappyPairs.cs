using InstantEdit.Services;
using InstantEdit.Services.Actors;

namespace InstantEdit.Ui.Timeline;

/// <summary>An actor the Slappy popup offers: its game object index and name; <paramref name="You"/> for the actor the Timeline plays You on.</summary>
internal readonly record struct SlappyActor(int Index, string Name, bool You = false);

/// <summary>What the Slappy button and popup show: no button, a greyed one, the GPose note, the note that Slappy is off, or the form.</summary>
internal enum SlappyStage : byte
{
    Hidden,
    Greyed,
    OutsideGPose,
    Off,
    Form,
}

/// <summary>The action bar's Slappy button: whether it is drawn, whether it opens the popup, and its tooltip.</summary>
internal readonly record struct SlappyButton(bool Shown, bool Enabled, string Tooltip);

/// <summary>One of Slappy's pairs as the popup lists it: the giver's name and the receiver's spot ("your mouth", "Partner One's left hand").</summary>
internal readonly record struct SlappyRow(SlappyPair Pair, string Giver, string Target);

/// <summary>
/// The Slappy popup this frame: its stage, whether DPS is off, the actors on offer, the picks (null while unpicked or no longer
/// offered), why Add is off (null when it is on), Slappy's pairs, why Slappy refused the last Add and whether an actor was left out
/// for its body.
/// </summary>
internal sealed record SlappyPopup(SlappyStage Stage, bool DpsOff, IReadOnlyList<SlappyActor> Actors, SlappyActor? Giver, SlappyActor? Receiver,
    int Spot, string? AddBlocked, IReadOnlyList<SlappyRow> Rows, string? Refused, bool LeftOut);

/// <summary>
/// The Timeline's Slappy popup, which pairs actors for Slappy &amp; Grabby's GPose DPS through its IPC. The picks are kept by object
/// index, so a pick that leaves the offered actors (a despawn, You moving to another target) drops. The pairs are read each time
/// the popup is built, so pairs made in Slappy's own window show too. Only adult bodies are offered, and a pair whose actor turns into
/// another body goes (<see cref="DropUnfit"/>).
/// </summary>
/// <param name="inGPose">Whether GPose is on.</param>
/// <param name="actors">The actors on offer: You, then each spawned, shown partner.</param>
/// <param name="objectName">The game object's name at an index (<see cref="ActorLabels.You"/> for your character), for a pair with an actor not on offer; null when there is none.</param>
/// <param name="adult">Whether the actor at an index has an adult body (<see cref="SlappyBodies.At"/>); null while that can't be told.</param>
internal sealed class SlappyPairs(ISlappy slappy, Func<bool> inGPose, Func<IReadOnlyList<SlappyActor>> actors, Func<int, string?> objectName,
    Func<int, bool?> adult)
{
    /// <summary>Slappy keeps at most this many pairs.</summary>
    public const int MaxPairs = 16;

    /// <summary>The spots by Slappy's number.</summary>
    public static readonly string[] Spots = ["Vagina", "Anus", "Mouth", "Left hand", "Right hand"];

    public const string PickBoth = "Pick a giver and a receiver.";

    private int? giver, receiver;
    private int spot;
    private string? refused;

    public SlappyButton Button() => slappy.Availability switch
    {
        SlappyAvailability.NotInstalled => new SlappyButton(false, false, string.Empty),
        SlappyAvailability.NoIpc => new SlappyButton(true, false, "Update Slappy & Grabby to pair from here"),
        _ => new SlappyButton(true, true, "Pair actors in Slappy & Grabby."),
    };

    /// <summary>The popup now; out of the form's stage it reads nothing from Slappy but its availability.</summary>
    public SlappyPopup Popup()
    {
        var availability = slappy.Availability;
        if (availability != SlappyAvailability.Ready)
            return Empty(availability == SlappyAvailability.NotInstalled ? SlappyStage.Hidden : SlappyStage.Greyed);
        if (!inGPose())
            return Empty(SlappyStage.OutsideGPose);
        if (!slappy.Enabled)
            return Empty(SlappyStage.Off);
        var present = actors();
        var offered = present.Where(actor => adult(actor.Index) == true).ToArray();
        var pairs = slappy.Pairs();
        var pickedGiver = Find(offered, giver);
        var pickedReceiver = Find(offered, receiver);
        // A pick no longer on offer goes back to none, so a later actor in its slot isn't picked unseen.
        if (pickedGiver == null)
            giver = null;
        if (pickedReceiver == null)
            receiver = null;
        return new SlappyPopup(SlappyStage.Form, !slappy.DpsOn, offered, pickedGiver, pickedReceiver, spot,
            AddBlocked(pickedGiver, pickedReceiver, spot, pairs), [.. pairs.Select(pair => Row(pair, present, objectName))], refused,
            present.Any(actor => adult(actor.Index) == false));
    }

    /// <summary>
    /// Takes away every pair, made here or in Slappy, with an actor whose body isn't adult: its look may change after it was paired. An actor
    /// between two bodies is left alone. Each framework update, the popup open or not.
    /// </summary>
    public void DropUnfit()
    {
        if (!inGPose() || slappy.Availability != SlappyAvailability.Ready)
            return;
        foreach (var pair in slappy.Pairs())
            if (adult(pair.Giver) == false || adult(pair.Receiver) == false)
                slappy.Remove(pair);
    }

    public void PickGiver(int index)
    {
        giver = index;
        refused = null;
    }

    public void PickReceiver(int index)
    {
        receiver = index;
        refused = null;
    }

    public void PickSpot(int picked)
    {
        spot = Math.Clamp(picked, 0, Spots.Length - 1);
        refused = null;
    }

    /// <summary>Adds the picked pair when <paramref name="view"/>, this frame's popup, allows it; a refusal shows in the next popup.</summary>
    public void Add(SlappyPopup view)
    {
        if (view.Stage != SlappyStage.Form || view.AddBlocked != null || view.Giver is not { } from || view.Receiver is not { } to)
            return;
        refused = slappy.Add(new SlappyPair(from.Index, to.Index, view.Spot)) ? null : "Slappy didn't take that pair.";
    }

    public void Remove(SlappyPair pair) => slappy.Remove(pair);

    public void Clear()
    {
        slappy.Clear();
        refused = null;
    }

    public void TurnOn() => slappy.TurnOn();

    /// <summary>
    /// Why the picks can't be added (null when they can), as Slappy rules: an actor pairs with itself only by a hand, and at 16
    /// pairs only an add that replaces one of the giver's pairs fits (<see cref="Replaces"/>).
    /// </summary>
    internal static string? AddBlocked(SlappyActor? giver, SlappyActor? receiver, int spot, IReadOnlyList<SlappyPair> pairs)
    {
        if (giver is not { } from || receiver is not { } to)
            return PickBoth;
        if (from.Index == to.Index && !IsHand(spot))
            return "Only a hand can pair an actor with itself.";
        var added = new SlappyPair(from.Index, to.Index, spot);
        if (pairs.Count >= MaxPairs && !pairs.Any(pair => Replaces(added, pair)))
            return $"Slappy takes up to {MaxPairs} pairs.";
        return null;
    }

    /// <summary>
    /// Whether Slappy drops <paramref name="existing"/> when it adds <paramref name="added"/> (its DpsPoseAdd): every pair of the
    /// same giver, except the giver's other-hand pair on the same receiver when the new spot is a hand.
    /// </summary>
    internal static bool Replaces(SlappyPair added, SlappyPair existing) =>
        existing.Giver == added.Giver &&
        !(IsHand(added.Spot) && IsHand(existing.Spot) && existing.Spot != added.Spot && existing.Receiver == added.Receiver);

    public static bool IsHand(int spot) => spot is 3 or 4;

    public static string SpotName(int spot) => spot >= 0 && spot < Spots.Length ? Spots[spot] : $"Spot {spot}";

    /// <summary>A pair's row: names from the offered actors, else the game object's, else "Actor {index}"; You's spot is "your".</summary>
    internal static SlappyRow Row(SlappyPair pair, IReadOnlyList<SlappyActor> offered, Func<int, string?> objectName)
    {
        var giver = Name(pair.Giver, offered, objectName, out _);
        var receiver = Name(pair.Receiver, offered, objectName, out var you);
        var place = SpotName(pair.Spot).ToLowerInvariant();
        return new SlappyRow(pair, giver, you ? $"your {place}" : $"{receiver}'s {place}");
    }

    private static string Name(int index, IReadOnlyList<SlappyActor> offered, Func<int, string?> objectName, out bool you)
    {
        foreach (var actor in offered)
            if (actor.Index == index)
            {
                you = actor.You;
                return actor.Name;
            }
        var name = objectName(index);
        // Your character's other copy (the one outside GPose) is named You too.
        you = name == ActorLabels.You;
        return name is { Length: > 0 } ? name : $"Actor {index}";
    }

    private static SlappyActor? Find(IReadOnlyList<SlappyActor> offered, int? index)
    {
        foreach (var actor in offered)
            if (actor.Index == index)
                return actor;
        return null;
    }

    private SlappyPopup Empty(SlappyStage stage) => new(stage, false, [], null, null, spot, PickBoth, [], null, false);
}
