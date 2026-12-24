using System.Diagnostics;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>A Timeline workspace's playback as the play group sees and drives it, in seconds. Framework thread.</summary>
internal interface IPlayGroupMember
{
    /// <summary>The actor, for the ruler's "Partner One ends here".</summary>
    string ActorName { get; }

    /// <summary>How long it plays (a Preview's built length, Live's cut or stretched one, else the clip's); null while it plays nothing through the Timeline.</summary>
    float? PlayedSeconds { get; }

    /// <summary>
    /// Where its newest round stands: the one the latest play (the group's, or the game's own repeat of a clip that loops)
    /// started. The round it blends in from keeps the most weight for about 0.17 s, still on its old end after a play again.
    /// </summary>
    float? TimeSeconds { get; }

    /// <summary>Whether its newest round played to its end; null when no control holds it (the game dropped a clip that doesn't loop).</summary>
    bool? AtEnd { get; }

    bool Paused { get; }

    /// <summary>Its own timeline plays over a body whose length, time and end it reports (a face over the body's build).</summary>
    bool OverBody { get; }

    /// <summary>How it started again by itself since the group last asked (a look reload, a new Preview, a replay after a redraw), once; then none.</summary>
    GroupStart TakeStarted();

    void Seek(float seconds);

    /// <summary>Pauses on <paramref name="seconds"/>, its last frame, until the group plays everything again.</summary>
    void Hold(float seconds);

    /// <summary>A real play of its timeline from frame 0, so sounds and effects start over too.</summary>
    void PlayAgain();

    /// <summary>A real play of its own timeline from frame 0 over its body, which looped by itself and is left where it is.</summary>
    void PlayOver();

    void Pause();

    void Resume();
}

/// <summary>
/// The one playhead over every workspace's clip that plays through the Timeline (<see cref="PlayGroupRules"/>). The Timeline
/// window updates it on the framework update after every workspace's own, so every member's play again lands on one
/// framework frame, and a collapsed window doesn't let them drift. With fewer than two members it does nothing: a lone
/// clip plays as it always did.
/// </summary>
internal sealed class TimelinePlayGroup
{
    private readonly Dictionary<IPlayGroupMember, int> keys = new(ReferenceEqualityComparer.Instance);
    private int nextKey;
    // The members that played last update, and those holding their last frame.
    private HashSet<int> known = [];
    private readonly HashSet<int> held = [];
    // The members seen playing before their end since they last started: only their end counts.
    private readonly HashSet<int> armed = [];
    // The members played again after a redraw on their way back onto the shared frame (cell 9), with the updates in a row each read a time
    // and was told nothing: back after two, so the frame the game starts the clip at 0 a frame after its control binds is still covered.
    private readonly Dictionary<int, int> rejoining = [];
    // The members whose body was away on their last update (no time, no end) with nothing played since, and those played (the group's play
    // again, or a start they told) that read no time since, with the updates in a row each read nothing. One away that reads a time again with
    // no start told was played again by its playback after a redraw (a clip the loader played: no rules mark that replay), and comes back onto
    // the shared frame as a rules replay does (review LM2). One played doesn't: a clip that doesn't loop, dropped at its end, reads as away too,
    // and the group's play brings it back. A play that read nothing for longer found no body (held or refused): it counts as away again.
    private readonly HashSet<int> away = [];
    private readonly Dictionary<int, int> played = [];
    private const int BindUpdates = 2;
    // The clock in seconds, and when the last update ran on it: while no member's time stands for the shared one, it runs by this.
    private readonly Func<double> clock;
    private double? lastUpdate;
    private const double MaxElapsed = .25;

    /// <param name="clock">Seconds from any start; a fixture's own, else the stopwatch's.</param>
    public TimelinePlayGroup(Func<double>? clock = null) => this.clock = clock ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);

    /// <summary>Two or more members play: the group holds the shared frame.</summary>
    public bool Grouped { get; private set; }

    public bool Playing { get; private set; } = true;

    public float SharedSeconds { get; private set; }

    /// <summary>The leader's length: where the group ends and starts over.</summary>
    public float EndSeconds { get; private set; }

    /// <summary>Where each member shorter than the leader ends, by its actor.</summary>
    public IReadOnlyList<(string Actor, float End)> ShorterEnds { get; private set; } = [];

    /// <summary>The play bar's Speed, in percent (10 to 200): one speed for every clip that plays through the Timeline.</summary>
    public float SpeedPercent
    {
        get;
        set => field = Math.Clamp(value, 10, 200);
    } = 100;

    /// <summary>The part that plays again and again (Loop section), the same for every clip that plays through the Timeline.</summary>
    public SectionLoop Section { get; } = new();

    public void Add(IPlayGroupMember member)
    {
        if (!keys.ContainsKey(member))
            keys[member] = nextKey++;
    }

    public void Remove(IPlayGroupMember member)
    {
        if (keys.Remove(member, out var key))
        {
            known.Remove(key);
            held.Remove(key);
            armed.Remove(key);
            rejoining.Remove(key);
            away.Remove(key);
            played.Remove(key);
        }
    }

    private List<IPlayGroupMember> Active() => keys.Keys.Where(member => member.PlayedSeconds != null).ToList();

    private GroupMember Fact(IPlayGroupMember member)
    {
        var key = keys[member];
        // How its own play started it (the rules' started mark, set in the step that played, so this update, after the workspace's, takes it the
        // same frame). From frame 0 or with no play of its own it is started, as one that only joined; played again after a redraw it comes back
        // onto the shared frame instead, also when it dropped out of the group while its body was away.
        var start = member.TakeStarted();
        var time = member.TimeSeconds;
        var atEnd = member.AtEnd;
        // Back from away, nothing played since and no start told: its playback played it again itself (review LM2). Taken on the first update
        // it reads a time, before a leader's time about 0 reads as its own loop and restarts every other clip.
        if (start == GroupStart.None && time != null && away.Contains(key))
            start = GroupStart.ToFrame;
        if (start == GroupStart.ToFrame)
            rejoining[key] = 0;
        var started = start is GroupStart.FromStart or GroupStart.NoPlay || start == GroupStart.None && !known.Contains(key);
        if (started)
            armed.Remove(key);
        // Started over by itself while the group plays, it holds its end no more, as after the group's play again; paused, the group puts it
        // back on the shared frame, its end for one held there.
        if (start != GroupStart.None && Playing)
            held.Remove(key);
        if (atEnd == false)
            armed.Add(key);
        // Its control binds a frame or more after a play: until it reads a time, a play keeps it from counting as away, for a few updates.
        var nothing = time == null && atEnd == null;
        if (time != null)
            played.Remove(key);
        if (started || start != GroupStart.None)
            played[key] = 0;
        else if (nothing && played.TryGetValue(key, out var since))
        {
            if (since >= BindUpdates)
                played.Remove(key);
            else
                played[key] = since + 1;
        }
        if (nothing && !played.ContainsKey(key))
            away.Add(key);
        else
            away.Remove(key);
        return new GroupMember(key, member.PlayedSeconds!.Value, time, atEnd, started, held.Contains(key), armed.Contains(key), start, rejoining.ContainsKey(key),
            member.OverBody);
    }

    public void Update()
    {
        // A quarter second at most: a hitch keeps nearly all of its time, and the gap while the window is closed (no updates) adds no more.
        var time = clock();
        var elapsed = lastUpdate is { } last ? (float)Math.Clamp(time - last, 0, MaxElapsed) * SpeedPercent / 100 : 0;
        lastUpdate = time;
        var scrubbing = Scrubbing;
        Scrubbing = false;
        if (scrubbing && Grouped)
            return;
        var active = Active();
        var facts = active.Select(member => (Member: member, Fact: Fact(member))).ToList();
        known = facts.Select(pair => pair.Fact.Key).ToHashSet();
        held.IntersectWith(known);
        armed.IntersectWith(known);
        away.IntersectWith(known);
        foreach (var gone in played.Keys.Where(key => !known.Contains(key)).ToList())
            played.Remove(gone);
        foreach (var gone in rejoining.Keys.Where(key => !known.Contains(key)).ToList())
            rejoining.Remove(gone);
        Grouped = facts.Count >= 2;
        if (!Grouped)
        {
            // Alone it plays as it always did; the group takes its state, so one joining finds it as it is.
            if (facts.Count == 1)
            {
                var (member, fact) = facts[0];
                // Held at its end while the group played, and the others left: let go, it plays again from frame 0, as a lone clip at its end
                // does (the game's own loop; SyncEnd for one that doesn't loop, which the group's play again left unarmed), and the play bar
                // reads playing. Resumed first, so it plays on where the play again waits (its body away, a look reload) (review LM4).
                if (Playing && held.Contains(fact.Key))
                {
                    member.Resume();
                    member.PlayAgain();
                }
                else
                    Playing = !member.Paused;
                var was = SharedSeconds;
                SharedSeconds = fact.Time ?? SharedSeconds;
                if (Playing && !scrubbing && fact.Time is { } now && Section.Jump(was, now, elapsed, fact.Length) is { } from)
                {
                    member.Seek(from);
                    SharedSeconds = from;
                }
            }
            held.Clear();
            rejoining.Clear();
            EndSeconds = facts.Count == 1 ? facts[0].Fact.Length : 0;
            ShorterEnds = [];
            return;
        }
        EndSeconds = facts.Max(pair => pair.Fact.Length);
        ShorterEnds = facts.Where(pair => PlayGroupRules.Shorter(pair.Fact.Length, EndSeconds))
            .Select(pair => (pair.Member.ActorName, pair.Fact.Length)).ToList();
        // A looped section goes before the rules: at the leader's end they would play every clip again from frame 0, its sounds with it.
        var leader = PlayGroupRules.Leader(facts.Select(pair => pair.Fact).ToList());
        if (Playing && facts.First(pair => pair.Fact.Key == leader).Fact.Time is { } leads && Section.Jump(SharedSeconds, leads, elapsed, EndSeconds) is { } back)
        {
            SetFrame(back, keepPlaying: true);
            return;
        }
        var before = SharedSeconds;
        var (shared, orders) = PlayGroupRules.Step(Playing, SharedSeconds, facts.Select(pair => pair.Fact).ToList(), elapsed);
        SharedSeconds = shared;
        var byKey = facts.ToDictionary(pair => pair.Fact.Key, pair => pair.Member);
        foreach (var order in orders)
            Apply(byKey[order.Key], order);
        Rejoined(facts, orders);
        // The leader's body away, the shared time runs on without it.
        if (Playing && Section.Jump(before, SharedSeconds, elapsed, EndSeconds) is { } start)
            SetFrame(start, keepPlaying: true);
    }

    /// <summary>Every clip at the section's start, playing on or paused as it is: Back to the start while a section loops.</summary>
    public void ToSection(float seconds)
    {
        if (Grouped)
        {
            SetFrame(seconds, keepPlaying: true);
            return;
        }
        SharedSeconds = seconds;
        foreach (var member in Active())
            member.Seek(seconds);
    }

    // A member on its way back is back once it read a time and was told nothing on two updates in a row; an order starts the count again.
    private void Rejoined(List<(IPlayGroupMember Member, GroupMember Fact)> facts, System.Collections.Immutable.ImmutableArray<GroupOrder> orders)
    {
        foreach (var (_, fact) in facts)
        {
            if (!rejoining.TryGetValue(fact.Key, out var landed))
                continue;
            if (orders.Any(order => order.Key == fact.Key))
                rejoining[fact.Key] = 0;
            else if (fact.Time != null && ++landed >= 2)
                rejoining.Remove(fact.Key);
            else if (fact.Time != null)
                rejoining[fact.Key] = landed;
        }
    }

    private void Apply(IPlayGroupMember member, GroupOrder order)
    {
        switch (order.Act)
        {
            case GroupAct.Seek:
                member.Seek(order.Seconds);
                break;
            case GroupAct.Hold:
                member.Hold(order.Seconds);
                held.Add(order.Key);
                rejoining.Remove(order.Key);
                break;
            case GroupAct.PlayAgain:
                member.PlayAgain();
                held.Remove(order.Key);
                armed.Remove(order.Key);
                rejoining.Remove(order.Key);
                away.Remove(order.Key);
                played[order.Key] = 0;
                break;
            case GroupAct.Pause:
                member.Pause();
                break;
            // Its body plays on through its own loop: nothing of the member's own state changes.
            case GroupAct.PlayOver:
                member.PlayOver();
                break;
        }
    }

    /// <summary>Play or Pause: every member pauses, or every one not holding its end plays on.</summary>
    public void TogglePlay()
    {
        Playing = !Playing;
        foreach (var member in Active())
        {
            if (!Playing)
                member.Pause();
            else if (!held.Contains(keys[member]))
                member.Resume();
        }
    }

    /// <summary>A step or a pause from one workspace pauses them all.</summary>
    public void Pause()
    {
        if (!Playing)
            return;
        Playing = false;
        foreach (var member in Active())
            member.Pause();
    }

    /// <summary>From the start: every member plays again from frame 0.</summary>
    public void Replay()
    {
        Playing = true;
        SharedSeconds = 0;
        held.Clear();
        armed.Clear();
        rejoining.Clear();
        away.Clear();
        foreach (var member in Active())
        {
            member.PlayAgain();
            played[keys[member]] = 0;
        }
    }

    /// <summary>
    /// Set by a scrub of a playing group on each update it lasts: that update the group restarts and sets back nothing, so
    /// the clips play on from the scrubbed frame as a lone clip does.
    /// </summary>
    public bool Scrubbing { private get; set; }

    /// <summary>
    /// A scrub or step to <paramref name="seconds"/>: every member there, one shorter on its last frame. A step pauses them
    /// all; with <paramref name="keepPlaying"/> (a scrub) a playing group plays on from there.
    /// </summary>
    public void SetFrame(float seconds, bool keepPlaying = false)
    {
        Playing = keepPlaying && Playing;
        SharedSeconds = Math.Max(0, seconds);
        foreach (var member in Active())
        {
            var key = keys[member];
            var length = member.PlayedSeconds!.Value;
            var end = SharedSeconds >= length - PlayGroupRules.Drift;
            if (!Playing)
                member.Pause();
            else if (!end && held.Contains(key))
                member.Resume();
            if (end)
            {
                member.Hold(length);
                held.Add(key);
            }
            else
            {
                member.Seek(SharedSeconds);
                held.Remove(key);
            }
        }
    }
}
