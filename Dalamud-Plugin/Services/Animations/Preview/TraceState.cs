using System.Globalization;
using System.Text;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>The built preview Live runs over: its binding (a stand-in in the trace), its timeline and actor, and its length in frames when the document changed it.</summary>
internal readonly record struct LiveOver(string Print, ushort Timeline, ushort Actor, int? Frames);

/// <summary>The built preview's play, owed until the character shows: its binding (a stand-in in the trace), timeline, actor, face and loop.</summary>
internal readonly record struct OwedPlay(string Print, ushort Timeline, ushort? Actor, bool Face, bool Loop);

/// <summary>
/// What the trace shows of the Timeline's own playback state (<see cref="PlaybackState.Shown"/>), after an entry: what plays (the
/// binding as a stand-in, its timeline, actor, face and loop), what was carried across a start, the jobs it waits on, Live's flags and
/// whether an error is set. No generation, time, hash or text: a deadline and an error are only "set". The default is <c>idle</c>.
/// <see cref="Text"/> writes it as one part of a trace line and <see cref="Parse"/> reads it back. After a redraw from outside: the
/// frame the clip was on (<see cref="Away"/>, <c>away=</c>) and the clip time it goes back to once it plays again, in milliseconds
/// (<see cref="Again"/>, written in seconds to three decimals, <c>again=1.600</c>), each only when set. A job's step owed until the
/// character shows, each only when set: a look reload's (<see cref="ReloadOwed"/>, <c>reloadowed</c>) and the build's play
/// (<see cref="BuildOwed"/>, <c>build(print=A timeline=3182 actor=201 face loop)</c>, before the built preview Live runs over). The wait
/// for this redraw went on at its deadline with the character drawn and not shown (<see cref="PastDeadline"/>, <c>pastdeadline</c>), only
/// when set. A save's start owed until the character its stop redrew shows (<see cref="SaveOwed"/>, <c>saveowed</c>, cell 14), only when
/// set. The play group's started mark is <c>started</c> for a start from frame 0, <c>started=toframe</c> for a clip played again after
/// a redraw and <c>started=noplay</c> for one with no play of its own (<see cref="StartedAs"/>). The preview error is the why a wait's turn
/// ended on with no playback, which GPose's return clears (<see cref="UnavailableAtTurn"/>, <c>turnunavailable</c> after <c>previewerror</c>),
/// only when set: a recording made before it reads as not set. Live started over a built preview let go of its display for a look reload,
/// whose play puts the build back onto the shared frame (<see cref="LiveReloaded"/>, <c>livereloaded</c> after <c>liveredrawn</c>, review M2),
/// only when set; a recording made before it reads as not set. The redraw a hand-over held for an actor (<see cref="HeldRedraw"/>,
/// <c>heldredraw=201</c> after <c>saveowed</c>), only when set; a recording made before it reads as not set.
/// </summary>
internal readonly record struct TraceState(string? Print, ushort Timeline, ushort? Actor, bool Face, bool Loop, bool RepeatArmed, bool Job,
    bool Waiting, bool LiveWanted, bool LiveStarted, bool LiveRedrawn, bool LiveAfterPreview, bool LiveLooks, bool DrawWait, int? ReloadHold,
    bool MemberStarted, bool PreviewError, bool LiveError, LiveOver? LivePreview, int? Away = null, int? Again = null, OwedPlay? BuildOwed = null,
    bool ReloadOwed = false, bool PastDeadline = false, GroupStart StartedAs = GroupStart.None, bool SaveOwed = false, bool UnavailableAtTurn = false,
    bool LiveReloaded = false, ushort? HeldRedraw = null)
{
    private const string Idle = "idle";

    /// <summary>The state as tokens in the record's order, as <see cref="PlaybackFacts.Text"/> writes them; <c>idle</c> when every field is at its default.</summary>
    public string Text()
    {
        var text = new StringBuilder();
        if (Print is { } print)
            PlaybackFacts.Number(text, "print", print);
        if (Timeline != 0)
            PlaybackFacts.Number(text, "timeline", Timeline.ToString(CultureInfo.InvariantCulture));
        if (Actor is { } actor)
            PlaybackFacts.Number(text, "actor", actor.ToString(CultureInfo.InvariantCulture));
        PlaybackFacts.Word(text, Face, "face");
        PlaybackFacts.Word(text, Loop, "loop");
        PlaybackFacts.Word(text, RepeatArmed, "armed");
        PlaybackFacts.Word(text, Job, "job");
        PlaybackFacts.Word(text, Waiting, "waiting");
        PlaybackFacts.Word(text, LiveWanted, "live");
        PlaybackFacts.Word(text, LiveStarted, "livestarted");
        PlaybackFacts.Word(text, LiveRedrawn, "liveredrawn");
        PlaybackFacts.Word(text, LiveReloaded, "livereloaded");
        PlaybackFacts.Word(text, LiveAfterPreview, "liveafter");
        PlaybackFacts.Word(text, LiveLooks, "livelooks");
        PlaybackFacts.Word(text, DrawWait, "drawwait");
        if (ReloadHold is { } hold)
            PlaybackFacts.Number(text, "hold", hold.ToString(CultureInfo.InvariantCulture));
        if (Away is { } away)
            PlaybackFacts.Number(text, "away", away.ToString(CultureInfo.InvariantCulture));
        if (Again is { } again)
            PlaybackFacts.Number(text, "again", (again / 1000m).ToString("0.000", CultureInfo.InvariantCulture));
        PlaybackFacts.Word(text, ReloadOwed, "reloadowed");
        PlaybackFacts.Word(text, PastDeadline, "pastdeadline");
        PlaybackFacts.Word(text, SaveOwed, "saveowed");
        if (HeldRedraw is { } heldFor)
            PlaybackFacts.Number(text, "heldredraw", heldFor.ToString(CultureInfo.InvariantCulture));
        if (MemberStarted && StartedAs is GroupStart.ToFrame or GroupStart.NoPlay)
            PlaybackFacts.Number(text, "started", StartedAs == GroupStart.ToFrame ? "toframe" : "noplay");
        else
            PlaybackFacts.Word(text, MemberStarted, "started");
        PlaybackFacts.Word(text, PreviewError, "previewerror");
        PlaybackFacts.Word(text, UnavailableAtTurn, "turnunavailable");
        PlaybackFacts.Word(text, LiveError, "liveerror");
        if (BuildOwed is { } owed)
        {
            var group = new StringBuilder();
            PlaybackFacts.Number(group, "print", owed.Print);
            PlaybackFacts.Number(group, "timeline", owed.Timeline.ToString(CultureInfo.InvariantCulture));
            if (owed.Actor is { } owedActor)
                PlaybackFacts.Number(group, "actor", owedActor.ToString(CultureInfo.InvariantCulture));
            PlaybackFacts.Word(group, owed.Face, "face");
            PlaybackFacts.Word(group, owed.Loop, "loop");
            PlaybackFacts.Token(text, $"build({group})");
        }
        if (LivePreview is { } over)
        {
            var group = new StringBuilder();
            PlaybackFacts.Number(group, "print", over.Print);
            PlaybackFacts.Number(group, "timeline", over.Timeline.ToString(CultureInfo.InvariantCulture));
            PlaybackFacts.Number(group, "actor", over.Actor.ToString(CultureInfo.InvariantCulture));
            if (over.Frames is { } frames)
                PlaybackFacts.Number(group, "length", frames.ToString(CultureInfo.InvariantCulture));
            PlaybackFacts.Token(text, $"over({group})");
        }
        return text.Length == 0 ? Idle : text.ToString();
    }

    /// <summary>Reads a state back from <see cref="Text"/>; text it can't have made throws <see cref="InvalidDataException"/>.</summary>
    public static TraceState Parse(string text)
    {
        var state = default(TraceState);
        if (text == Idle)
            return state;
        var head = text;
        var at = text.IndexOf("over(", StringComparison.Ordinal);
        if (at >= 0)
        {
            if (!text.EndsWith(')'))
                throw new InvalidDataException($"The state's built preview doesn't end: \"{text}\".");
            head = text[..at].TrimEnd(' ');
            state = state with { LivePreview = ParseOver(text[(at + 5)..^1], text) };
        }
        var owed = head.IndexOf("build(", StringComparison.Ordinal);
        if (owed >= 0)
        {
            if (!head.EndsWith(')'))
                throw new InvalidDataException($"The state's owed build doesn't end: \"{text}\".");
            state = state with { BuildOwed = ParseOwed(head[(owed + 6)..^1], text) };
            head = head[..owed].TrimEnd(' ');
        }
        foreach (var token in head.Length == 0 ? [] : head.Split(' '))
        {
            state = token switch
            {
                "face" => state with { Face = true },
                "loop" => state with { Loop = true },
                "armed" => state with { RepeatArmed = true },
                "job" => state with { Job = true },
                "waiting" => state with { Waiting = true },
                "live" => state with { LiveWanted = true },
                "livestarted" => state with { LiveStarted = true },
                "liveredrawn" => state with { LiveRedrawn = true },
                "livereloaded" => state with { LiveReloaded = true },
                "liveafter" => state with { LiveAfterPreview = true },
                "livelooks" => state with { LiveLooks = true },
                "drawwait" => state with { DrawWait = true },
                "reloadowed" => state with { ReloadOwed = true },
                "pastdeadline" => state with { PastDeadline = true },
                "saveowed" => state with { SaveOwed = true },
                "started" => state with { MemberStarted = true },
                "previewerror" => state with { PreviewError = true },
                "turnunavailable" => state with { UnavailableAtTurn = true },
                "liveerror" => state with { LiveError = true },
                _ when PlaybackFacts.Value(token, "print") is { } print => state with { Print = PlaybackFacts.StandIn(print, text) },
                _ when PlaybackFacts.Value(token, "timeline") is { } timeline => state with { Timeline = PlaybackFacts.UShort(timeline, text) },
                _ when PlaybackFacts.Value(token, "actor") is { } actor => state with { Actor = PlaybackFacts.UShort(actor, text) },
                _ when PlaybackFacts.Value(token, "hold") is { } hold => state with { ReloadHold = PlaybackFacts.Int(hold, text) },
                _ when PlaybackFacts.Value(token, "away") is { } away => state with { Away = PlaybackFacts.Int(away, text) },
                _ when PlaybackFacts.Value(token, "heldredraw") is { } heldFor => state with { HeldRedraw = PlaybackFacts.UShort(heldFor, text) },
                _ when PlaybackFacts.Value(token, "again") is { } again => state with { Again = Milliseconds(again, text) },
                _ when PlaybackFacts.Value(token, "started") is { } how => state with
                {
                    MemberStarted = true,
                    StartedAs = how switch
                    {
                        "toframe" => GroupStart.ToFrame,
                        "noplay" => GroupStart.NoPlay,
                        _ => throw new InvalidDataException($"Unknown start \"{how}\" in \"{text}\"."),
                    },
                },
                _ => throw new InvalidDataException($"Unknown state token \"{token}\" in \"{text}\"."),
            };
        }
        // Anything read but written otherwise (another order, a repeat, a zero written out, an empty state) isn't text Text() made.
        if (state.Text() != text)
            throw new InvalidDataException($"State text out of order or repeated: \"{text}\".");
        return state;
    }

    // Seconds to three decimals as whole milliseconds; written otherwise than Text() writes them, Parse refuses the whole.
    private static int Milliseconds(string value, string text) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) && seconds <= int.MaxValue / 1000m
            ? (int)(seconds * 1000)
            : throw new InvalidDataException($"Not a number \"{value}\" in \"{text}\".");

    private static LiveOver ParseOver(string group, string text)
    {
        var over = new LiveOver("", 0, 0, null);
        foreach (var token in group.Split(' '))
        {
            over = token switch
            {
                _ when PlaybackFacts.Value(token, "print") is { } print => over with { Print = PlaybackFacts.StandIn(print, text) },
                _ when PlaybackFacts.Value(token, "timeline") is { } timeline => over with { Timeline = PlaybackFacts.UShort(timeline, text) },
                _ when PlaybackFacts.Value(token, "actor") is { } actor => over with { Actor = PlaybackFacts.UShort(actor, text) },
                _ when PlaybackFacts.Value(token, "length") is { } length => over with { Frames = PlaybackFacts.Int(length, text) },
                _ => throw new InvalidDataException($"Unknown built preview token \"{token}\" in \"{text}\"."),
            };
        }
        return over;
    }

    private static OwedPlay ParseOwed(string group, string text)
    {
        var owed = new OwedPlay("", 0, null, false, false);
        foreach (var token in group.Split(' '))
        {
            owed = token switch
            {
                "face" => owed with { Face = true },
                "loop" => owed with { Loop = true },
                _ when PlaybackFacts.Value(token, "print") is { } print => owed with { Print = PlaybackFacts.StandIn(print, text) },
                _ when PlaybackFacts.Value(token, "timeline") is { } timeline => owed with { Timeline = PlaybackFacts.UShort(timeline, text) },
                _ when PlaybackFacts.Value(token, "actor") is { } actor => owed with { Actor = PlaybackFacts.UShort(actor, text) },
                _ => throw new InvalidDataException($"Unknown owed build token \"{token}\" in \"{text}\"."),
            };
        }
        return owed;
    }
}
