using System.Collections.Immutable;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>
/// One clip of the play group as a frame finds it, in seconds: how long it plays (<paramref name="Length"/>), where its
/// control stands (null when none holds it), whether it played to its end (null when the game dropped it, as it does a clip
/// that doesn't loop; both null while a redraw has its body away), whether it is new or reloaded this frame, whether it already holds its last frame, and whether it was
/// seen playing before its end since it last started (<paramref name="Armed"/>), so an end counts only then. <paramref name="Start"/>:
/// how its own play told the group it started this frame (<see cref="GroupStart"/>); a clip that only joined is started with none.
/// <paramref name="Rejoining"/>: played again after a redraw, it is still on its way back onto the shared frame, so its time leads nothing.
/// <paramref name="Over"/>: its own timeline plays over a body whose length, time and end these are (a face over the body's build), so
/// the body's own loop doesn't start that timeline over.
/// </summary>
internal readonly record struct GroupMember(int Key, float Length, float? Time, bool? AtEnd, bool Started, bool Held, bool Armed = true,
    GroupStart Start = GroupStart.None, bool Rejoining = false, bool Over = false);

/// <summary>
/// How a member started by itself, as it tells the group (cell 9): <see cref="FromStart"/>, its own play from frame 0 (a new Preview,
/// Live's first play, a look reload's, Play, From start), whose frame-0 events fire from that play; <see cref="ToFrame"/>, played again
/// after a redraw (the rules' replay, Live's after a redraw, a play let go of), which goes back onto the shared frame while the others
/// play on; <see cref="NoPlay"/>, told started with no play of its own (Live over a preview that plays on), which restarts with the others.
/// </summary>
internal enum GroupStart : byte
{
    None,
    FromStart,
    ToFrame,
    NoPlay,
}

/// <summary>
/// What a member is told: seek to a time, hold its last frame (pause there), play again from 0, pause, or play its own timeline again
/// over its body, which looped by itself and stays where it is.
/// </summary>
internal enum GroupAct : byte
{
    Seek,
    Hold,
    PlayAgain,
    Pause,
    PlayOver,
}

internal readonly record struct GroupOrder(int Key, GroupAct Act, float Seconds = 0);

/// <summary>
/// The one playhead over every actor's clip that plays through the Timeline. The longest clip leads and the others follow
/// its time, set back on it when more than a frame off (across the seam for one as long); a shorter one holds its last frame until the leader ends, and then
/// every clip plays again from frame 0 together, but one that started over by itself (its own play, the game's own loop), so its
/// frame-0 sounds play once. A clip that starts while the group plays restarts the others; while paused it joins on the shared
/// frame. A lone clip gets no orders and plays as it always did.
/// </summary>
internal static class PlayGroupRules
{
    /// <summary>One frame at 30 fps, in seconds.</summary>
    public const float Drift = 1f / 30;

    // A leader whose time went back this far looped by itself.
    private const float Looped = .5f;

    /// <summary>Whether a clip <paramref name="length"/> long is shorter than the leader by more than a frame, in whole frames: one two frames shorter is, one a frame shorter or as long isn't.</summary>
    public static bool Shorter(float length, float leader) => MathF.Round(length / Drift) < MathF.Round(leader / Drift) - 1;

    /// <summary>The member that leads: the longest; a tie goes to the lowest key.</summary>
    public static int Leader(IReadOnlyList<GroupMember> members) =>
        members.OrderByDescending(member => member.Length).ThenBy(member => member.Key).First().Key;

    /// <summary>
    /// The shared time after this frame and the orders for the members, in their order. <paramref name="elapsed"/>: the clip seconds since the
    /// last step (the play bar's Speed in them), which the shared time runs by while no clip's time stands for it.
    /// </summary>
    public static (float Shared, ImmutableArray<GroupOrder> Orders) Step(bool playing, float shared, IReadOnlyList<GroupMember> members, float elapsed = 0)
    {
        if (members.Count < 2)
            return (members.Count == 1 && members[0].Time is { } alone ? alone : shared, []);
        var orders = ImmutableArray.CreateBuilder<GroupOrder>();
        // A clip played again after a redraw isn't started (cell 9): it goes back onto the shared frame, the others untouched.
        if (members.Any(member => member.Started))
        {
            // One that played from frame 0 by itself this frame isn't played again: its frame-0 events fire from that play.
            if (playing)
                return (0, [.. members.Where(member => member.Start != GroupStart.FromStart).Select(member => new GroupOrder(member.Key, GroupAct.PlayAgain))]);
            Rejoin(shared, members, orders, all: true);
            return (shared, orders.ToImmutable());
        }
        if (!playing)
        {
            Rejoin(shared, members, orders, all: false);
            return (shared, orders.ToImmutable());
        }
        var key = Leader(members);
        var leader = members.First(member => member.Key == key);
        // A leader on its way back after a redraw reads 0 while its control binds and starts, and one whose body is away reads nothing: its
        // time decides nothing until it is back (review R-F1). The shared time runs from the longest other clip that plays, else by the time
        // passed (frozen, a leader coming back was set back on it every two updates below 60 fps), and the leader's round ends when that time
        // reaches its end, or when the clip standing in loops by itself. So does a clip that doesn't loop and that the game dropped at its end.
        var leads = !leader.Rejoining && !Away(leader);
        float now;
        if (leads)
        {
            // At its end: only once it was seen playing since it started, as RepeatAtEnd does, so neither a clip not on the character yet
            // nor a GPose freeze at the end restarts every frame. Looped by itself, the leader goes on from its time.
            if (leader.Armed && leader.AtEnd != false)
                return Restart(0, shared, members);
            if (Wrapped(leader, shared) && leader.Time is { } looped)
                return Restart(looped, shared, members);
            now = leader.Time ?? shared;
        }
        else
        {
            // Armed or not: the restart sets the shared time back, so it can't come every frame, and the rounds go on while the body is away.
            // A shorter clip standing in that looped by itself before its hold (its frame-wide window stepped over above 100% Speed or below
            // 30 fps) didn't end the leader's round: it stands in no more, the shared time runs by the clock, and it gets its hold below.
            var standing = Stand(members);
            var stand = standing is { } found && !(Wrapped(found, shared) && Shorter(found.Length, leader.Length)) ? found.Time : null;
            now = stand ?? shared + elapsed;
            // With none standing in, a leader coming back within a frame of the shared time, or of that time run on by the clock, carries it:
            // with GPose's motion paused the clips stand still while the group plays on, and the clock alone ran ahead of it and set it back.
            if (stand == null && leader.Rejoining && leader.Time is { } back && (Math.Abs(back - shared) <= Drift || Math.Abs(back - now) <= Drift))
                now = back;
            if (now >= leader.Length - Drift)
                return Restart(0, shared, members);
            if (stand < shared - Looped)
                return Restart(now, shared, members);
        }
        foreach (var member in members)
        {
            // A clip whose body is away isn't held or set back: it comes back onto the shared frame.
            if (member.Key == key && leads || member.Held || Away(member))
                continue;
            // Only a shorter clip holds its end. One as long as the leader plays into its end with it, and a loop that wraps a
            // frame before the leader is that close to it, not a whole clip off: held or set back, it stood still at the seam.
            var shorter = Shorter(member.Length, leader.Length);
            if (shorter && now >= member.Length - Drift)
                orders.Add(new GroupOrder(member.Key, GroupAct.Hold, member.Length));
            else if (member.Time is { } time && Math.Abs(time - now) is var off && (shorter ? off : Math.Min(off, member.Length - off)) > Drift)
                orders.Add(new GroupOrder(member.Key, GroupAct.Seek, now));
        }
        return (now, orders.ToImmutable());
    }

    // Paused, a clip played again after a redraw this frame (and with all, every started one) is paused, then put on the shared frame (paused
    // first, so the seek lands in the held time: review F2).
    private static void Rejoin(float shared, IReadOnlyList<GroupMember> members, ImmutableArray<GroupOrder>.Builder orders, bool all)
    {
        foreach (var member in members)
        {
            if (!(member.Start == GroupStart.ToFrame || all && member.Started))
                continue;
            orders.Add(new GroupOrder(member.Key, GroupAct.Pause));
            orders.Add(new GroupOrder(member.Key, GroupAct.Seek, Math.Min(shared, member.Length)));
        }
    }

    // A redraw took the clip's body away: its control is gone, so it reads no time and no end (the playback still runs, so it stays a member).
    // A clip that doesn't loop and that the game dropped at its end reads the same.
    private static bool Away(in GroupMember member) => member.Time == null && member.AtEnd == null;

    // The time that stands for a leader on its way back or away: the longest other clip's that plays (not held, not coming back itself, its
    // body there); none when there is no such clip, and the shared time runs by the time passed.
    private static GroupMember? Stand(IReadOnlyList<GroupMember> members)
    {
        GroupMember? best = null;
        foreach (var member in members)
            if (!member.Rejoining && !member.Held && member.Time != null && (best is not { } found || member.Length > found.Length))
                best = member;
        return best;
    }

    // A clip whose time went back past the seam by itself (the game's own loop): its frame-0 events already fired. One holding its end is
    // paused there and doesn't loop.
    private static bool Wrapped(in GroupMember member, float shared) => !member.Held && member.Time < Math.Min(shared, member.Length) - Looped;

    /// <summary>
    /// Every clip from <paramref name="from"/> together, at the leader's end or after its own loop: each played again from frame 0, but one
    /// that looped by itself, whose frame-0 events already fired, so a play again fired them twice, a frame apart (the doubled sound, in game
    /// 2026-11-25); that one is set back on <paramref name="from"/> when more than a frame off it. A clip the game dropped at its end has no
    /// time, and plays again. A timeline over a body that looped by itself didn't start over with it (the game drops a face at its end, so
    /// it stayed off for the whole round, in game 2026-12-02): it alone plays again, the body left where it is.
    /// </summary>
    private static (float Shared, ImmutableArray<GroupOrder> Orders) Restart(float from, float shared, IReadOnlyList<GroupMember> members)
    {
        var orders = ImmutableArray.CreateBuilder<GroupOrder>(members.Count);
        foreach (var member in members)
        {
            if (!Wrapped(member, shared))
            {
                orders.Add(new GroupOrder(member.Key, GroupAct.PlayAgain));
                continue;
            }
            if (member.Over)
                orders.Add(new GroupOrder(member.Key, GroupAct.PlayOver));
            if (Math.Abs(member.Time!.Value - from) > Drift)
                orders.Add(new GroupOrder(member.Key, GroupAct.Seek, from));
        }
        return (from, orders.ToImmutable());
    }
}
