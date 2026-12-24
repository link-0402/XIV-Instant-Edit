using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Playback.Control.Default;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Types;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>
/// Shows bone layers on the GPose actor while it plays the clip: an uncompressed copy of the clip's
/// motion, cut or stretched and with the layers applied, the same samples a bake compresses, takes
/// the place of the clip's own binding in the actor's live Havok controls. The game plays and loops
/// the copy at its own length; the clip's timeline still plays its sounds and effects at their old
/// frames. No hooks: the game samples the edited motion
/// itself, so physics follows it as it will follow the saved file, and pause, seek and speed work
/// as for any clip (<see cref="LiveBindings"/>). Only GPose actors (index 200 and up)
/// are touched. Every swapped control is put back on Stop, when the actor leaves or GPose ends,
/// and on unload. A built copy is freed only after no control of the actor has held it for a while;
/// one that might still be held is left allocated rather than freed under the game. A copy is
/// never swapped in where the actor's skeleton lacks one of its tracks' bones.
/// Every call must come from the framework thread.
/// </summary>
internal sealed unsafe class MotionLiveDisplay : IDisposable
{
    private const int FirstGPoseIndex = 200;
    private const int MaximumPartials = 16;
    private const int MaximumControls = 256;
    // Framework updates a built copy stays allocated once no control holds it: the game may still
    // read a skeleton being taken down for a frame or two.
    private const int ReleaseUpdates = 300;
    // The same for a copy a newer one of the session replaced while its actor is there, whose controls
    // were all read this update. The game reads a control's binding only in its own animation update, and
    // every control that showed the copy moved to the newer one when it was swapped in, so a few updates
    // without any control holding it are enough. A drag builds copy after copy; keeping each for
    // ReleaseUpdates could hold gigabytes on a long clip.
    private const int ReplacedUpdates = 30;
    // Edits that keep changing (a drag) build a new copy at least this often, in milliseconds after the
    // last build ended, and sooner while the copies a drag replaced fit ReplacedBudget; the latest edits
    // always build in the end.
    internal static long BuildInterval(long copyBytes) => Math.Clamp(copyBytes / 100_000, 16, 100);
    // How many bytes of replaced copies, still allocated, a new build may add to without waiting for BuildInterval. Each
    // actor's display has its own: a 30 s clip's 6.6 MB copies then build back to back, a long clip's wait for its interval.
    internal const long ReplacedBudget = 128L << 20;

    /// <summary>
    /// Whether a new copy of <paramref name="nextBytes"/> may build now, with <paramref name="heldBytes"/> of replaced copies
    /// still allocated and <paramref name="sinceBuilt"/> milliseconds since the last build ended: at once while it fits
    /// <see cref="ReplacedBudget"/>, else once <see cref="BuildInterval"/> has passed.
    /// </summary>
    internal static bool MayBuild(long heldBytes, long nextBytes, long sinceBuilt) =>
        heldBytes == 0 || heldBytes + nextBytes <= ReplacedBudget || sinceBuilt >= BuildInterval(nextBytes);
    // The message when a copy has a track for a bone the actor's skeleton lacks.
    private const string SkeletonMismatch = "Your character's skeleton is missing bones that these layers move.";

    private readonly IFramework framework;
    private readonly IObjectTable objects;
    private readonly IClientState clientState;
    private readonly AnimationNative native;
    private readonly IPluginLog log;
    private readonly RuntimeCaptureCache bindings = new();
    // Every built copy still allocated; the session's current one among them.
    private readonly List<Built> built = [];
    private Session? session;
    private Task<Built?>? evaluation;
    private CancellationTokenSource? evaluationCancel;
    // The session's requested and shown edits, the running build's and the session it is for (a Stop and Start can come between its
    // last cancel check and the poll), and the error.
    private readonly LiveRequests<Edits> requests = new();
    // The clip the last build applied the layers to, lent to the next build (MotionClip.CloneInto) so a drag doesn't allocate one per
    // build; the running build holds it in lent alone, and it comes back when that build is polled, whatever its outcome.
    private MotionClip? spare;
    private StrongBox<MotionClip?>? lent;
    // When the last build ended (Environment.TickCount64), and the size of its samples.
    private long builtAt, builtBytes;
    private long updates;
    private bool disposed;

    /// <summary>
    /// What the display shows over the clip: its bone layers, the bones left out, its cuts and the length
    /// it plays at in timeline frames (0 for the clip's own), the partner tracks its link layers follow and the game's transitions its natural blends do. Two are the same when they
    /// hold the same arrays, cuts and tracks, as an unchanged document's do.
    /// </summary>
    private readonly record struct Edits(ImmutableArray<MotionLayer> Layers, ImmutableArray<string> Excluded, MotionCuts? Cuts = null, int Length = 0,
        MotionLinkSet? Links = null, TransitionGuides? Guides = null);

    /// <summary>
    /// Whether the display swaps in a copy: when the edits change the motion (link layers only with their partner's track in
    /// <paramref name="links"/>), or when the motion they apply to isn't the file the game plays (<paramref name="baseDiffers"/>, a
    /// motion from Blender), which shows only in a copy.
    /// </summary>
    internal static bool Copies(ImmutableArray<MotionLayer> layers, ImmutableArray<string> excluded, MotionCuts? cuts, int length, bool baseDiffers,
        MotionLinkSet? links = null) =>
        baseDiffers || MotionEvaluator.Changes(layers, links) || !excluded.IsDefaultOrEmpty || cuts is { Whole: false } || length != 0;

    /// <summary>
    /// Whether a playing binding's tracks and the decoded motion's agree as far as both go: a save leaves out unticked bones and bones
    /// still at the reference, and adds the bones its layers moved; a motion from Blender adds its own. A save puts its tracks in bone
    /// order (since 2026-12-05), so a playing binding in bone order fits whichever tracks it left out or added. A save from before, or of a
    /// <paramref name="partitioned"/> binding, which keeps its order, keeps the clip's tracks in order and adds its bones after them.
    /// </summary>
    internal static bool TracksFit(ReadOnlySpan<short> playing, ReadOnlySpan<short> decoded, bool partitioned = false)
    {
        if (!partitioned && InBoneOrder(playing))
            return true;
        // The playing tracks the decode has come in its order, decoded tracks a save left out skipped.
        var i = 0;
        for (var j = 0; i < playing.Length && j < decoded.Length; j++)
            if (playing[i] == decoded[j])
                i++;
        // Whatever follows is the bones a save added: none of them is a decoded track.
        for (; i < playing.Length; i++)
            if (decoded.Contains(playing[i]))
                return false;
        return true;
    }

    /// <summary>Whether <paramref name="tracks"/> name their bones in ascending order, as a save writes them.</summary>
    private static bool InBoneOrder(ReadOnlySpan<short> tracks)
    {
        for (var i = 1; i < tracks.Length; i++)
            if (tracks[i] <= tracks[i - 1])
                return false;
        return true;
    }

    /// <summary>
    /// Whether a playing binding is the clip: its tracks fit the decoded motion's, or <paramref name="own"/>, the clip's own
    /// file's, under a motion put in its place (imported, from Blender, a still pose), whose bake may lack a track the clip has.
    /// </summary>
    internal static bool TracksMatch(ReadOnlySpan<short> playing, ReadOnlySpan<short> decoded, ReadOnlySpan<short> own, bool partitioned = false) =>
        TracksFit(playing, decoded, partitioned) || !own.IsEmpty && TracksFit(playing, own, partitioned);

    /// <summary>For each of a copy's tracks, its place among the playing binding's tracks, or -1 when that binding has none for its bone.</summary>
    internal static int[] WeightSources(ReadOnlySpan<short> copy, ReadOnlySpan<short> playing)
    {
        var sources = new int[copy.Length];
        for (var i = 0; i < copy.Length; i++)
            sources[i] = playing.IndexOf(copy[i]);
        return sources;
    }

    /// <summary>What a swapped control held before: the clip's own binding and track weights.</summary>
    private struct Original
    {
        public nint Binding;
        public hkArray<byte> Weights;
    }

    private sealed class Session
    {
        public required ushort ObjectIndex { get; init; }
        public required nint Address { get; init; }
        public required ulong GameObjectId { get; init; }
        /// <summary>The fingerprint the clip goes by: swapped controls read as playing it.</summary>
        public required string Fingerprint { get; init; }
        /// <summary>
        /// Every fingerprint a control playing the clip may hold: the clip as captured, and after a save
        /// the saved file's or the file before it, whichever the game has loaded.
        /// </summary>
        public required IReadOnlySet<string> Accepted { get; init; }
        /// <summary>The clip's motion as decoded, which layers apply to.</summary>
        public required MotionClip Base { get; init; }
        /// <summary>The length a saved edit gave the clip's file, which may play instead (see <see cref="LengthFits"/>).</summary>
        public float? SavedDuration { get; init; }
        /// <summary>The decoded motion isn't the file the game plays (a motion from Blender): a copy shows even without edits.</summary>
        public bool BaseDiffers { get; init; }
        /// <summary>The clip's own skeleton when the decoded motion is a rebuild for another race's, or a repair; null otherwise.</summary>
        public SkeletonDescription? PlayedOn { get; init; }
        /// <summary>With <see cref="PlayedOn"/>, the playing binding's tracks: bones of that skeleton.</summary>
        public ImmutableArray<short> PlayedTracks { get; init; } = [];
        /// <summary>With <see cref="PlayedOn"/>, a repair onto the clip's own race's standard, which the game doesn't convert.</summary>
        public bool SameRace { get; init; }
        /// <summary>Under a motion put in the clip's place, the tracks of the clip's own file, which the game plays; empty otherwise.</summary>
        public ImmutableArray<short> OwnTracks { get; init; } = [];
        /// <summary>The copy to show, or null to show the clip's own motion.</summary>
        public Built? Current { get; set; }
        /// <summary>Swapped controls by address, with what they held.</summary>
        public Dictionary<nint, Original> Swapped { get; } = [];
    }

    /// <summary>One built copy of the clip: its samples, and an animation and binding per source binding.</summary>
    private sealed class Built
    {
        /// <summary>Owns the samples, the shells and the weights handed to controls.</summary>
        public required AnimationNative.Arena Arena { get; init; }
        public required short[] Tracks { get; init; }
        /// <summary>How many of a rebuild's tracks the clip's own skeleton has no bone for, which the copy leaves out.</summary>
        public int Missing { get; init; }
        /// <summary>How many bones a skeleton needs for every one of <see cref="Tracks"/>: one past the highest.</summary>
        public required int Bones { get; init; }
        public required int Frames { get; init; }
        /// <summary>The copy's length in seconds, which its animation plays at.</summary>
        public required float Duration { get; init; }
        public required int FloatTracks { get; init; }
        public required nint Transforms { get; init; }
        public required nint Floats { get; init; }
        /// <summary>The samples' size: the transforms and the float block.</summary>
        public long Bytes => (long)Frames * Tracks.Length * sizeof(hkQsTransformf) + (long)Frames * Math.Max(1, FloatTracks) * sizeof(float);
        /// <summary>Our binding for each source binding it was swapped in for.</summary>
        public readonly Dictionary<nint, nint> Shells = [];
        /// <summary>The update when no control held it any more; -1 while one may.</summary>
        public long ReleasedAt = -1;
        /// <summary>The session it was built for.</summary>
        public Session? Owner;
    }

    public MotionLiveDisplay(IFramework framework, IObjectTable objects, IClientState clientState, AnimationNative native, IPluginLog log)
    {
        this.framework = framework;
        this.objects = objects;
        this.clientState = clientState;
        this.native = native;
        this.log = log;
        this.framework.Update += OnUpdate;
    }

    /// <summary>Whether a clip is being shown with its layers, or waits to be.</summary>
    public bool Active => session != null;

    /// <summary>
    /// Whether layers are being applied for the display, or may be: a build runs, a newer set waits for one, or a build's fault waits
    /// for the next <see cref="Show"/> to say whether it is still the newest (see <see cref="LiveRequests{TEdits}"/>).
    /// </summary>
    public bool Building => requests.Building;

    /// <summary>How many of the actor's controls show the edited motion.</summary>
    public int Showing => session?.Swapped.Count ?? 0;

    /// <summary>Whether the controls show <paramref name="layers"/> with the partner tracks <paramref name="links"/> now, with nothing left to apply.</summary>
    public bool Shows(ImmutableArray<MotionLayer> layers, MotionLinkSet? links = null) =>
        session != null && evaluation == null && requests.Shown.Layers == layers && ReferenceEquals(requests.Shown.Links, links);

    /// <summary>Why the display stopped or can't show the edits; a build's fault only when it is the newest request's of the session.</summary>
    public string Error => requests.Error;

    /// <summary>How many bones of a rebuild the shown copy leaves out, the clip's own skeleton lacking them; 0 without a copy.</summary>
    public int Unshown => session?.Current?.Missing ?? 0;

    /// <summary>
    /// Starts showing <paramref name="layers"/> over <paramref name="decoded"/> on the GPose actor at
    /// <paramref name="actorIndex"/>, wherever it plays the clip: a binding with <paramref name="fingerprint"/>
    /// or one of <paramref name="alsoAccepted"/>, whose tracks begin with the decoded ones. The
    /// <paramref name="excluded"/> bones lose their tracks, as a save leaves them out. The motion is
    /// cut by <paramref name="cuts"/> and played <paramref name="length"/> timeline frames long (0 for
    /// the clip's own), before the layers, as a save cuts it. <paramref name="savedDuration"/> is the
    /// length of the file the game plays when a saved edit gave it another than the decoded motion's.
    /// <paramref name="baseDiffers"/> says the decoded motion isn't that file's at all (a motion from Blender, a rebuild).
    /// <paramref name="playedOn"/> is the clip's own skeleton when <paramref name="decoded"/> is rebuilt onto another race's, or repaired
    /// onto a standard of its own (<paramref name="sameRace"/>), and <paramref name="playedTracks"/> the playing binding's tracks on it:
    /// copies are handed back to it (see <see cref="LiveConversion"/>). <paramref name="links"/> are the partner tracks the link layers follow.
    /// <paramref name="ownTracks"/> are the tracks of the clip's own file when <paramref name="decoded"/> is a motion put in its place.
    /// </summary>
    public bool Start(ushort actorIndex, string fingerprint, IEnumerable<string> alsoAccepted, MotionClip decoded, ImmutableArray<MotionLayer> layers,
        ImmutableArray<string> excluded = default, MotionCuts? cuts = null, int length = 0, float? savedDuration = null, bool baseDiffers = false,
        SkeletonDescription? playedOn = null, ImmutableArray<short> playedTracks = default, bool sameRace = false, MotionLinkSet? links = null,
        ImmutableArray<short> ownTracks = default, TransitionGuides? guides = null)
    {
        RequireFrameworkThread();
        Stop();
        if (actorIndex < FirstGPoseIndex || !clientState.IsGPosing)
            return Fail("Enter GPose to show your edits live.");
        if (string.IsNullOrEmpty(fingerprint) || decoded.SourceTracks.IsEmpty)
            return Fail("Could not identify the clip.");
        if (objects[actorIndex] is not ICharacter { Address: not 0 } actor)
            return Fail("No character found for live edits.");
        session = new Session
        {
            ObjectIndex = actor.ObjectIndex, Address = actor.Address, GameObjectId = actor.GameObjectId,
            Fingerprint = fingerprint, Base = decoded, SavedDuration = savedDuration, BaseDiffers = baseDiffers,
            PlayedOn = playedOn, PlayedTracks = playedTracks.IsDefault ? [] : playedTracks, SameRace = sameRace,
            OwnTracks = ownTracks.IsDefault ? [] : ownTracks,
            Accepted = alsoAccepted.Append(fingerprint).Where(print => print.Length > 0).ToHashSet(StringComparer.Ordinal),
        };
        // Shown is what the controls hold: the clip's own motion, which a motion from Blender never is.
        requests.Begin(session, new([], []), baseDiffers ? new Edits(default, default, null, -1) : new([], []));
        Show(layers, excluded, cuts, length, links, guides);
        return true;
    }

    /// <summary>
    /// The layers to show, the bones left out, the cuts, the length in timeline frames (0 for the
    /// clip's own), the partner tracks the link layers follow (null: none) and the game's transitions natural blends follow (null: not loaded). A changed set is applied off the framework
    /// thread, then swapped in.
    /// </summary>
    public void Show(ImmutableArray<MotionLayer> layers, ImmutableArray<string> excluded = default, MotionCuts? cuts = null, int length = 0,
        MotionLinkSet? links = null, TransitionGuides? guides = null)
    {
        RequireFrameworkThread();
        if (session == null || layers.IsDefault)
            return;
        if (length == Frames(session.Base))
            length = 0;
        requests.Request(new Edits(layers, excluded.IsDefault ? [] : excluded, cuts, length, links, guides));
        Evaluate();
    }

    /// <summary>
    /// Swaps the shown copy into the controls a play just made. The game makes a play's control inside the play, and the update's own
    /// pass ran before it, so the clip's file showed for a frame: on a face at every one of its plays (measured 2026-12-02).
    /// </summary>
    public void TakePlayed()
    {
        RequireFrameworkThread();
        if (session is not { } current || !clientState.IsGPosing)
            return;
        try
        {
            var chara = Actor(current);
            if (chara != null)
                Attach(current, chara);
        }
        catch (Exception e)
        {
            // The next update's pass meets the same and ends the display with why.
            log.Warning(e, "The live motion display could not take a new play.");
        }
    }

    /// <summary>The clip's own length in timeline frames.</summary>
    private static int Frames(MotionClip clip) => (int)TimelineDocument.Frames(clip.Duration);

    /// <summary>Puts every swapped control back; the clip plays its own motion again.</summary>
    public void Stop()
    {
        RequireFrameworkThread();
        evaluationCancel?.Cancel();
        spare = null;
        if (session is not { } ending)
            return;
        var chara = Actor(ending);
        if (chara != null)
            Restore(ending, chara);
        else
            ending.Swapped.Clear();
        session = null;
        requests.End();
        foreach (var copy in built)
            if (copy.ReleasedAt < 0)
                copy.ReleasedAt = updates;
    }

    private void Evaluate()
    {
        if (session is not { } current || !requests.Wanted(out var edits))
            return;
        if (!Copies(edits.Layers, edits.Excluded, edits.Cuts, edits.Length, current.BaseDiffers, edits.Links))
        {
            // Nothing to change: the clip shows its own motion, and an older build's fault is gone.
            requests.NeedsNoBuild(edits);
            Swap(current, null);
            return;
        }
        // Each update tries again until the replaced copies fit the budget or the interval has passed.
        long held = 0;
        foreach (var copy in built)
            if (copy != current.Current)
                held += copy.Bytes;
        if (!MayBuild(held, builtBytes, Environment.TickCount64 - builtAt))
            return;
        evaluationCancel?.Dispose();
        evaluationCancel = new CancellationTokenSource();
        var token = evaluationCancel.Token;
        var decoded = current.Base;
        var (playedOn, playedTracks, sameRace) = (current.PlayedOn, current.PlayedTracks, current.SameRace);
        requests.Started(edits);
        var buffer = lent = new StrongBox<MotionClip?>(spare);
        spare = null;
        evaluation = Task.Run(() => (Built?)Build(decoded, edits.Layers, edits.Excluded, edits.Cuts, edits.Length, playedOn, playedTracks, sameRace,
            edits.Links, edits.Guides, buffer, token), token);
    }

    private void OnUpdate(IFramework _)
    {
        updates++;
        try
        {
            PollEvaluation();
            Evaluate();
            if (session is { } current)
            {
                var chara = Actor(current);
                if (chara == null)
                {
                    // The actor is gone with its controls, or GPose ended under it.
                    current.Swapped.Clear();
                    End(clientState.IsGPosing ? "Live edits stopped because the character left." : "Live edits stopped because GPose ended.");
                }
                else if (!clientState.IsGPosing)
                {
                    Restore(current, chara);
                    End("Live edits stopped because GPose ended.");
                }
                else
                    Attach(current, chara);
            }
            Release();
        }
        catch (Exception e)
        {
            log.Warning(e, "The live motion display failed.");
            try { Stop(); }
            catch (Exception stop) { log.Warning(stop, "Could not put the clip's own motion back."); }
            requests.Error = "Live edits stopped after an error.";
        }
    }

    private void PollEvaluation()
    {
        if (evaluation is not { IsCompleted: true } done)
            return;
        evaluation = null;
        // A session that ended keeps no buffer for the next one.
        spare = session != null ? lent?.Value : null;
        lent = null;
        builtAt = Environment.TickCount64;
        if (done.IsCanceled)
        {
            requests.Canceled();
            Evaluate();
            return;
        }
        if (done.IsFaulted)
        {
            // Shown only while it is the newest request's of this session (LiveRequests.Faulted).
            var error = done.Exception?.InnerException ?? done.Exception;
            requests.Faulted(error?.Message ?? "The edits could not be applied.");
            Evaluate();
            return;
        }
        var copy = done.Result!;
        builtBytes = (long)copy.Frames * copy.Tracks.Length * sizeof(hkQsTransformf);
        if (!requests.Built() || session is not { } current)
        {
            // Built from a session that ended: never shown, and a new session builds its own.
            copy.ReleasedAt = updates;
            built.Add(copy);
            Evaluate();
            return;
        }
        copy.Owner = current;
        built.Add(copy);
        Swap(current, copy);
        Evaluate();
    }

    /// <summary>Makes <paramref name="copy"/> the one shown (null: the clip's own motion) and moves every swapped control to it.</summary>
    private void Swap(Session current, Built? copy)
    {
        var previous = current.Current;
        current.Current = copy;
        if (previous != null && previous != copy && previous.ReleasedAt < 0)
            previous.ReleasedAt = updates;
        var chara = Actor(current);
        if (chara != null)
        {
            if (copy == null)
                Restore(current, chara);
            else
                Attach(current, chara);
        }
    }

    /// <summary>
    /// Swaps the current copy into every control of the actor that plays the clip and doesn't show it yet.
    /// A copy with a track for a bone the control's skeleton lacks is never swapped in: Havok would write
    /// that track outside the pose. The clip's own motion comes back and the session ends with why.
    /// </summary>
    private void Attach(Session current, Character* chara)
    {
        if (current.Current is not { } copy)
            return;
        var mismatch = false;
        ForEachControl(chara, (control, skeleton, resource) =>
        {
            if (mismatch)
                return;
            var binding = control->Binding.ptr;
            if (Holder((nint)binding) is { } holder)
            {
                // An older copy moves to the current one; a control nothing recorded keeps what it has.
                if (holder != copy && current.Swapped.TryGetValue((nint)control, out var before))
                {
                    if (copy.Bones > skeleton->Bones.Length)
                        mismatch = true;
                    else
                        Put(control, before, copy, current.Fingerprint);
                }
                return;
            }
            string print;
            try { print = bindings.BindingFingerprint(binding, skeleton, resource); }
            catch (InvalidDataException) { return; }
            if (!current.Accepted.Contains(print) ||
                !Fits(binding, current.Base, current.PlayedOn != null ? current.PlayedTracks : current.Base.SourceTracks, current.OwnTracks, current.SavedDuration))
                return;
            if (copy.Bones > skeleton->Bones.Length)
            {
                mismatch = true;
                return;
            }
            var original = new Original { Binding = (nint)binding, Weights = control->TransformTrackWeights };
            current.Swapped[(nint)control] = original;
            Put(control, original, copy, current.Fingerprint);
        });
        if (!mismatch)
            return;
        // Ended rather than tried again every update: Live stays off until it is turned on again.
        Restore(current, chara);
        End(SkeletonMismatch);
    }

    /// <summary>Puts back what every swapped control of the actor held.</summary>
    private void Restore(Session current, Character* chara)
    {
        ForEachControl(chara, (control, _, _) =>
        {
            if (Holder((nint)control->Binding.ptr) == null)
                return;
            if (current.Swapped.TryGetValue((nint)control, out var original))
            {
                control->Binding.ptr = (hkaAnimationBinding*)original.Binding;
                control->TransformTrackWeights = original.Weights;
            }
            else
                log.Warning("A control showed the edited motion without a record of what it held; its copy stays allocated.");
        });
        current.Swapped.Clear();
    }

    private void Put(hkaDefaultAnimationControl* control, Original original, Built copy, string fingerprint)
    {
        var shell = Shell(copy, (hkaAnimationBinding*)original.Binding, fingerprint);
        control->TransformTrackWeights = Weights(copy, original);
        control->Binding.ptr = shell;
        copy.ReleasedAt = -1;
    }

    /// <summary>
    /// The copy's animation and binding for one source binding: the source's metadata (blend hint,
    /// float tracks, partitions, root motion, annotations) borrowed, with the copy's tracks and samples.
    /// </summary>
    private hkaAnimationBinding* Shell(Built copy, hkaAnimationBinding* original, string fingerprint)
    {
        if (copy.Shells.TryGetValue((nint)original, out var made))
            return (hkaAnimationBinding*)made;
        var source = original->Animation.ptr;
        var animation = copy.Arena.Alloc<AnimationNative.Interleaved>();
        native.Initialize(animation, source);
        // The copy plays at its own length, which a cut or a new length changes; the game loops it there.
        animation->Animation.Duration = copy.Duration;
        animation->Animation.NumberOfTransformTracks = copy.Tracks.Length;
        var transforms = checked(copy.Frames * copy.Tracks.Length);
        var floats = checked(copy.Frames * copy.FloatTracks);
        // Havok must never free or grow these: the arena owns them.
        animation->Transforms = new hkArray<hkQsTransformf>
            { Data = (hkQsTransformf*)copy.Transforms, Length = transforms, CapacityAndFlags = unchecked((int)0x80000000) | transforms };
        animation->Floats = new hkArray<float>
            { Data = (float*)copy.Floats, Length = floats, CapacityAndFlags = unchecked((int)0x80000000) | floats };
        var binding = copy.Arena.BorrowBinding(original);
        binding->TransformTrackToBoneIndices = copy.Arena.Copy<short>(copy.Tracks);
        binding->Animation = new hkRefPtr<hkaAnimation> { ptr = &animation->Animation };
        copy.Shells[(nint)original] = (nint)binding;
        // Playback, seeking and the animation listener read this copy as the clip it stands for.
        LiveBindings.Set((nint)binding, (nint)original, fingerprint);
        return binding;
    }

    /// <summary>Track weights for the copy: the control's own for the bones it tracked, full for the tracks the layers added.</summary>
    private static hkArray<byte> Weights(Built copy, Original original)
    {
        if (original.Weights.Length == 0 || original.Weights.Data == null)
            return original.Weights;
        var binding = (hkaAnimationBinding*)original.Binding;
        var sources = WeightSources(copy.Tracks,
            new ReadOnlySpan<short>(binding->TransformTrackToBoneIndices.Data, binding->TransformTrackToBoneIndices.Length));
        var weights = copy.Arena.Array<byte>(copy.Tracks.Length);
        for (var i = 0; i < copy.Tracks.Length; i++)
            weights.Data[i] = sources[i] is var from and >= 0 && from < original.Weights.Length ? original.Weights.Data[from] : (byte)255;
        return weights;
    }

    /// <summary>
    /// Whether a playing clip <paramref name="playing"/> seconds long can be the decoded motion's: its length,
    /// or <paramref name="saved"/>'s, the length a saved edit of it gave its file (Edit again decodes the motion
    /// from before a cut or a new length while the game plays the saved file).
    /// </summary>
    internal static bool LengthFits(float playing, float decoded, float? saved) =>
        Math.Abs(playing - decoded) <= 1e-4f || saved is { } length && Math.Abs(playing - length) <= 1e-4f;

    /// <summary>
    /// Whether a playing binding is the clip the decode read, or a save of it: the same blend hint,
    /// float tracks and length (or <paramref name="saved"/>, a saved edit's), and tracks that agree with
    /// <paramref name="tracks"/> as far as both go (see <see cref="TracksFit"/>): the decoded ones, or a rebuild's playing ones;
    /// or <paramref name="own"/>, the clip's own file's under a motion put in its place (see <see cref="TracksMatch"/>).
    /// </summary>
    private static bool Fits(hkaAnimationBinding* binding, MotionClip decoded, ImmutableArray<short> tracks, ImmutableArray<short> own, float? saved)
    {
        var animation = binding->Animation.ptr;
        if (animation == null || binding->BlendHint.Storage != decoded.BlendHint ||
            animation->NumberOfFloatTracks != decoded.FloatTracks || !LengthFits(animation->Duration, decoded.Duration, saved))
            return false;
        return TracksMatch(new ReadOnlySpan<short>(binding->TransformTrackToBoneIndices.Data, binding->TransformTrackToBoneIndices.Length),
            tracks.AsSpan(), own.AsSpan(), binding->PartitionIndices.Length != 0);
    }

    /// <summary>The built copy whose binding <paramref name="binding"/> is, if any.</summary>
    private Built? Holder(nint binding)
    {
        foreach (var copy in built)
            foreach (var shell in copy.Shells.Values)
                if (shell == binding)
                    return copy;
        return null;
    }

    /// <summary>
    /// Frees built copies no control has held for <see cref="ReleaseUpdates"/> updates, or for
    /// <see cref="ReplacedUpdates"/> when the session's actor is there and a newer copy replaced it.
    /// While its actor is there, a copy any of the actor's controls still holds is kept, after its session ended too: a
    /// control <see cref="Restore"/> had no record of still plays it.
    /// </summary>
    private void Release()
    {
        if (built.Count == 0)
            return;
        var held = new HashSet<nint>();
        var present = false;
        foreach (var owner in built.Select(copy => copy.Owner).Append(session).Distinct())
        {
            var chara = owner != null ? Actor(owner) : null;
            if (chara == null)
                continue;
            present |= owner == session;
            ForEachControl(chara, (control, _, _) => held.Add((nint)control->Binding.ptr));
        }
        for (var i = built.Count - 1; i >= 0; i--)
        {
            var copy = built[i];
            if (copy == session?.Current)
                continue;
            if (copy.Shells.Values.Any(held.Contains))
            {
                copy.ReleasedAt = -1;
                continue;
            }
            if (copy.ReleasedAt < 0)
                copy.ReleasedAt = updates;
            // A copy no control ever held goes at once.
            var wait = present && copy.Owner == session ? ReplacedUpdates : ReleaseUpdates;
            if (copy.Shells.Count > 0 && updates - copy.ReleasedAt < wait)
                continue;
            foreach (var shell in copy.Shells.Values)
                LiveBindings.Remove(shell);
            copy.Arena.Dispose();
            built.RemoveAt(i);
        }
    }

    private void End(string status)
    {
        session = null;
        requests.End();
        evaluationCancel?.Cancel();
        spare = null;
        requests.Error = status;
        foreach (var copy in built)
            if (copy.ReleasedAt < 0)
                copy.ReleasedAt = updates;
    }

    private bool Fail(string error)
    {
        requests.Error = error;
        return false;
    }

    /// <summary>The session's actor while it is the same object, else null.</summary>
    private Character* Actor(Session current)
    {
        var actor = objects[current.ObjectIndex];
        return actor is ICharacter && actor.Address == current.Address && actor.GameObjectId == current.GameObjectId
            ? (Character*)actor.Address
            : null;
    }

    /// <summary>Every live control of every partial skeleton and both animated-skeleton buffers, once each.</summary>
    private static void ForEachControl(Character* chara, ControlVisitor visit)
    {
        var drawn = chara->GetCharacterBase();
        if (drawn == null || drawn->Skeleton == null)
            return;
        var skeleton = drawn->Skeleton;
        if (skeleton->PartialSkeletonCount is <= 0 or > MaximumPartials || skeleton->PartialSkeletons == null)
            return;
        var seen = new HashSet<nint>();
        for (var p = 0; p < skeleton->PartialSkeletonCount; p++)
        {
            var partial = &skeleton->PartialSkeletons[p];
            if (partial->SkeletonResourceHandle == null)
                continue;
            string? resource = null;
            for (var buffer = 0; buffer < 2; buffer++)
            {
                var animated = partial->GetHavokAnimatedSkeleton(buffer);
                if (animated == null || animated->Skeleton == null)
                    continue;
                try { AnimationNative.ValidateArray(animated->AnimationControls, MaximumControls, "animation controls"); }
                catch (InvalidDataException) { continue; }
                for (var i = 0; i < animated->AnimationControls.Length; i++)
                {
                    var control = animated->AnimationControls[i].Value;
                    if (control == null || control->Binding.ptr == null || control->Binding.ptr->Animation.ptr == null || !seen.Add((nint)control))
                        continue;
                    resource ??= partial->SkeletonResourceHandle->FileName.Utf8();
                    visit(control, animated->Skeleton, resource);
                }
            }
        }
    }

    private delegate void ControlVisitor(hkaDefaultAnimationControl* control, hkaSkeleton* skeleton, string resource);

    /// <summary>
    /// Cuts a copy of <paramref name="decoded"/> by <paramref name="cuts"/> to <paramref name="length"/>
    /// timeline frames when either changes it (0 keeps the clip's own length), applies
    /// <paramref name="layers"/> to it and lays the result out as an interleaved animation's samples: the
    /// clip's own tracks and a track for every bone the layers moved that had none, encoded with the
    /// clip's blend hint. The <paramref name="excluded"/> bones get no track, as in a saved file that
    /// leaves them out. With <paramref name="playedOn"/>, the result is handed back to that skeleton, the clip's own,
    /// with tracks in <paramref name="playedTracks"/>' terms, its translations kept when <paramref name="sameRace"/>
    /// (see <see cref="LiveConversion"/>). The link layers follow <paramref name="links"/>. Runs off the framework thread.
    /// </summary>
    private static Built Build(MotionClip decoded, ImmutableArray<MotionLayer> layers, ImmutableArray<string> excluded, MotionCuts? cuts,
        int length, SkeletonDescription? playedOn, ImmutableArray<short> playedTracks, bool sameRace, MotionLinkSet? links,
        TransitionGuides? guides, StrongBox<MotionClip?> buffer, CancellationToken token)
    {
        // The motion the layers apply to, and which tells the bones they moved: the clip's own, or as cut.
        var basis = cuts is { Whole: false } || length != 0
            ? MotionCutter.Apply(decoded, cuts ?? MotionCuts.WholeOf(Frames(decoded)), length == 0 ? Frames(decoded) : length, token, guides)
            : decoded;
        // Kept as the buffer before the race conversion below gives another clip.
        var edited = buffer.Value = basis.CloneInto(buffer.Value);
        MotionEvaluator.Apply(edited, layers, token, links);
        MotionEvaluator.FoldRoot(basis, edited);
        var left = new HashSet<int>();
        if (!excluded.IsDefaultOrEmpty)
        {
            var index = MotionEvaluator.Index(decoded.Skeleton);
            foreach (var name in excluded)
                if (index.TryGetValue(name, out var bone))
                    left.Add(bone);
        }
        // Bones the clip left to the reference that nothing moved lose their tracks, as in the saved file,
        // so they follow the rig that plays them rather than this skeleton's rest.
        var still = AnimationReferenceChannels.Still(edited, decoded.ReferenceFollowers);
        var tracks = new List<short>();
        for (var t = 0; t < decoded.SourceTracks.Length; t++)
            if (!left.Contains(decoded.SourceTracks[t]) && !still.Contains(decoded.SourceTracks[t]))
                tracks.Add(decoded.SourceTracks[t]);
        var tracked = decoded.SourceTracks.ToHashSet();
        for (var b = 0; b < edited.Bones; b++)
        {
            if (tracked.Contains((short)b) || left.Contains(b))
                continue;
            for (var i = 0; i < edited.Samples; i++)
                if (AnimationBakeRules.Changed(basis.Get(i, b), edited.Get(i, b)))
                {
                    tracks.Add(checked((short)b));
                    break;
                }
        }
        var missing = 0;
        var skeleton = decoded.Skeleton;
        if (playedOn != null)
        {
            // The game plays the clip's own binding and converts it for the actor's race: the copy is undone to match.
            (var onSource, _, missing) = LiveConversion.Tracks(decoded.Skeleton, playedOn, tracks, playedTracks);
            tracks = [.. onSource];
            edited = LiveConversion.ToSource(edited, playedOn, playedTracks, sameRace);
            skeleton = playedOn;
        }
        // In bone order, as a save writes them: the game finds the ear nodes it holds at rest for another race by their rank among the
        // tracked bones. A clip on a skeleton with partitions may be partitioned, and then keeps its order, as it does when saved.
        if (skeleton.Partitions.IsEmpty)
            tracks.Sort();
        token.ThrowIfCancellationRequested();
        var references = skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray();
        var arena = new AnimationNative.Arena();
        try
        {
            var transforms = arena.Alloc<hkQsTransformf>(checked(edited.Samples * tracks.Count));
            var floatCount = checked(edited.Samples * Math.Max(1, decoded.FloatTracks));
            var floats = arena.Alloc<float>(floatCount);
            for (var f = 0; f < edited.Samples; f++)
            {
                if ((f & 63) == 0)
                    token.ThrowIfCancellationRequested();
                for (var t = 0; t < tracks.Count; t++)
                    transforms[f * tracks.Count + t] = Havok(AnimationRetarget.Encode(edited.Get(f, tracks[t]), references[tracks[t]], decoded.BlendHint));
            }
            // The copy's own float samples: a cut copy has as many as its frames, not the clip's.
            if (edited.TrackFloats is { } values)
                values.AsSpan(0, Math.Min(values.Length, floatCount)).CopyTo(new Span<float>(floats, floatCount));
            return new Built
            {
                Arena = arena, Tracks = [.. tracks], Missing = missing, Bones = tracks.Count == 0 ? 0 : tracks.Max() + 1,
                Frames = edited.Samples, Duration = edited.Duration, FloatTracks = decoded.FloatTracks,
                Transforms = (nint)transforms, Floats = (nint)floats,
            };
        }
        catch
        {
            arena.Dispose();
            throw;
        }
    }

    private static hkQsTransformf Havok(MotionTransform t)
    {
        hkQsTransformf value = default;
        value.Translation.X = t.Position.X; value.Translation.Y = t.Position.Y; value.Translation.Z = t.Position.Z;
        value.Rotation.X = t.Rotation.X; value.Rotation.Y = t.Rotation.Y; value.Rotation.Z = t.Rotation.Z; value.Rotation.W = t.Rotation.W;
        value.Scale.X = t.Scale.X; value.Scale.Y = t.Scale.Y; value.Scale.Z = t.Scale.Z;
        return value;
    }

    private void RequireFrameworkThread()
    {
        if (!framework.IsInFrameworkUpdateThread)
            throw new InvalidOperationException("The live motion display must run on the framework thread.");
    }

    /// <summary>
    /// Puts the clip's own motion back while the actor is there, then frees every copy no control can
    /// hold any more. A copy that might still be held is left allocated: a leak, never a crash.
    /// </summary>
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        framework.Update -= OnUpdate;
        evaluationCancel?.Cancel();
        try
        {
            if (framework.IsInFrameworkUpdateThread)
                Teardown();
            else
                framework.RunOnFrameworkThread(Teardown).Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not put the clip's own motion back while unloading.");
        }
    }

    private void Teardown()
    {
        if (session is { } current)
        {
            var chara = Actor(current);
            if (chara != null)
                Restore(current, chara);
            session = null;
            requests.End();
        }
        foreach (var copy in built.ToArray())
        {
            // Only a copy no control has held for a while is freed. One shown recently stays
            // allocated: the game reads it without any of this plugin's code, so a leak is safe.
            if (copy.Shells.Count > 0 && (copy.ReleasedAt < 0 || updates - copy.ReleasedAt < ReleaseUpdates))
            {
                log.Warning("A live motion copy may still be read by the game; it stays allocated.");
                continue;
            }
            foreach (var shell in copy.Shells.Values)
                LiveBindings.Remove(shell);
            copy.Arena.Dispose();
            built.Remove(copy);
        }
    }
}
