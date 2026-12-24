using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>Whether a link layer follows its partner now, and why not.</summary>
internal enum LinkState : byte
{
    /// <summary>It follows the partner's bone.</summary>
    On,
    /// <summary>The partner's workspace has no clip ready.</summary>
    NotOpen,
    /// <summary>The partner's workspace has another clip open than the one the link names.</summary>
    OtherClip,
    /// <summary>The partner isn't drawn: despawned or still spawning.</summary>
    Despawned,
    /// <summary>Links only work in GPose, where the actors' sizes can be read.</summary>
    OutOfGPose,
    /// <summary>The partner's preset was deleted.</summary>
    PartnerGone,
    /// <summary>The partner's skeleton has no bone of the link's partner bone's name.</summary>
    NoBone,
    /// <summary>The partner's clip couldn't be read for the link.</summary>
    Unreadable,
    /// <summary>This clip's own motion is still being read.</summary>
    Reading,
    /// <summary>This actor isn't drawn: despawned or still spawning.</summary>
    SelfDespawned,
    /// <summary>The link points at its own workspace, as a layer pasted from another workspace can.</summary>
    ItsOwnClip,
    /// <summary>This clip's own motion couldn't be read.</summary>
    SelfUnreadable,
    /// <summary>
    /// It follows the partner's last edit: the partner's save baked its layers in, and it has none since, so the link keeps the
    /// last track it had (see <see cref="LinkCandidate.Baked"/>).
    /// </summary>
    Frozen,
}

/// <summary>
/// What a workspace shows the others' links: its key, its actor's name, the open clip's game path and binding, the clip as it
/// plays (cut and stretched, the basis Live builds from), the document (its reference is its revision), whether edits wait now,
/// the actor's drawn size, null while it isn't drawn, the skin openings read from the actor's drawn body for penetration layers, null
/// while none is read, and whether a read of them runs. <paramref name="Fixes"/> are the body tracks its Fix clipping layers follow, added by
/// <see cref="PartnerLinks"/>, null without any. Built on the framework thread; immutable.
/// </summary>
internal sealed record LinkView(WorkspaceKey Key, string Name, string GamePath, int Binding, MotionClip Played, TimelineDocument Document,
    bool ReadOnly, float? Size, BodyOpenings? Openings = null, bool OpeningsPending = false, MotionLinkSet? Fixes = null);

/// <summary>
/// What follows a partner track: a link layer, a look-at layer (<see cref="MotionLooks.AsLink"/>), a pin on a partner's bone
/// (<see cref="MotionPins.AsLink"/>), a penetration layer's giving or receiving side (<see cref="MotionPenetrations.AsLink"/>), an
/// impact layer a partner hits (<see cref="MotionImpacts.AsLink"/>), or a Fix clipping layer that keeps out of a partner's body
/// (<see cref="ClipPartners.AsLink"/>).
/// </summary>
internal enum LinkFollow : byte
{
    Link,
    Look,
    Pin,
    Giving,
    Receiving,
    Impact,
    Clipping,
}

/// <summary>
/// What a link's track is built from: the partner's document and played clip, compared by reference, and the link, the size ratio
/// (partner over this actor), this workspace's preset (null for You) and what follows the track (<see cref="LinkFollow"/>: a look's, a
/// pin's or a giving side's reads <see cref="MotionLooks.PartnerOwn"/>), compared by value. A receiving side's track also reads this
/// side's own layers <paramref name="OwnMotion"/> (compared layer by layer by reference, penetration layers left out, so a spread
/// changed on this side builds nothing), its played clip <paramref name="OwnPlayed"/> (by reference), the opening
/// <paramref name="Target"/> and its clip's game path <paramref name="OwnClip"/> and binding <paramref name="OwnBinding"/>, which the
/// partner's giving layer has to name. A giving or receiving side's inputs carry the opening's <paramref name="Target"/> and her skin
/// opening <paramref name="Skin"/> (compared by content), null while her body isn't read. A Fix clipping layer's carry the partner's
/// measured body <paramref name="Body"/> (by reference). A link's, look's, pin's or impact's carry the tracks the partner's own Fix clipping
/// layers follow, <paramref name="Fixes"/> (track by track by reference), so they follow its hands as corrected. Equal inputs give the same track.
/// </summary>
internal sealed record LinkInputs(TimelineDocument PartnerDocument, MotionClip Played, MotionLink Link, float Ratio, Guid? Self, LinkFollow Follow = LinkFollow.Link,
    ImmutableArray<MotionLayer> OwnMotion = default, MotionClip? OwnPlayed = null, PenetrationTarget Target = default, string? OwnClip = null, int OwnBinding = 0,
    SkinPoint? Skin = null, ClipBody? Body = null, MotionLinkSet? Fixes = null)
{
    public bool Equals(LinkInputs? other) =>
        other is not null && (ReferenceEquals(this, other) ||
            ReferenceEquals(PartnerDocument, other.PartnerDocument) && ReferenceEquals(Played, other.Played) && SameLink(Link, other.Link) &&
            Ratio.Equals(other.Ratio) && Self == other.Self && Follow == other.Follow && Target == other.Target &&
            ReferenceEquals(OwnPlayed, other.OwnPlayed) && SameOwn(OwnMotion, other.OwnMotion) &&
            string.Equals(OwnClip, other.OwnClip, StringComparison.Ordinal) && OwnBinding == other.OwnBinding && Equals(Skin, other.Skin) &&
            ReferenceEquals(Body, other.Body) && SameFixes(Fixes, other.Fixes));

    /// <summary>Whether both hold the same track instances: a rebuild to the same content keeps its instance (<see cref="PartnerLinks"/>).</summary>
    private static bool SameFixes(MotionLinkSet? a, MotionLinkSet? b) => ReferenceEquals(a, b) ||
        a != null && b != null && a.Tracks.Count == b.Tracks.Count && a.Tracks.All(pair => ReferenceEquals(b.For(pair.Key), pair.Value));

    // The own layers and the fixes' tracks are left out: equal inputs still hash the same.
    public override int GetHashCode() =>
        HashCode.Combine(RuntimeHelpers.GetHashCode(PartnerDocument), RuntimeHelpers.GetHashCode(Played), Link.Bone, Link.PartnerBone, Ratio, Self, Follow,
            HashCode.Combine(RuntimeHelpers.GetHashCode(OwnPlayed), Target, Skin));

    /// <summary>This side's layers, the same instances in the same order, penetration layers left out; inputs without them (not a receiving side's) on both sides too.</summary>
    private static bool SameOwn(ImmutableArray<MotionLayer> a, ImmutableArray<MotionLayer> b)
    {
        if (a.IsDefault || b.IsDefault)
            return a.IsDefault == b.IsDefault;
        int i = 0, j = 0;
        while (true)
        {
            while (i < a.Length && a[i].Kind == MotionLayerKind.Penetration)
                i++;
            while (j < b.Length && b[j].Kind == MotionLayerKind.Penetration)
                j++;
            if (i == a.Length || j == b.Length)
                return i == a.Length && j == b.Length;
            if (!ReferenceEquals(a[i++], b[j++]))
                return false;
        }
    }

    /// <summary>The links field by field, holds by sequence (a record compares the holds' arrays by reference).</summary>
    private static bool SameLink(MotionLink a, MotionLink b) => ReferenceEquals(a, b) ||
        SameJoin(a, b) && a.HoldTurn == b.HoldTurn && a.Top == b.Top && a.Bend.Equals(b.Bend) && a.Holds.SequenceEqual(b.Holds);

    /// <summary>
    /// Whether two links join the same bone to the same partner's bone on the same clip: a track built for one is the other's too,
    /// up to how it bends.
    /// </summary>
    public static bool SameJoin(MotionLink a, MotionLink b) =>
        a.Bone == b.Bone && a.Partner == b.Partner && a.PartnerBone == b.PartnerBone && a.PartnerClip == b.PartnerClip && a.PartnerBinding == b.PartnerBinding;
}

/// <summary>
/// What a workspace shows before its motion is read: its key, its actor's name, the open clip's game path and binding, the document,
/// whether edits wait now, the skeleton it is edited on when that is known, whether reading its motion failed, and whether its
/// last save baked the layers in and it has none since (the others' links to it then keep their last track). Null without an
/// editable body clip. Reads nothing.
/// </summary>
internal sealed record LinkCandidate(WorkspaceKey Key, string Name, string GamePath, int Binding, TimelineDocument Document, bool ReadOnly,
    SkeletonDescription? Skeleton, bool ReadFailed = false, bool Baked = false);

/// <summary>
/// A workspace as <see cref="PartnerLinks"/> sees it: its key, its <see cref="LinkCandidate"/> (null without an editable body clip),
/// how to get its full view, which starts reading its motion and so is asked only of a workspace a link or the picker wants, and
/// the session it hands tracks to.
/// </summary>
internal readonly record struct LinkTarget(WorkspaceKey Key, LinkCandidate? Candidate, Func<LinkView?> View, TimelineSession Session);

/// <summary>
/// The partner tracks of every workspace's link layers, on the Timeline window's framework update after the workspaces' own: it
/// plans each link from the workspaces' views, builds the tracks whose inputs changed on a worker, at most as often as Live builds
/// a copy of that size, and hands each session its tracks, states and whether a build runs. The newest inputs always build in the
/// end. Every call comes from the framework thread; no ImGui.
/// </summary>
internal sealed class PartnerLinks : IDisposable
{
    /// <summary>No link states: the one empty instance, so a session without links keeps it.</summary>
    public static readonly ImmutableDictionary<string, LinkState> NoStates = ImmutableDictionary<string, LinkState>.Empty.WithComparers(StringComparer.Ordinal);

    // Logs why a track couldn't be built, once per inputs.
    private readonly Action<Exception, string> warn;
    private readonly Dictionary<(WorkspaceKey Workspace, string Layer), Entry> entries = [];
    // Milliseconds, as Environment.TickCount64 counts them.
    private readonly Func<long> clock;
    // Each picker asking for the others' views, until when (see Want).
    private readonly Dictionary<WorkspaceKey, long> pickers = [];
    // Each link layer's last track built while its partner wasn't baked, with the link it was built for: what the link keeps
    // once the partner's save bakes its layers in (LinkState.Frozen).
    private readonly Dictionary<(WorkspaceKey Workspace, string Layer), (MotionLink Link, LinkTrack Track)> last = [];

    /// <param name="warn">Logs a build that failed for another reason than a missing bone.</param>
    /// <param name="clock">The time in milliseconds; <see cref="Environment.TickCount64"/> when null.</param>
    public PartnerLinks(Action<Exception, string> warn, Func<long>? clock = null)
    {
        this.warn = warn;
        this.clock = clock ?? (() => Environment.TickCount64);
    }

    /// <summary>One link layer's builds: the inputs its track was built from, the build running, and the inputs that failed.</summary>
    private sealed class Entry
    {
        public LinkInputs? Built;
        public LinkTrack? Track;
        public LinkInputs? Failed;
        public LinkState FailedState;
        public LinkInputs? Running;
        public Task<LinkTrack>? Task;
        public CancellationTokenSource? Cancel;
        // The clip the last build applied the partner's edits to, which the next one reuses; one build runs at a time.
        public readonly StrongBox<MotionClip?> Buffer = new(null);
        public bool Seen;
    }

    /// <summary>What one update found for a workspace's links: their tracks and states by key, whether a build runs, and whether one waits for a skin opening.</summary>
    private sealed class Side(LinkTarget target)
    {
        public readonly LinkTarget Target = target;
        public readonly ImmutableDictionary<string, LinkTrack>.Builder Tracks = ImmutableDictionary.CreateBuilder<string, LinkTrack>(StringComparer.Ordinal);
        public readonly ImmutableDictionary<string, LinkState>.Builder States = ImmutableDictionary.CreateBuilder<string, LinkState>(StringComparer.Ordinal);
        public bool Building, Awaiting;
    }

    /// <summary>The workspaces' ready views from the last update, for the picker.</summary>
    public IReadOnlyList<LinkView> Views { get; private set; } = [];

    /// <summary>
    /// How link layer <paramref name="layer"/> of workspace <paramref name="self"/> (whose view is <paramref name="me"/>) stands with
    /// its partner's view <paramref name="partner"/>, and the track's inputs when it is on. A link to its own workspace is never on.
    /// <paramref name="presetExists"/> says whether the partner's preset still exists (always true for You). <paramref name="selfFailed"/>
    /// and <paramref name="partnerFailed"/> say that reading this clip's or the partner's motion failed (<see cref="LinkCandidate.ReadFailed"/>),
    /// so a missing view won't come. This side's states come before the partner's. A look-at layer that follows a partner plans
    /// as its link (<see cref="MotionLooks.AsLink"/>) with the same states and size ratio, its inputs marked as a look: the
    /// partner's bone sits at its model position times the partner's size over this actor's, in this character's space. A penetration
    /// layer plans as its link (<see cref="MotionPenetrations.AsLink"/>) too, marked by its role, and an impact layer a partner hits as
    /// its (<see cref="MotionImpacts.AsLink"/>), sized as a look, and so does a Fix clipping layer with a partner
    /// (<see cref="ClipPartners.AsLink"/>). Pure.
    /// </summary>
    public static (LinkState State, LinkInputs? Inputs) Plan(WorkspaceKey self, MotionLayer layer, LinkView? me, LinkView? partner, bool gposing,
        bool presetExists, bool selfFailed = false, bool partnerFailed = false)
    {
        if (layer.Link == null && layer.Penetration is { } penetration && MotionPenetrations.FollowsPartner(layer))
            return Plan(self, MotionPenetrations.AsLink(layer), penetration.Role == PenetrationRole.Giving ? LinkFollow.Giving : LinkFollow.Receiving, me, partner,
                gposing, presetExists, selfFailed, partnerFailed, penetration.Target);
        if (layer.Link == null && MotionImpacts.FollowsPartner(layer))
            return Plan(self, MotionImpacts.AsLink(layer), LinkFollow.Impact, me, partner, gposing, presetExists, selfFailed, partnerFailed);
        if (ClipPartners.FollowsPartner(layer))
        {
            var (state, inputs) = Plan(self, ClipPartners.AsLink(layer), LinkFollow.Clipping, me, partner, gposing, presetExists, selfFailed, partnerFailed);
            return (state, inputs == null ? null : inputs with { Body = layer.Fix!.Partner!.Body });
        }
        var look = layer.Link == null && MotionLooks.FollowsPartner(layer);
        if ((layer.Link ?? (look ? MotionLooks.AsLink(layer) : null)) is not { } link)
            return (LinkState.NotOpen, null);
        return Plan(self, link, look ? LinkFollow.Look : LinkFollow.Link, me, partner, gposing, presetExists, selfFailed, partnerFailed);
    }

    /// <summary>
    /// How <paramref name="link"/>, followed as <paramref name="follow"/> says, stands: as the layer overload, for a link a layer or a
    /// pin on a partner's bone follows (<see cref="MotionPins.AsLink"/>). A receiving side's inputs also get this side's layers, played
    /// clip, clip path and binding, the opening <paramref name="target"/> and this side's skin opening there, which its track reads; a
    /// giving side's the target and the partner's skin opening there. Pure.
    /// </summary>
    public static (LinkState State, LinkInputs? Inputs) Plan(WorkspaceKey self, MotionLink link, LinkFollow follow, LinkView? me, LinkView? partner,
        bool gposing, bool presetExists, bool selfFailed = false, bool partnerFailed = false, PenetrationTarget target = default)
    {
        var partnerKey = new WorkspaceKey(link.Partner);
        if (partnerKey == self)
            return (LinkState.ItsOwnClip, null);
        if (!partnerKey.IsSelf && !presetExists)
            return (LinkState.PartnerGone, null);
        // Outside GPose no actor's size can be read, so this comes before the sizes.
        if (!gposing)
            return (LinkState.OutOfGPose, null);
        if (me == null)
            return (selfFailed ? LinkState.SelfUnreadable : LinkState.Reading, null);
        if (me.Size is not { } mine)
            return (LinkState.SelfDespawned, null);
        if (partner == null || partner.Key != partnerKey)
            return (partnerFailed ? LinkState.Unreadable : LinkState.NotOpen, null);
        if (!string.Equals(partner.GamePath, link.PartnerClip, StringComparison.OrdinalIgnoreCase) || partner.Binding != link.PartnerBinding)
            return (LinkState.OtherClip, null);
        if (partner.Size is not { } theirs)
            return (LinkState.Despawned, null);
        // A giving side's ratio is written as the receiving side's shaft track runs it (1 / its ratio), so the two match bit for bit.
        // Each side reads her skin opening: a giving side the partner's, a receiving side its own.
        return (LinkState.On, follow switch
        {
            LinkFollow.Receiving => new LinkInputs(partner.Document, partner.Played, link, theirs / mine, self.Preset, follow, me.Document.Motion, me.Played, target,
                me.GamePath, me.Binding, me.Openings?.For(target)),
            LinkFollow.Giving => new LinkInputs(partner.Document, partner.Played, link, 1 / (mine / theirs), self.Preset, follow, Target: target,
                Skin: partner.Openings?.For(target)),
            // The partner's body as it is without any track: its hands may follow the ones this layer corrects.
            LinkFollow.Clipping => new LinkInputs(partner.Document, partner.Played, link, theirs / mine, self.Preset, follow),
            _ => new LinkInputs(partner.Document, partner.Played, link, theirs / mine, self.Preset, follow, Fixes: partner.Fixes),
        });
    }

    /// <summary>
    /// The partner tracks a layer that may change the motion follows, by track key: a link layer's own link, a look at a partner's or a
    /// penetration's as a link (<see cref="MotionLooks.AsLink"/>, <see cref="MotionPenetrations.AsLink"/>, with its opening) or an impact's a
    /// partner hits (<see cref="MotionImpacts.AsLink"/>) or a Fix clipping's (<see cref="ClipPartners.AsLink"/>), all under the layer's key, and each pin on a partner's bone (<see cref="MotionPins.Followed"/>). None for every other layer, and for one that is off itself.
    /// </summary>
    private static IEnumerable<(string Key, MotionLink Link, LinkFollow Follow, PenetrationTarget Target)> Followed(MotionLayer layer)
    {
        if (MotionLinks.MayChange(layer))
            yield return (layer.Key, layer.Link!, LinkFollow.Link, default);
        else if (MotionLooks.MayChange(layer))
            yield return (layer.Key, MotionLooks.AsLink(layer), LinkFollow.Look, default);
        else if (MotionPenetrations.MayChange(layer) || MotionPenetrations.Sounds(layer))
            yield return (layer.Key, MotionPenetrations.AsLink(layer), layer.Penetration!.Role == PenetrationRole.Giving ? LinkFollow.Giving : LinkFollow.Receiving,
                layer.Penetration.Target);
        else if (MotionImpacts.Searches(layer) && MotionImpacts.FollowsPartner(layer))
            yield return (layer.Key, MotionImpacts.AsLink(layer), LinkFollow.Impact, default);
        else if (ClipPartners.MayChange(layer))
            yield return (layer.Key, ClipPartners.AsLink(layer), LinkFollow.Clipping, default);
        else
            foreach (var (key, link) in MotionPins.Followed(layer))
                yield return (key, link, LinkFollow.Pin, default);
    }

    /// <summary>The workspaces with an editable body clip from the last update, whose motion may not be read yet.</summary>
    public IReadOnlyList<LinkCandidate> Candidates { get; private set; } = [];

    /// <summary>Whether a workspace other than <paramref name="self"/> has an editable body clip to link to; reads no motion.</summary>
    public bool HasPartner(WorkspaceKey self) => Candidates.Any(candidate => candidate.Key != self);

    /// <summary>
    /// The picker of workspace <paramref name="self"/> asks for the others' views: they are read on the updates of the next
    /// <see cref="WantFor"/> ms, so an open picker gets them while one that closed stops asking.
    /// </summary>
    public void Want(WorkspaceKey self) => pickers[self] = clock() + WantFor;

    /// <summary>How long, in milliseconds, a picker's ask keeps the other workspaces' views read.</summary>
    public const long WantFor = 2000;

    /// <summary>
    /// Every framework update after the workspaces' own: plans, builds and hands out every workspace's links. The views read their
    /// actors' skin openings only while some workspace's document has a penetration layer, so without one no body is read.
    /// </summary>
    public void Update(IReadOnlyCollection<TimelineWorkspace> workspaces, bool gposing, Func<Guid, bool> presetExists)
    {
        var candidates = workspaces.Select(workspace => (Workspace: workspace, Candidate: workspace.LinkCandidate())).ToArray();
        var openings = candidates.Any(pair => pair.Candidate?.Document.Motion.Any(MotionPenetrations.FollowsPartner) == true);
        UpdateViews([.. candidates.Select(pair => new LinkTarget(pair.Workspace.Key, pair.Candidate, () => pair.Workspace.LinkView(openings), pair.Workspace.Session))],
            gposing, presetExists);
    }

    /// <summary>
    /// The workspaces whose full views are read this update: with two workspaces or more, each with a link layer that may change its
    /// motion, the workspace each such link names, and every workspace but a picker's own while that picker asks. Reading a view
    /// starts reading its clip's motion, so nobody without links or an open picker pays for it.
    /// </summary>
    private HashSet<WorkspaceKey> Wanted(IReadOnlyList<LinkTarget> targets, long now)
    {
        var wanted = new HashSet<WorkspaceKey>();
        if (targets.Count < 2)
        {
            pickers.Clear();
            return wanted;
        }
        foreach (var target in targets)
        {
            if (target.Candidate is not { } candidate)
                continue;
            foreach (var layer in candidate.Document.Motion)
                foreach (var (_, link, _, _) in Followed(layer))
                {
                    wanted.Add(target.Key);
                    wanted.Add(new WorkspaceKey(link.Partner));
                }
        }
        foreach (var (self, until) in pickers.ToArray())
        {
            if (now >= until)
            {
                pickers.Remove(self);
                continue;
            }
            foreach (var target in targets)
                if (target.Key != self)
                    wanted.Add(target.Key);
        }
        return wanted;
    }

    /// <summary>
    /// <see cref="Update(IReadOnlyCollection{TimelineWorkspace}, bool, Func{Guid, bool})"/> on the workspaces' candidates and views. Every
    /// workspace's Fix clipping tracks go first, built from its partner's edits alone; then the rest, which run those layers with them, so a
    /// link, look, pin or hit follows hands as they are shown and saved, and nothing goes round.
    /// </summary>
    internal void UpdateViews(IReadOnlyList<LinkTarget> targets, bool gposing, Func<Guid, bool> presetExists)
    {
        var now = clock();
        Poll();
        Candidates = [.. targets.Select(target => target.Candidate).OfType<LinkCandidate>()];
        var wanted = Wanted(targets, now);
        var views = new Dictionary<WorkspaceKey, LinkView>();
        foreach (var target in targets)
            if (target.Candidate != null && wanted.Contains(target.Key) && target.View() is { } view)
                views[target.Key] = view;
        // The workspaces whose motion couldn't be read: their views won't come.
        var failed = Candidates.Where(candidate => candidate.ReadFailed).Select(candidate => candidate.Key).ToHashSet();
        var candidates = new Dictionary<WorkspaceKey, LinkCandidate>();
        foreach (var candidate in Candidates)
            candidates.TryAdd(candidate.Key, candidate);
        // The link layers planned this update, whose last tracks stay.
        var linked = new HashSet<(WorkspaceKey, string)>();
        foreach (var entry in entries.Values)
            entry.Seen = false;

        var sides = targets.Select(target => new Side(target)).ToArray();
        // The workspaces whose Fix clipping layers' tracks still build: what follows their hands isn't what a save will bake either.
        var fixing = new HashSet<WorkspaceKey>();
        // The Fix clipping layers' tracks first: what follows a workspace's hands reads them, and they read nobody's.
        foreach (var side in sides)
            Follow(side, true);
        foreach (var side in sides)
        {
            if (side.Tracks.Count > 0 && views.TryGetValue(side.Target.Key, out var view))
                views[side.Target.Key] = view with { Fixes = new MotionLinkSet(side.Tracks.ToImmutable()) };
            if (side.Building)
                fixing.Add(side.Target.Key);
        }
        Views = [.. views.Values];
        foreach (var side in sides)
        {
            Follow(side, false);
            Hand(side.Target.Session, side.Tracks, side.States, side.Building);
            side.Target.Session.LinksAwaitOpenings = side.Awaiting;
        }

        // Plans and builds a workspace's Fix clipping tracks, or with clipping off the others.
        void Follow(Side side, bool clipping)
        {
            var (target, tracks, states) = (side.Target, side.Tracks, side.States);
            // A workspace whose view isn't read (alone, or its motion still read) plans with none: its links are off, saying why.
            if (target.Candidate is { } candidate)
                foreach (var layer in candidate.Document.Motion)
                foreach (var (key, followed, follow, opening) in Followed(layer))
                {
                    if (follow == LinkFollow.Clipping != clipping)
                        continue;
                    var partnerKey = new WorkspaceKey(followed.Partner);
                    var (state, inputs) = Plan(target.Key, followed, follow, views.GetValueOrDefault(target.Key), views.GetValueOrDefault(partnerKey), gposing,
                        partnerKey.Preset is not { } preset || presetExists(preset), candidate.ReadFailed, failed.Contains(partnerKey), opening);
                    if (inputs != null && follow == LinkFollow.Clipping)
                        inputs = inputs with { Body = layer.Fix!.Partner!.Body };
                    // A view nobody asked for (alone, no partner to link to) isn't being read: the partner's clip isn't open.
                    if (state == LinkState.Reading && !wanted.Contains(target.Key))
                        state = LinkState.NotOpen;
                    var id = (target.Key, key);
                    var partnerBaked = false;
                    if (follow == LinkFollow.Link)
                    {
                        linked.Add(id);
                        partnerBaked = Baked(candidates.GetValueOrDefault(partnerKey), followed);
                        // The partner baked its layers in: the link keeps its last track while the partner's view is read or on.
                        if (partnerBaked && state is LinkState.On or LinkState.NotOpen && last.TryGetValue(id, out var kept) &&
                            LinkInputs.SameJoin(kept.Link, followed))
                        {
                            tracks[key] = kept.Track;
                            states[key] = LinkState.Frozen;
                            continue;
                        }
                    }
                    // An off link has no track; its entry goes below, with any build of it.
                    if (inputs != null)
                    {
                        if (!entries.TryGetValue(id, out var entry))
                            entries[id] = entry = new Entry();
                        entry.Seen = true;
                        if (inputs.Equals(entry.Failed))
                            state = entry.FailedState;
                        else
                        {
                            // Another bone or partner, or a body measured again: the last track is another's, so it goes now, with a build for it.
                            if (entry.Built is { } built && (!LinkInputs.SameJoin(built.Link, inputs.Link) || !ReferenceEquals(built.Body, inputs.Body)))
                            {
                                entry.Built = null;
                                entry.Track = null;
                            }
                            if (entry.Running is { } running && !LinkInputs.SameJoin(running.Link, inputs.Link))
                                entry.Cancel?.Cancel();
                            if (!inputs.Equals(entry.Built))
                            {
                                // One build at a time, the next as soon as it ended: a track holds no native memory to wait for.
                                if (entry.Task == null)
                                    Start(entry, inputs);
                                side.Building = true;
                            }
                            // While a newer track builds the last one stands, so Live doesn't drop the link between builds.
                            if (entry.Track != null)
                            {
                                tracks[key] = entry.Track;
                                if (follow == LinkFollow.Link && !partnerBaked && entry.Built is { } from)
                                    last[id] = (from.Link, entry.Track);
                            }
                            // A track standing without the skin opening its inputs now carry isn't what the save will bake, while
                            // the build that takes it in runs.
                            side.Awaiting |= inputs.Skin != null && !Equals(entry.Built?.Skin, inputs.Skin) && entry.Task != null;
                        }
                        side.Building |= entry.Task != null || follow is LinkFollow.Link or LinkFollow.Look or LinkFollow.Pin or LinkFollow.Impact && fixing.Contains(partnerKey);
                        // The body whose skin opening the track reads (the partner's for a giving side, this one's for a receiving
                        // side) is still being read: a save or Preview waits for it as for a build.
                        if (follow is LinkFollow.Giving && views.GetValueOrDefault(partnerKey) is { OpeningsPending: true } ||
                            follow is LinkFollow.Receiving && views.GetValueOrDefault(target.Key) is { OpeningsPending: true })
                        {
                            side.Building = true;
                            side.Awaiting = true;
                        }
                    }
                    states[key] = state;
                }
        }

        List<(WorkspaceKey, string)>? gone = null;
        foreach (var (id, entry) in entries)
            if (!entry.Seen)
                (gone ??= []).Add(id);
        if (gone != null)
            foreach (var id in gone)
            {
                entries[id].Cancel?.Cancel();
                entries.Remove(id);
            }
        // A last track goes with its link layer or workspace; a workspace whose clip is read again keeps its own.
        var reading = targets.Where(target => target.Candidate == null).Select(target => target.Key).ToHashSet();
        foreach (var id in last.Keys.ToArray())
            if (!linked.Contains(id) && !reading.Contains(id.Workspace))
                last.Remove(id);
    }

    /// <summary>
    /// Whether <paramref name="partner"/>, the workspace <paramref name="link"/> names, has the link's clip open with its last save's
    /// layers baked in and none since (<see cref="LinkCandidate.Baked"/>).
    /// </summary>
    private static bool Baked(LinkCandidate? partner, MotionLink link) =>
        partner is { Baked: true } && string.Equals(partner.GamePath, link.PartnerClip, StringComparison.OrdinalIgnoreCase) &&
        partner.Binding == link.PartnerBinding;

    /// <summary>
    /// Builds the track of <paramref name="inputs"/> on a worker, at the partner's bone: for a link the partner's own edits above its
    /// link back, for a look, a pin or a giving side every partner layer but links, looks at a partner, penetrations and pins on one.
    /// A giving side's is the partner's skin opening (<see cref="MotionPenetrations.OpeningTrack"/>). A receiving side's is the partner's
    /// shaft (<see cref="MotionPenetrations.ShaftTrack"/>), its giving layer run against this side's skin opening. An impact layer's is the
    /// partner's hitters (<see cref="MotionImpacts.HitterTrack"/>), from the partner's edits as a look's, and so is a Fix clipping layer's,
    /// the partner's body (<see cref="ClipPartners.Track"/>). All but that one, an opening's and a shaft's, which no arm moves, run the
    /// partner's Fix clipping layers with the tracks they follow.
    /// </summary>
    private static void Start(Entry entry, LinkInputs inputs)
    {
        var layers = inputs.PartnerDocument.Motion;
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        entry.Cancel = cancel;
        entry.Running = inputs;
        var buffer = entry.Buffer;
        if (inputs.Follow == LinkFollow.Receiving)
        {
            entry.Task = Task.Run(() => MotionPenetrations.ShaftTrack(inputs.Played, layers, inputs.OwnPlayed!, inputs.OwnMotion, inputs.Self, inputs.Target,
                inputs.OwnClip!, inputs.OwnBinding, inputs.Ratio, token, buffer, inputs.Skin), token);
            return;
        }
        if (inputs.Follow == LinkFollow.Giving)
        {
            entry.Task = Task.Run(() => MotionPenetrations.OpeningTrack(inputs.Played, MotionLooks.PartnerOwn(layers), inputs.Target, inputs.Skin, inputs.Ratio,
                token, buffer), token);
            return;
        }
        if (inputs.Follow == LinkFollow.Impact)
        {
            entry.Task = Task.Run(() => MotionImpacts.HitterTrack(inputs.Played, MotionLooks.PartnerOwn(layers), inputs.Ratio, token, buffer, inputs.Fixes), token);
            return;
        }
        if (inputs.Follow == LinkFollow.Clipping)
        {
            entry.Task = Task.Run(() => ClipPartners.Track(inputs.Played, MotionLooks.PartnerOwn(layers), inputs.Body!, inputs.Ratio, token, buffer), token);
            return;
        }
        var own = inputs.Follow is LinkFollow.Look or LinkFollow.Pin ? MotionLooks.PartnerOwn(layers)
            : MotionLinks.Own(layers, MotionLinks.LinkBack(layers, inputs.Link, inputs.Self));
        entry.Task = Task.Run(() => MotionLinks.Track(inputs.Played, own, inputs.Link.PartnerBone, inputs.Ratio, token, buffer, inputs.Fixes), token);
    }

    /// <summary>Takes the finished builds: a track, or why it failed, which stays until the inputs change.</summary>
    private void Poll()
    {
        foreach (var entry in entries.Values)
        {
            if (entry.Task is not { IsCompleted: true } done || entry.Running is not { } inputs)
                continue;
            entry.Task = null;
            entry.Running = null;
            entry.Cancel?.Dispose();
            entry.Cancel = null;
            if (done.IsCanceled)
                continue;
            if (done.IsFaulted)
            {
                var error = done.Exception!.GetBaseException();
                // A receiving side's build also reads this side's own opening, which its skeleton may lack.
                var missing = error is InvalidDataException && (error.Message == MotionEvaluator.Missing(inputs.Link.PartnerBone).Message ||
                    inputs.Follow == LinkFollow.Receiving && error.Message == MotionEvaluator.Missing(inputs.Link.Bone).Message);
                entry.Failed = inputs;
                entry.FailedState = missing ? LinkState.NoBone : LinkState.Unreadable;
                entry.Built = null;
                entry.Track = null;
                if (!missing)
                    warn(error, $"A link to {inputs.Link.PartnerBone} couldn't read the partner's clip.");
                continue;
            }
            entry.Built = inputs;
            // A rebuild to the same content keeps the instance, so the set stays and Live and the Bones window redo nothing.
            if (entry.Track?.Print != done.Result.Print)
                entry.Track = done.Result;
            entry.Failed = null;
        }
    }

    /// <summary>Hands <paramref name="session"/> its tracks and states, keeping each instance while nothing in it changed.</summary>
    private static void Hand(TimelineSession session, ImmutableDictionary<string, LinkTrack>.Builder tracks,
        ImmutableDictionary<string, LinkState>.Builder states, bool building)
    {
        var links = session.Links;
        if (links.Tracks.Count != tracks.Count || tracks.Any(pair => !ReferenceEquals(links.For(pair.Key), pair.Value)))
            session.Links = tracks.Count == 0 ? MotionLinkSet.Empty : new MotionLinkSet(tracks.ToImmutable());
        var known = session.LinkStates;
        if (known.Count != states.Count || states.Any(pair => !known.TryGetValue(pair.Key, out var was) || was != pair.Value))
            session.LinkStates = states.Count == 0 ? NoStates : states.ToImmutable();
        session.LinksBuilding = building;
    }

    /// <summary>Drops every track and cancels every build, when the window closes; the sessions get theirs again on the next update.</summary>
    public void Forget()
    {
        foreach (var entry in entries.Values)
            entry.Cancel?.Cancel();
        entries.Clear();
        last.Clear();
        pickers.Clear();
        Views = [];
        Candidates = [];
    }

    public void Dispose() => Forget();
}
