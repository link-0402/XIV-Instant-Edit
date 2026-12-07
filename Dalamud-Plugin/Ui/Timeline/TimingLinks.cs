using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>Whether two clips play their motion on the same timing, so a timing edit on one can be carried to the other.</summary>
internal static class TimingMatch
{
    /// <summary>
    /// Both have a clip row, their lengths are the same (one frame apart counts), and their cuts match: the same parts, each starting and
    /// ending within a frame of the other's and the same blend or not, the same joins, loop seam and ease. Uncut clips match by length.
    /// </summary>
    public static bool Same(TimelineDocument a, TimelineDocument b)
    {
        if (!a.HasClip || !b.HasClip || !TimelineDocument.SameLength(a.Length, b.Length))
            return false;
        var x = CutEdits.CutsOf(a);
        var y = CutEdits.CutsOf(b);
        if (x.Parts.Length != y.Parts.Length || !x.Joins.SequenceEqual(y.Joins) || !Equals(x.Seam, y.Seam) || x.Ease != y.Ease ||
            x.EaseEnd != y.EaseEnd)
            return false;
        for (var part = 0; part < x.Parts.Length; part++)
            if (x.Parts[part].Blend != y.Parts[part].Blend ||
                Math.Abs(x.PartStart(part, a.Length) - y.PartStart(part, b.Length)) > 1 ||
                Math.Abs(x.PartEnd(part, a.Length) - y.PartEnd(part, b.Length)) > 1)
                return false;
        return true;
    }
}

/// <summary>One workspace as <see cref="TimingLinks"/> sees it: its open body clip's editor, whether an edit can land there now, which clip it is and its actor's name.</summary>
internal readonly record struct TimingSide(WorkspaceKey Key, TimelineEditor Editor, bool Settled, string ClipId, string Name);

/// <summary>Another actor's clip linked with an editor's: a timing edit there runs here too.</summary>
internal readonly record struct TimingPeer(WorkspaceKey Key, TimelineEditor Editor, bool Settled, string Name);

/// <summary>What a <see cref="TimelineEditor"/> asks about the clips its timing is linked with.</summary>
internal interface ITimingPeers
{
    /// <summary>The other clips linked with <paramref name="editor"/>'s now; empty when none.</summary>
    IReadOnlyList<TimingPeer> PeersOf(TimelineEditor editor);

    /// <summary>A new link id for an edit made on <paramref name="editor"/> and <paramref name="peers"/>, remembering who it was made on.</summary>
    long NewStep(TimelineEditor editor, IReadOnlyList<TimingPeer> peers);

    /// <summary>
    /// The clips besides <paramref name="editor"/>'s that link step <paramref name="link"/> was made on and can still be undone or
    /// redone there: the same clip still open, not unlinked, the step still in its history (to undo, or next to redo). <paramref name="skipped"/>
    /// counts the others.
    /// </summary>
    IReadOnlyList<TimingPeer> MembersOf(long link, TimelineEditor editor, out int skipped);

    /// <summary>Takes <paramref name="editor"/>'s clip out of its group until that actor opens another clip.</summary>
    void Unlink(TimelineEditor editor);
}

/// <summary>
/// Links the actors' open body clips whose timing matches (<see cref="TimingMatch"/>), so a timing edit on one runs on all of them. The
/// sides come from every framework update; groups are worked out from the documents as they are when asked (where a drag or field edit
/// began, while one runs), so an edit that keeps the clips matching keeps them linked. Unlink holds for a clip until its actor opens another one: a read of the same clip again doesn't
/// count. Each linked edit's link id remembers the clips it was made on, for undo and redo.
/// </summary>
internal sealed class TimingLinks : ITimingPeers
{
    private IReadOnlyList<TimingSide> sides = [];

    /// <summary>The clip each workspace unlinked, by workspace.</summary>
    private readonly Dictionary<WorkspaceKey, string> unlinked = [];

    /// <summary>The clips each link step was made on, by link id.</summary>
    private readonly Dictionary<long, List<(WorkspaceKey Key, string ClipId)>> steps = [];

    private long nextStep = 1;

    public void Update(IReadOnlyList<TimingSide> now)
    {
        sides = now;
        // An actor with another clip open lets its Unlink go; one whose clip is being read (no side now) keeps it.
        foreach (var (key, clip) in unlinked.ToList())
            if (now.Any(side => side.Key == key && side.ClipId != clip))
                unlinked.Remove(key);
    }

    public IReadOnlyList<TimingPeer> PeersOf(TimelineEditor editor)
    {
        if (SideOf(editor) is not { } self || Unlinked(self))
            return [];
        var group = new List<TimingSide> { self };
        for (var at = 0; at < group.Count; at++)
            foreach (var side in sides)
                if (!group.Exists(member => member.Key == side.Key) && !Unlinked(side) && TimingMatch.Same(group[at].Editor.History.Base, side.Editor.History.Base))
                    group.Add(side);
        return [.. group.Skip(1).Select(Peer)];
    }

    public long NewStep(TimelineEditor editor, IReadOnlyList<TimingPeer> peers)
    {
        var id = nextStep++;
        steps[id] = [.. new[] { editor }.Concat(peers.Select(peer => peer.Editor)).Select(SideOf).OfType<TimingSide>().Select(side => (side.Key, side.ClipId))];
        return id;
    }

    public IReadOnlyList<TimingPeer> MembersOf(long link, TimelineEditor editor, out int skipped)
    {
        skipped = 0;
        if (!steps.TryGetValue(link, out var members))
            return [];
        var self = SideOf(editor);
        var others = members.Where(member => self is not { } own || member.Key != own.Key).ToList();
        if (self is { } unlinkedSelf && Unlinked(unlinkedSelf))
        {
            skipped = others.Count;
            return [];
        }
        var found = new List<TimingPeer>();
        foreach (var member in others)
        {
            if (sides.FirstOrDefault(side => side.Key == member.Key) is { Editor: not null } side && side.ClipId == member.ClipId && !Unlinked(side) &&
                (side.Editor.History.Holds(link) || side.Editor.History.RedoLink == link))
                found.Add(Peer(side));
            else
                skipped++;
        }
        return found;
    }

    public void Unlink(TimelineEditor editor)
    {
        if (SideOf(editor) is { } side)
            unlinked[side.Key] = side.ClipId;
    }

    private TimingSide? SideOf(TimelineEditor editor)
    {
        foreach (var side in sides)
            if (side.Editor == editor)
                return side;
        return null;
    }

    private bool Unlinked(TimingSide side) => unlinked.TryGetValue(side.Key, out var clip) && clip == side.ClipId;

    private static TimingPeer Peer(TimingSide side) => new(side.Key, side.Editor, side.Settled, side.Name);
}
