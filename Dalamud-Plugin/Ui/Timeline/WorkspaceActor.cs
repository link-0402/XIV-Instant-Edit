using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using InstantEdit.Services.Actors;
using InstantEdit.Services.Animations.Preview;

namespace InstantEdit.Ui.Timeline;

/// <summary>Which workspace the GPose target shows, and which actor yours acts on.</summary>
internal static class WorkspaceChoice
{
    /// <summary>A targeted partner (spawned or still spawning) shows its own workspace; anything else, or no GPose, shows yours.</summary>
    public static WorkspaceKey Shown(bool gposing, ushort? targetIndex, Func<ushort, Guid?> presetAt) =>
        gposing && targetIndex is { } index && presetAt(index) is { } preset ? new WorkspaceKey(preset) : WorkspaceKey.Self;

    /// <summary>
    /// Your workspace's actor in GPose: the target when it is a GPose character (200 and up) that is no partner, such as a
    /// Brio actor, else your posed character at <paramref name="posed"/> when it is there; null out of GPose.
    /// </summary>
    public static ushort? SelfIndex(bool gposing, ushort? targetIndex, Func<ushort, Guid?> presetAt, ushort? posed)
    {
        if (!gposing)
            return null;
        if (targetIndex is { } index && index >= AnimationPlayback.FirstGPoseIndex && presetAt(index) == null)
            return index;
        return posed;
    }

    /// <summary>
    /// One actor on the play bar for <see cref="LiveScene"/>: whether Live is on there, whether its Live ended with an error,
    /// whether Live comes back there by itself (a preview building, which Live runs over again once it is built), and whether a
    /// save that has ended turned its Live off (<see cref="SaveFooter.LiveAfterSave"/>); for <see cref="OutsidePlayEndsLive"/>, whether Live comes
    /// back over a build (<see cref="Relives"/>) or once the save running there ends (<see cref="KeptBySave"/>); and whether the join leaves it out
    /// (<see cref="Held"/>, <see cref="JoinHeld"/>).
    /// </summary>
    public readonly record struct LiveActor(WorkspaceKey Key, bool Live, bool Failed, bool ComesBack, bool Resumes = false, bool Relives = false,
        bool KeptBySave = false, bool Held = false);

    /// <summary>
    /// Live is one state for every actor on the play bar. While it is on for any actor, each actor where it is off comes on as soon as it
    /// can (<c>Join</c>): one a save, a reload or another clip ended it on, one new on the play bar, one that couldn't come on yet. An
    /// actor whose Live ended with an error since the last update (live in <paramref name="wasLive"/>, failed now) ends it for every
    /// actor (<c>EndAll</c>), so no actor stays off on its own, also when it was the last one live: no save's Live comes back after it.
    /// While Live is on for no actor, only an actor whose Live a save turned off comes on again once that save ended (a lone actor, or
    /// every actor after Save every actor). An actor the join holds (<see cref="LiveActor.Held"/>) isn't joined either way.
    /// </summary>
    public static (bool EndAll, HashSet<WorkspaceKey> Join) LiveScene(IReadOnlySet<WorkspaceKey> wasLive, IReadOnlyList<LiveActor> now)
    {
        if (now.Any(actor => !actor.Live && actor.Failed && wasLive.Contains(actor.Key)))
            return (true, []);
        if (!now.Any(actor => actor.Live))
            return (false, [.. now.Where(actor => actor.Resumes && !actor.Live && !actor.ComesBack && !actor.Held).Select(actor => actor.Key)]);
        return (false, [.. now.Where(actor => !actor.Live && !actor.ComesBack && !actor.Held).Select(actor => actor.Key)]);
    }

    /// <summary>
    /// An outside play (the Physics window's walk or run, the loader's play) that ended an actor's Live (<paramref name="endedLive"/>) ends
    /// it on every actor of <paramref name="now"/>, the play bar's actors after it, so <see cref="LiveScene"/> has none to join at the next
    /// update (cell 23, user 2026-11-26): owed while any actor is Live, or its Live is off but comes back by itself (Live over a preview being
    /// built, <see cref="LiveActor.Relives"/>; a save that turned it off and ended, <see cref="LiveActor.Resumes"/>, or still runs,
    /// <see cref="LiveActor.KeptBySave"/>, review LM1), which would bring Live back and the next join take the playback from that play (review
    /// R-F2): Live goes off on every actor, and their coming back with it. An
    /// outside play that ended no Live ends nothing: a loader pick waiting for its clip (<see cref="LiveActor.ComesBack"/>) while another actor
    /// is Live joins Live as before. Whether that is owed now.
    /// </summary>
    public static bool OutsidePlayEndsLive(bool endedLive, IReadOnlyList<LiveActor> now) =>
        endedLive && now.Any(actor => actor.Live || actor.Relives || actor.Resumes || actor.KeptBySave);

    /// <summary>
    /// Whether an outside play on a workspace's playback or actor ends a Live there, for <see cref="OutsidePlayEndsLive"/>: its Live on, or off and
    /// coming back by itself (over a preview being built, <paramref name="relives"/>; after a save that ended, <paramref name="resumes"/>; a save
    /// running that turned it off, <paramref name="keptBySave"/>), which would come back over that play (review R-F2, F2).
    /// </summary>
    public static bool EndedByOutsidePlay(bool liveOn, bool relives, bool resumes, bool keptBySave) => liveOn || relives || resumes || keptBySave;

    /// <summary>
    /// Whether Live going off for every actor on the play bar (<paramref name="off"/>: the Live toggle turned off, or an error that ended it for
    /// all) also forgets every actor's Live coming back over a build (<see cref="LiveActor.Relives"/>; a face on its own waiting to build with
    /// Live over it, <see cref="LiveActor.ComesBack"/>), as an outside play forgets it: else that Live comes back once its build ends, and the
    /// join brings it back on every actor (review M1). Turning Live on forgets nothing.
    /// </summary>
    public static bool ReliveForgotten(bool off, IReadOnlyList<LiveActor> now) => off && now.Any(actor => actor.Relives || actor.ComesBack);

    /// <summary>
    /// Whether the join leaves an actor out (<c>Held</c>) and whether its mark is kept (<c>Kept</c>): the join turned Live on there
    /// (<paramref name="pressed"/>, a face opened on its own, whose Live comes on only over a build), its build ran
    /// (<paramref name="built"/>) and Live didn't come on, with no build running or coming back over (<paramref name="comesBack"/>): the
    /// build failed, and pressing it again every update would only build it again (review LM3). Kept while it is the same clip and document
    /// (<paramref name="sameClip"/>) and Live isn't on; the user's own press forgets it. A press whose build never ran (refused while its
    /// sounds or effects are read, or behind another edit) holds nothing, so it is pressed again and Live comes on once that clears.
    /// </summary>
    public static (bool Held, bool Kept) JoinHeld(bool pressed, bool built, bool sameClip, bool liveOn, bool comesBack)
    {
        var kept = pressed && sameClip && !liveOn;
        return (kept && built && !comesBack, kept);
    }

    /// <summary>
    /// Whether a save in another workspace than <paramref name="self"/> waits for its stop's redraw (<see cref="SaveFooter.WaitsForBody"/>):
    /// this workspace's builds and saves then wait as behind a running edit (cell 14, Review Focus 4). Its own doesn't count.
    /// </summary>
    public static bool SaveHolds(WorkspaceKey self, IEnumerable<(WorkspaceKey Key, bool Waits)> saves)
    {
        foreach (var (key, waits) in saves)
            if (waits && key != self)
                return true;
        return false;
    }

    /// <summary>
    /// The clip a save turned Live off on (<see cref="SaveFooter.LiveAfterSave"/>) once a clip with the key <paramref name="read"/> was read:
    /// kept while it is that clip (the save's own re-read keeps the key), forgotten when another opened. The timeline a library save went
    /// Back to by itself (<paramref name="back"/>, Use on this event) takes it over: Live comes on there once it is read.
    /// </summary>
    public static string? SaveLiveAfterRead(string? kept, string read, bool back = false) => kept != null && (kept == read || back) ? read : null;

    /// <summary>
    /// Whether a save's Live had its chance right after the save and didn't come on, so it is forgotten: the window from the save's start
    /// passed (its task ended, not <paramref name="saving"/>; nothing holds the clip read-only as Live's toggle reads it, its re-read included,
    /// not <paramref name="held"/>; the character <paramref name="back"/>, shown with playback available or the save's wait for it given up; the
    /// clip's skeleton not being matched again, not <paramref name="matching"/>), after the join tried to turn Live on, and Live is not on or
    /// coming back (<paramref name="liveOn"/>). A refusal inside the window ("Wait for the save to finish.", "The character is not drawn.", the
    /// skeleton not known yet, past this clip's end in the play group) doesn't count.
    /// </summary>
    public static bool SaveLiveLapsed(bool saving, bool held, bool back, bool matching, bool liveOn) =>
        !saving && !held && back && !matching && !liveOn;
}

/// <summary>The actors the workspaces' playbacks act on.</summary>
internal static class WorkspaceActors
{
    /// <summary>Your workspace: <see cref="WorkspaceChoice.SelfIndex"/> in GPose; the bone reads fall back to your own character.</summary>
    public static PlaybackActor Self(IObjectTable objects, IClientState clientState, ITargetManager targets, Func<ushort, Guid?> presetAt)
    {
        ICharacter? GPose()
        {
            var target = targets.GPoseTarget is ICharacter { Address: not 0 } character ? character.ObjectIndex : (ushort?)null;
            return WorkspaceChoice.SelfIndex(clientState.IsGPosing, target, presetAt, Posed(objects)) is { } index &&
                   objects[index] is ICharacter { Address: not 0 } actor ? actor : null;
        }
        return new PlaybackActor(GPose, () => (IGameObject?)GPose() ?? objects.LocalPlayer);
    }

    /// <summary>Your posed character's index, or null when it isn't there.</summary>
    public static ushort? Posed(IObjectTable objects) => objects[YourCopy.Index] is ICharacter { Address: not 0 } posed ? posed.ObjectIndex : null;

    /// <summary>A partner's workspace: its preset's actor once it is Ready in GPose, else none, for plays and reads alike.</summary>
    public static PlaybackActor Partner(Guid preset, PartnerService partners, IObjectTable objects, IClientState clientState)
    {
        ICharacter? Actor() =>
            clientState.IsGPosing && partners.Find(preset) is { Stage: PartnerStage.Ready } view &&
            objects[view.ObjectIndex] is ICharacter { Address: not 0 } actor ? actor : null;
        return new PlaybackActor(Actor, () => Actor());
    }
}
