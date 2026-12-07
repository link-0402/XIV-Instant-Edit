using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>
/// One line of the trace: when it opened (ms since the trace was made or cleared), its entry's name, the facts it saw (null
/// when they couldn't be read, and for a call outside an entry), the state after it (null for a call outside an entry and without
/// a state reader) and its calls as <c>name@site(args)</c>, in order; a call the play group ordered inside it as <c>Group.Name&gt;call</c>.
/// In version 1 a line is a whole entry. In version 2 it is one step of its entry (<see cref="Step"/>, <see cref="Place"/>): the facts
/// and extras that step was given, the state after its orders, and its orders' calls, each followed by its answer when that wasn't Ok
/// (<c>=no</c>, <c>=threw</c>); a line without a step holds the entry's own calls, or the whole of an entry that stepped nothing.
/// </summary>
internal sealed record TraceEntry(long Ms, string Name, PlaybackFacts? Facts, TraceState? State, ImmutableArray<string> Calls)
{
    /// <summary>The version of the text the line was read from or is written in: 1, or 2 (a line a step, with what it was given).</summary>
    public int Version { get; init; } = 1;

    /// <summary>Version 2: what the line's step was given; null for a line without a step, and in version 1.</summary>
    public TraceStep? Step { get; init; }

    /// <summary>Version 2: where the line sits in its entry; the default (an entry's first line) in version 1.</summary>
    public TracePlace Place { get; init; }
}

/// <summary>
/// A ring of what Timeline playback saw and did. An entry opens on the entries' thread (the first to enter since the trace was
/// made or cleared), reads the facts once, collects the service calls made while it is open, and is stored when it called
/// something, its facts changed by more than the playhead, or the <paramref name="state"/> read at its end differs from the last
/// stored one (from the start state before any). A call from another thread, or a job's call outside an entry, is a
/// <see cref="Worker"/>'s entry; any other call outside an entry is <see cref="Loose"/>. <see cref="Dump()"/> writes the start
/// state and the ring, in the order the lines opened, as text with stand-ins for fingerprints, and <see cref="Read"/> reads it back.
/// The state reader runs outside the trace's lock and reads only its owner's fields; the start state is read at the first entry
/// (or dump) and at every <see cref="Clear"/>. Once it holds 1000 stand-ins the trace clears itself when no entry is open (see
/// <see cref="Dropped"/>), so a long session's table can't grow without end. The runner's steps inside an open entry
/// (<see cref="Stepping"/>, <see cref="Done"/>, <see cref="Stepped"/>) are kept with it and written, when the entry is stored, as one
/// version 2 line each; an entry is stored as before, and then with all of its steps. With <paramref name="stood"/> the bindings it is
/// given are stand-ins already (a replay's) and are written as they are.
/// </summary>
internal sealed class PlaybackTrace(Func<long>? milliseconds = null, Func<TraceState>? state = null, bool stood = false)
{
    public const int Capacity = 400;

    // The stand-ins the trace holds before it clears itself.
    private const int StandInLimit = 1000;

    // What would break a call's line or its list of calls: the parts' separator, the calls', the play group's mark, and line ends.
    private static readonly SearchValues<char> Breaks = SearchValues.Create("|;>\r\n");

    /// <summary>The name of an entry made for a call from another thread than the entries', or a job's call outside an entry.</summary>
    public const string Worker = "Worker";

    /// <summary>The name of an entry made for a call on the entries' thread with none open: a decision point that has no entry.</summary>
    public const string Loose = "Loose";

    private const string HeaderOne = "# playback trace 1";
    private const string HeaderTwo = "# playback trace 2";
    private const string StartName = "start";
    // The play group's entries, and its orders inside another entry (see Enter).
    private const string Group = "Group.";

    private readonly Lock gate = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    // The stored lines with their order numbers, in that order: an entry is stored at its end, after a worker's line that came while it was open.
    private readonly LinkedList<(long Order, TraceEntry Entry)> ring = new();
    private readonly Dictionary<string, string> standIns = [];
    // The open entry's calls, each with the step whose order made it (-1 outside a step) and its answer; an entry object is made only
    // when one is stored.
    private readonly List<(string Call, int Step, Answer Answer)> calls = [];
    // The open entry's steps in the order they began, and the ones under way (indexes into steps, the innermost last): kept as given,
    // with no text made, until the entry is stored.
    private readonly List<StepNote> steps = [];
    private readonly List<int> running = [];
    // The rules' clock less the trace's, taken at the first step since the trace was made or cleared: the lines write the rules' clock
    // on the trace's.
    private long? nowBase;
    private int? thread;
    private int token;
    private int openToken;
    private bool open;
    private string openName = "";
    private long openMs;
    private long openOrder;
    private PlaybackFacts? openFacts;
    // The play group's scope inside the open entry: its name marks the calls made until it ends.
    private string? mark;
    private int markToken;
    // The order number of the last line opened, or stored outside an entry.
    private long order;
    private int dropped;
    // The facts of the last stored entry that had facts: an entry whose facts are the same but for the playhead isn't stored.
    private PlaybackFacts? lastFacts;
    // The state the trace started from, read once at the first entry or dump since it was made or cleared (counted by clears).
    private bool started;
    private int clears;
    private TraceState? start;
    // The state of the last stored entry that had one, else the start state: an entry is stored when the state after it differs.
    private TraceState? lastState;

    /// <summary>
    /// How many lines the full ring dropped since the trace was made or cleared: a dump that dropped any lost its start. When the trace
    /// cleared itself (its stand-ins full) it adds every line it held, and counts at least one, until the next <see cref="Clear"/>.
    /// </summary>
    public int Dropped
    {
        get
        {
            lock (gate)
                return dropped;
        }
    }

    /// <summary>
    /// How many times the trace was cleared since it was made, by <see cref="Clear"/> or by itself at 1000 stand-ins: a stand-in
    /// taken before the count moved is forgotten.
    /// </summary>
    public int Clears
    {
        get
        {
            lock (gate)
                return clears;
        }
    }

    /// <summary>
    /// Opens an entry on the entries' thread when none is open, reading <paramref name="facts"/> once (an
    /// <see cref="InvalidOperationException"/> from it means no facts). Inside an open entry, a scope whose name starts with
    /// <c>Group.</c> marks the calls made until it ends as the play group's, unless the open entry is itself the group's or a
    /// mark runs already; any other scope inside an open entry, or on another thread, does nothing, and the facts aren't read.
    /// </summary>
    public Scope Enter(string name, Func<PlaybackFacts?> facts)
    {
        var id = Environment.CurrentManagedThreadId;
        lock (gate)
        {
            thread ??= id;
            if (thread != id)
                return default;
            if (open)
            {
                if (mark != null || !name.StartsWith(Group, StringComparison.Ordinal) || openName.StartsWith(Group, StringComparison.Ordinal))
                    return default;
                mark = name;
                markToken = ++token;
                return new Scope(this, markToken, marks: true);
            }
        }
        // The start state goes first, so its stand-ins come before the facts'.
        ReadStart();
        // Read before the entry opens, so facts that throw anything else leave none open.
        PlaybackFacts? read;
        try { read = facts(); }
        catch (InvalidOperationException) { read = null; }
        lock (gate)
        {
            thread ??= id;
            if (thread != id || open)
                return default;
            open = true;
            openName = name;
            openMs = Now();
            openOrder = ++order;
            openFacts = read;
            calls.Clear();
            steps.Clear();
            running.Clear();
            openToken = ++token;
            return new Scope(this, openToken, marks: false);
        }
    }

    /// <summary>
    /// Records the service call <paramref name="name"/> made at <paramref name="site"/>; <paramref name="job"/> for the preview mod's
    /// calls, which a job makes wherever its await resumed. A <c>|</c>, <c>;</c>, <c>&gt;</c> or line end in a part is written <c>?</c>.
    /// </summary>
    public void Call(string name, string site, string args = "", bool job = false)
    {
        var call = $"{Clean(name)}@{Clean(site)}({Clean(args)})";
        var id = Environment.CurrentManagedThreadId;
        bool readStart;
        lock (gate)
        {
            if (open && thread == id)
            {
                calls.Add((mark is { } group ? $"{group}>{call}" : call, running.Count > 0 ? running[^1] : -1, Answer.Ok));
                return;
            }
            Store(new TraceEntry(Now(), job || (thread is { } entries && entries != id) ? Worker : Loose, null, null, [call]) { Version = 2 }, ++order);
            readStart = ClearIfFull(id);
        }
        if (readStart)
            ReadStart();
    }

    private static string Clean(string part) =>
        part.AsSpan().IndexOfAny(Breaks) < 0
            ? part
            : string.Create(part.Length, part, (written, text) =>
            {
                for (var i = 0; i < text.Length; i++)
                    written[i] = Breaks.Contains(text[i]) ? '?' : text[i];
            });

    /// <summary>A stand-in for a fingerprint, so none reaches the text: <c>-</c> for none, then A to Z in order of first use, then F27, F28 and so on.</summary>
    public string Stand(string? fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint))
            return "-";
        lock (gate)
            return StandLocked(fingerprint);
    }

    // Stand under the lock.
    private string StandLocked(string? fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint))
            return "-";
        if (!standIns.TryGetValue(fingerprint, out var standIn))
        {
            var count = standIns.Count;
            standIn = count < 26 ? ((char)('A' + count)).ToString() : "F" + (count + 1).ToString(CultureInfo.InvariantCulture);
            standIns.Add(fingerprint, standIn);
        }
        return standIn;
    }

    // A binding as a line shows it, under the lock: a stand-in (given as one already when stood), "-" for an empty one.
    private string Shown(string? fingerprint) => stood ? string.IsNullOrEmpty(fingerprint) ? "-" : fingerprint : StandLocked(fingerprint);

    // A binding of a step's event or extras, under the lock: none and empty stay as they are.
    private string? Bound(string? fingerprint) => string.IsNullOrEmpty(fingerprint) ? fingerprint : Shown(fingerprint);

    /// <summary>
    /// The runner begins a step inside the open entry, on the entries' thread, on <paramref name="before"/>, with the event, the facts (as
    /// the trace shows them, with stand-ins; null when they couldn't be read) and the extras it is given. Kept as given until the entry is
    /// stored; anywhere else it does nothing. Allocates nothing.
    /// </summary>
    public void Stepping(in PlaybackState before, in PlaybackEvent happened, PlaybackFacts? facts, in PlaybackExtra extra)
    {
        var id = Environment.CurrentManagedThreadId;
        lock (gate)
        {
            if (!open || thread != id)
                return;
            var ms = Now();
            nowBase ??= extra.Now - ms;
            // The first step of a run inside a run sits under the order of the step one level up that is being carried out.
            var at = running.Count > 0 && happened.Kind != PlaybackEventKind.Answered ? steps[running[^1]].Done + 1 : 0;
            steps.Add(new StepNote
            {
                Ms = ms, Depth = running.Count, Under = at, Event = PlaybackStepText.Relative(happened, before), Facts = facts, Extra = extra,
                Seen = calls.Count,
            });
            running.Add(steps.Count - 1);
        }
    }

    /// <summary>An order of the step under way was carried out, with its answer: a call it made is written followed by it when it wasn't Ok.</summary>
    public void Done(Answer answer)
    {
        var id = Environment.CurrentManagedThreadId;
        lock (gate)
        {
            if (!open || thread != id || running.Count == 0)
                return;
            var at = running[^1];
            var step = steps[at];
            if (answer is Answer.No or Answer.Threw)
            {
                // The order's own call: the last this step made since its order before.
                for (var i = calls.Count - 1; i >= step.Seen; i--)
                {
                    if (calls[i].Step == at)
                    {
                        calls[i] = (calls[i].Call, at, answer);
                        break;
                    }
                }
            }
            step.Done++;
            step.Seen = calls.Count;
            steps[at] = step;
        }
    }

    /// <summary>The step under way ended: <paramref name="after"/> is the state after its orders, with what the runner folded in from their answers.</summary>
    public void Stepped(in PlaybackState after)
    {
        var id = Environment.CurrentManagedThreadId;
        lock (gate)
        {
            if (!open || thread != id || running.Count == 0)
                return;
            var at = running[^1];
            running.RemoveAt(running.Count - 1);
            var step = steps[at];
            step.After = after;
            step.Ended = true;
            steps[at] = step;
        }
    }

    // A step as kept: when it began, where it sits, what it was given (the event's epoch already counted from the state's), the state
    // after it once it ended, how many of its orders were carried out and the calls seen when the last of them was.
    private struct StepNote
    {
        public long Ms;
        public int Depth;
        public int Under;
        public PlaybackEvent Event;
        public PlaybackFacts? Facts;
        public PlaybackExtra Extra;
        public PlaybackState After;
        public bool Ended;
        public int Done;
        public int Seen;
    }

    /// <summary>Whether <paramref name="text"/> is a stand-in <see cref="Stand"/> can give: <c>-</c>, a letter A to Z, or F27, F28 and so on.</summary>
    internal static bool IsStandIn(string text) =>
        text == "-" || text.Length == 1 && char.IsAsciiLetterUpper(text[0]) ||
        text.Length > 2 && text[0] == 'F' && text[1] != '0' &&
        int.TryParse(text.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 27;

    /// <summary>
    /// Empties the ring, forgets the stand-ins and the entries' thread, restarts the clock, resets <see cref="Dropped"/> and drops an
    /// open entry (its scope then stores nothing); then reads the state as it is now as the start state, with the new stand-ins.
    /// </summary>
    public void Clear()
    {
        lock (gate)
            Reset();
        ReadStart();
    }

    // Clear's part under the lock.
    private void Reset()
    {
        ring.Clear();
        standIns.Clear();
        calls.Clear();
        steps.Clear();
        running.Clear();
        nowBase = null;
        clock.Restart();
        thread = null;
        open = false;
        openFacts = null;
        mark = null;
        dropped = 0;
        lastFacts = null;
        started = false;
        clears++;
        start = null;
        lastState = null;
    }

    /// <summary>
    /// Under the lock, on the entries' thread, with no entry open and the stand-ins full: clears as <see cref="Clear"/> does but keeps
    /// the entries' thread (a job's entry must not take it), and counts the lines lost since the last Clear in <see cref="Dropped"/>, at
    /// least one. Never from another thread: a job's call could empty the stand-ins while an entry reads its facts. True when it
    /// cleared: the start state is then read again.
    /// </summary>
    private bool ClearIfFull(int id)
    {
        if (open || thread != id || standIns.Count < StandInLimit)
            return false;
        var lost = Math.Max(1, dropped + ring.Count);
        Reset();
        thread = id;
        dropped = lost;
        return true;
    }

    /// <summary>The start state and the stored lines as version 2 text: a header line, the start line, then the lines, in the order their entries opened.</summary>
    public string Dump()
    {
        ReadStart();
        TraceState? from;
        TraceEntry[] entries;
        lock (gate)
        {
            from = start;
            entries = [.. ring.Select(line => line.Entry)];
        }
        return Dump(from, entries, 2);
    }

    /// <summary>
    /// The header line, <c>start | &lt;state&gt;</c>, then a line an entry: in version 1 <c>&lt;ms&gt; &lt;name&gt; | &lt;facts&gt; |
    /// &lt;state&gt; | &lt;calls&gt;</c>, with <c>-</c> for no facts and no state and the calls joined by <c>; </c>. In version 2, written
    /// when any entry is one, <c>&lt;ms&gt; &lt;name&gt; [&lt;place&gt;] | &lt;facts&gt; | &lt;step&gt; | &lt;state&gt; | &lt;calls&gt;</c>,
    /// with <c>-</c> for no step (<see cref="PlaybackStepText"/>).
    /// </summary>
    public static string Dump(TraceState? start, IEnumerable<TraceEntry> entries)
    {
        var lines = entries as IReadOnlyCollection<TraceEntry> ?? [.. entries];
        return Dump(start, lines, lines.Any(entry => entry.Version == 2) ? 2 : 1);
    }

    private static string Dump(TraceState? start, IEnumerable<TraceEntry> entries, int version)
    {
        var text = new StringBuilder(version == 2 ? HeaderTwo : HeaderOne).Append('\n')
            .Append(StartName).Append(" | ").Append(start?.Text() ?? "-").Append('\n');
        foreach (var entry in entries)
        {
            text.Append(entry.Ms.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(entry.Name);
            if (version == 2 && PlaybackStepText.Mark(entry.Place) is { } mark)
                text.Append(' ').Append(mark);
            text.Append(" | ").Append(entry.Facts?.Text() ?? "-");
            if (version == 2)
                text.Append(" | ").Append(entry.Step is { } step ? PlaybackStepText.Text(step, entry.Ms) : "-");
            text.Append(" | ").Append(entry.State?.Text() ?? "-")
                .Append(" | ").AppendJoin("; ", entry.Calls).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>The entries of a dump (<see cref="Read"/>); anything that isn't a dump throws <see cref="InvalidDataException"/>.</summary>
    public static ImmutableArray<TraceEntry> Parse(string dump) => Read(dump).Entries;

    /// <summary>
    /// Reads the start state and the lines back from <see cref="Dump()"/>, in either version, with <c>\n</c> or <c>\r\n</c> line ends;
    /// anything else throws <see cref="InvalidDataException"/>. A version 2 dump whose ring dropped lines may start inside an entry.
    /// </summary>
    public static (TraceState? Start, ImmutableArray<TraceEntry> Entries) Read(string dump)
    {
        var lines = dump.Split('\n');
        var count = lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
        var version = count == 0 ? 0 : Line(lines[0]) switch
        {
            HeaderOne => 1,
            HeaderTwo => 2,
            _ => 0,
        };
        if (version == 0)
            throw new InvalidDataException("Not a playback trace: its header line is missing.");
        var first = count > 1 ? Line(lines[1]).Split(" | ") : [];
        if (first.Length != 2 || first[0] != StartName)
            throw new InvalidDataException("Line 2 of the playback trace isn't its start line.");
        var from = State(first[1], 2);
        var entries = ImmutableArray.CreateBuilder<TraceEntry>(count - 2);
        for (var i = 2; i < count; i++)
        {
            var parts = Line(lines[i]).Split(" | ");
            if (parts.Length != version + 3)
                throw new InvalidDataException($"Line {i + 1} of the playback trace doesn't have {(version == 1 ? "four" : "five")} parts.");
            var (ms, name, place) = Head(parts[0], version, i + 1);
            PlaybackFacts? facts;
            TraceStep? step = null;
            try
            {
                facts = parts[1] == "-" ? null : PlaybackFacts.Parse(parts[1]);
                if (version == 2 && parts[2] != "-")
                    step = PlaybackStepText.Parse(parts[2], ms);
            }
            catch (InvalidDataException e) { throw new InvalidDataException($"Line {i + 1} of the playback trace: {e.Message}", e); }
            entries.Add(new TraceEntry(ms, name, facts, State(parts[^2], i + 1), parts[^1].Length == 0 ? [] : [.. parts[^1].Split("; ")])
            {
                Version = version,
                Step = step,
                Place = place,
            });
        }
        return (from, entries.MoveToImmutable());
    }

    // A line's time and name, and in version 2 its place after the name.
    private static (long Ms, string Name, TracePlace Place) Head(string head, int version, int line)
    {
        var space = head.IndexOf(' ');
        if (space <= 0 || space == head.Length - 1 ||
            !long.TryParse(head.AsSpan(0, space), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ms))
            throw new InvalidDataException($"Line {line} of the playback trace doesn't start with its time and name.");
        var name = head[(space + 1)..];
        if (version == 1)
            return (ms, name, default);
        var after = name.IndexOf(' ');
        if (after < 0)
            return (ms, name, default);
        if (after == 0 || after == name.Length - 1)
            throw new InvalidDataException($"Line {line} of the playback trace doesn't start with its time and name.");
        try { return (ms, name[..after], PlaybackStepText.Place(name[(after + 1)..])); }
        catch (InvalidDataException e) { throw new InvalidDataException($"Line {line} of the playback trace: {e.Message}", e); }
    }

    private static TraceState? State(string text, int line)
    {
        try { return text == "-" ? null : TraceState.Parse(text); }
        catch (InvalidDataException e) { throw new InvalidDataException($"Line {line} of the playback trace: {e.Message}", e); }
    }

    /// <summary>
    /// The decisions in a dump: every call of every entry but the workers' and the play group's (<c>Group.</c>), without the
    /// mirror calls and the calls the group ordered inside another entry, as <c>&lt;entry&gt;: &lt;call&gt;</c>; then every worker's call.
    /// The answers a version 2 line writes after its calls are left out: a version 2 dump decides as the version 1 dump of the same steps.
    /// </summary>
    public static ImmutableArray<string> Decisions(string dump)
    {
        var entries = Parse(dump);
        var decisions = ImmutableArray.CreateBuilder<string>();
        foreach (var entry in entries.Where(entry => entry.Name != Worker && !entry.Name.StartsWith(Group, StringComparison.Ordinal)))
            decisions.AddRange(entry.Calls.Select(call => PlaybackStepText.Split(call).Call).Where(call => !Mirror(call) && !Marked(call))
                .Select(call => $"{entry.Name}: {call}"));
        foreach (var entry in entries.Where(entry => entry.Name == Worker))
            decisions.AddRange(entry.Calls.Select(call => $"{Worker}: {PlaybackStepText.Split(call).Call}"));
        return decisions.ToImmutable();
    }

    // The calls that only keep the game on the Timeline's playhead and speed.
    private static bool Mirror(string call) =>
        call.StartsWith("Seek@SyncPlayback(", StringComparison.Ordinal) || call.StartsWith("SetSpeed@KeepSpeed(", StringComparison.Ordinal);

    // A call the play group ordered inside another entry: Group.Name>call.
    private static bool Marked(string call) => call.StartsWith(Group, StringComparison.Ordinal) && call.Contains('>');

    private static string Line(string line) => line.EndsWith('\r') ? line[..^1] : line;

    private long Now() => milliseconds?.Invoke() ?? clock.ElapsedMilliseconds;

    // Reads the start state once since the trace was made or cleared, outside the lock: the reader may ask for stand-ins.
    private void ReadStart()
    {
        int at;
        lock (gate)
        {
            if (started || state == null)
                return;
            at = clears;
        }
        var read = state();
        lock (gate)
        {
            if (started || at != clears)
                return;
            started = true;
            start = read;
            lastState ??= read;
        }
    }

    private void End(int ended)
    {
        lock (gate)
        {
            if (!open || ended != openToken)
                return;
        }
        // Read outside the lock, as the facts are.
        var after = state?.Invoke();
        bool readStart;
        lock (gate)
        {
            if (!open || ended != openToken)
                return;
            open = false;
            if (calls.Count > 0 || openFacts is not null && !openFacts.SameButPlayhead(lastFacts) || after is { } now && now != lastState)
            {
                StoreEntry(after);
                if (openFacts is not null)
                    lastFacts = openFacts;
                if (after is { } stored)
                    lastState = stored;
            }
            calls.Clear();
            steps.Clear();
            running.Clear();
            openFacts = null;
            readStart = ClearIfFull(Environment.CurrentManagedThreadId);
        }
        if (readStart)
            ReadStart();
    }

    /// <summary>
    /// Under the lock, the open entry's lines: one when it stepped nothing (its facts, the state after it, its calls); else one a step in
    /// the order they began (what it was given, the state after its orders, their calls), then a line of the entry's own for its calls
    /// outside a step, or for a state its last step of its own didn't leave. A step a throw left unended shows the state after the entry.
    /// </summary>
    private void StoreEntry(TraceState? after)
    {
        if (steps.Count == 0)
        {
            Store(new TraceEntry(openMs, openName, openFacts, after, Calls(-1)) { Version = 2 }, openOrder);
            return;
        }
        var last = openMs;
        TraceState? left = null;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var shown = step.Ended ? step.After.Shown(Shown) : after;
            if (step.Depth == 0)
                left = shown;
            last = Math.Max(last, step.Ms);
            var given = new TraceStep(step.Event with { Print = Bound(step.Event.Print) },
                step.Extra with { Now = step.Extra.Now - (nowBase ?? 0), Played = Bound(step.Extra.Played) });
            Store(new TraceEntry(step.Ms, openName, step.Facts, shown, Calls(i)) { Version = 2, Step = given, Place = new TracePlace(i > 0, step.Depth, step.Under) },
                openOrder);
        }
        var own = Calls(-1);
        if (own.Length > 0 || after is { } end && end != left)
            Store(new TraceEntry(last, openName, null, after, own) { Version = 2, Place = new TracePlace(true, 0, 0) }, openOrder);
    }

    // The open entry's calls a step's orders made (-1: outside a step), as a line writes them.
    private ImmutableArray<string> Calls(int step)
    {
        var made = ImmutableArray.CreateBuilder<string>();
        foreach (var (call, at, answer) in calls)
            if (at == step)
                made.Add(PlaybackStepText.Answered(call, answer));
        return made.ToImmutable();
    }

    private void EndMark(int ended)
    {
        lock (gate)
        {
            if (mark != null && ended == markToken)
                mark = null;
        }
    }

    // Puts the line in its place by order number (an entry ends after the workers' lines made while it was open, and its lines keep their
    // order); a full ring drops its first.
    private void Store(TraceEntry entry, long at)
    {
        var before = ring.Last;
        while (before != null && before.Value.Order > at)
            before = before.Previous;
        if (before == null)
            ring.AddFirst((at, entry));
        else
            ring.AddAfter(before, (at, entry));
        if (ring.Count > Capacity)
        {
            ring.RemoveFirst();
            dropped++;
        }
    }

    /// <summary>
    /// Ends the entry its <see cref="Enter"/> opened, or the play group's mark; the scope of an entry that wasn't opened, or was
    /// cleared, does nothing.
    /// </summary>
    public readonly struct Scope : IDisposable
    {
        private readonly PlaybackTrace? trace;
        private readonly int token;
        private readonly bool marks;

        internal Scope(PlaybackTrace trace, int token, bool marks)
        {
            this.trace = trace;
            this.token = token;
            this.marks = marks;
        }

        public void Dispose()
        {
            if (marks)
                trace?.EndMark(token);
            else
                trace?.End(token);
        }
    }
}
