using System.Globalization;
using System.Text;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>
/// What a version 2 line of the trace says a step was given: the event and the extras, as written. Bindings are the trace's stand-ins
/// (an empty one empty); the event's epoch is counted from the state's own before the step (see <see cref="PlaybackStepText.Relative"/>);
/// the extras' clock is the trace's (see <see cref="PlaybackStepText"/>); a text is <c>?</c> when it was set, empty when it was empty.
/// </summary>
internal readonly record struct TraceStep(PlaybackEvent Event, PlaybackExtra Extra);

/// <summary>
/// Where a version 2 line sits in its entry: the entry's first line, or a later one (<see cref="Continues"/>); <see cref="Depth"/> 0 for a
/// step of the entry itself, one more for each run inside a run (an order that runs another event on the same state); and, on the first
/// step of a run inside a run, <see cref="Under"/>: the number, from 1, of the order of the step one level up it ran in. A later step of
/// a run (an asked order's answer) has <see cref="Under"/> 0.
/// </summary>
internal readonly record struct TracePlace(bool Continues, int Depth, int Under);

/// <summary>
/// The text of what a step was given, in a version 2 line of the trace, shared by the plugin's trace and the tests' hands. The event comes
/// first, as its kind's name with its payload in brackets when there is one: <c>flag</c>, <c>epoch=</c>, <c>seconds=</c>, <c>timeline=</c>,
/// <c>print=</c>, <c>actor=</c>, <c>face</c>, <c>loop</c>, <c>asked=</c> (the act of the order that asked), <c>answer=</c>, <c>text</c>. Then
/// the extras that aren't at their defaults: <c>now=</c> (only when the rules' clock isn't the line's time), <c>played=</c>, <c>actor=</c>
/// (the workspace's), <c>groupplaying</c>, <c>nodisplay</c>, <c>faceclip</c>, <c>carried</c>, <c>length=</c>, <c>sought=</c>,
/// <c>unavailable</c>, <c>skeleton</c>, <c>faceproblem</c>, <c>displayerror</c>, <c>buildfailed</c>, <c>stopended</c>. A text is written only
/// as set (<c>name</c>), or <c>name=-</c> when it was set but empty; a binding <c>-</c> when it was set but empty.
/// </summary>
internal static class PlaybackStepText
{
    private const string Empty = "-";

    /// <summary>The step as one part of a line whose time is <paramref name="ms"/>.</summary>
    public static string Text(in TraceStep step, long ms)
    {
        var happened = step.Event;
        var payload = new StringBuilder();
        PlaybackFacts.Word(payload, happened.Flag, "flag");
        if (happened.Epoch != 0)
            PlaybackFacts.Number(payload, "epoch", Number(happened.Epoch));
        if (happened.Seconds != 0)
            PlaybackFacts.Number(payload, "seconds", happened.Seconds.ToString(CultureInfo.InvariantCulture));
        if (happened.Timeline != 0)
            PlaybackFacts.Number(payload, "timeline", Number(happened.Timeline));
        if (happened.Print is { } print)
            PlaybackFacts.Number(payload, "print", Bound(print));
        if (happened.Actor is { } actor)
            PlaybackFacts.Number(payload, "actor", Number(actor));
        PlaybackFacts.Word(payload, happened.Face, "face");
        PlaybackFacts.Word(payload, happened.Loop, "loop");
        if (happened.Asked.Act != PlaybackAct.None)
            PlaybackFacts.Number(payload, "asked", happened.Asked.Act.ToString());
        if (happened.Answer != Answer.None)
            PlaybackFacts.Number(payload, "answer", happened.Answer.ToString());
        Set(payload, happened.Text, "text");

        var text = new StringBuilder(happened.Kind.ToString());
        if (payload.Length > 0)
            text.Append('(').Append(payload).Append(')');
        var extra = step.Extra;
        if (extra.Now != ms)
            PlaybackFacts.Number(text, "now", extra.Now.ToString(CultureInfo.InvariantCulture));
        if (extra.Played is { } played)
            PlaybackFacts.Number(text, "played", Bound(played));
        if (extra.SessionActor is { } session)
            PlaybackFacts.Number(text, "actor", Number(session));
        PlaybackFacts.Word(text, extra.GroupPlaying, "groupplaying");
        PlaybackFacts.Word(text, extra.NoDisplay, "nodisplay");
        PlaybackFacts.Word(text, extra.FaceClip, "faceclip");
        PlaybackFacts.Word(text, extra.Carried, "carried");
        if (extra.BuiltFrames is { } frames)
            PlaybackFacts.Number(text, "length", Number(frames));
        if (extra.Sought != 0)
            PlaybackFacts.Number(text, "sought", Number(extra.Sought));
        Set(text, extra.Unavailable, "unavailable");
        Set(text, extra.Skeleton, "skeleton");
        Set(text, extra.FaceProblem, "faceproblem");
        Set(text, extra.DisplayError, "displayerror");
        Set(text, extra.BuildFailed, "buildfailed");
        PlaybackFacts.Word(text, extra.StopEnded, "stopended");
        return text.ToString();
    }

    /// <summary>Reads a step back from <see cref="Text"/>; text it can't have made throws <see cref="InvalidDataException"/>.</summary>
    public static TraceStep Parse(string text, long ms)
    {
        var space = text.IndexOf(' ');
        var bracket = text.IndexOf('(');
        var kindEnd = bracket >= 0 && (space < 0 || bracket < space) ? bracket : space >= 0 ? space : text.Length;
        var happened = new PlaybackEvent(Named<PlaybackEventKind>(text[..kindEnd], text));
        var rest = text[kindEnd..];
        if (rest.StartsWith('('))
        {
            var close = rest.IndexOf(')');
            if (close < 0)
                throw new InvalidDataException($"The step's event doesn't end: \"{text}\".");
            foreach (var token in rest[1..close].Split(' '))
            {
                happened = token switch
                {
                    "flag" => happened with { Flag = true },
                    "face" => happened with { Face = true },
                    "loop" => happened with { Loop = true },
                    "text" => happened with { Text = "?" },
                    "text=-" => happened with { Text = "" },
                    _ when PlaybackFacts.Value(token, "epoch") is { } epoch => happened with { Epoch = PlaybackFacts.Int(epoch, text) },
                    _ when PlaybackFacts.Value(token, "seconds") is { } seconds => happened with { Seconds = Seconds(seconds, text) },
                    _ when PlaybackFacts.Value(token, "timeline") is { } timeline => happened with { Timeline = PlaybackFacts.UShort(timeline, text) },
                    _ when PlaybackFacts.Value(token, "print") is { } print => happened with { Print = Binding(print, text) },
                    _ when PlaybackFacts.Value(token, "actor") is { } actor => happened with { Actor = PlaybackFacts.UShort(actor, text) },
                    _ when PlaybackFacts.Value(token, "asked") is { } asked => happened with { Asked = new PlaybackOrder(Named<PlaybackAct>(asked, text)) },
                    _ when PlaybackFacts.Value(token, "answer") is { } answer => happened with { Answer = Named<Answer>(answer, text) },
                    _ => throw new InvalidDataException($"Unknown event token \"{token}\" in \"{text}\"."),
                };
            }
            rest = rest[(close + 1)..];
        }
        var extra = default(PlaybackExtra) with { Now = ms };
        foreach (var token in rest.Length == 0 ? [] : rest.TrimStart(' ').Split(' '))
        {
            extra = token switch
            {
                "groupplaying" => extra with { GroupPlaying = true },
                "nodisplay" => extra with { NoDisplay = true },
                "faceclip" => extra with { FaceClip = true },
                "carried" => extra with { Carried = true },
                "stopended" => extra with { StopEnded = true },
                "unavailable" or "unavailable=-" => extra with { Unavailable = Texted(token) },
                "skeleton" or "skeleton=-" => extra with { Skeleton = Texted(token) },
                "faceproblem" or "faceproblem=-" => extra with { FaceProblem = Texted(token) },
                "displayerror" or "displayerror=-" => extra with { DisplayError = Texted(token) },
                "buildfailed" or "buildfailed=-" => extra with { BuildFailed = Texted(token) },
                _ when PlaybackFacts.Value(token, "now") is { } now => extra with { Now = Long(now, text) },
                _ when PlaybackFacts.Value(token, "played") is { } played => extra with { Played = Binding(played, text) },
                _ when PlaybackFacts.Value(token, "actor") is { } actor => extra with { SessionActor = PlaybackFacts.UShort(actor, text) },
                _ when PlaybackFacts.Value(token, "length") is { } length => extra with { BuiltFrames = PlaybackFacts.Int(length, text) },
                _ when PlaybackFacts.Value(token, "sought") is { } sought => extra with { Sought = PlaybackFacts.Int(sought, text) },
                _ => throw new InvalidDataException($"Unknown extra token \"{token}\" in \"{text}\"."),
            };
        }
        var step = new TraceStep(happened, extra);
        // Anything read but written otherwise (another order, a repeat, a default written out) isn't text Text() made.
        if (Text(step, ms) != text)
            throw new InvalidDataException($"Step text out of order or repeated: \"{text}\".");
        return step;
    }

    /// <summary>The line's place as the token after its name: none for an entry's first line, <c>+</c>, or <c>&gt;</c> a level followed by the order's number or <c>+</c>.</summary>
    public static string? Mark(TracePlace place) =>
        !place.Continues ? null
        : place.Depth == 0 ? "+"
        : new string('>', place.Depth) + (place.Under > 0 ? place.Under.ToString(CultureInfo.InvariantCulture) : "+");

    /// <summary>Reads a place back from <see cref="Mark"/> (null for none); a token it can't have made throws <see cref="InvalidDataException"/>.</summary>
    public static TracePlace Place(string? mark)
    {
        if (mark == null)
            return default;
        var depth = 0;
        while (depth < mark.Length && mark[depth] == '>')
            depth++;
        var rest = mark[depth..];
        var place = rest == "+" ? new TracePlace(true, depth, 0)
            : depth > 0 && rest.Length > 0 && rest[0] != '0' && int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var under)
                ? new TracePlace(true, depth, under)
                : throw new InvalidDataException($"Unknown place \"{mark}\".");
        return Mark(place) == mark ? place : throw new InvalidDataException($"Unknown place \"{mark}\".");
    }

    /// <summary>A call as a version 2 line writes it: followed by its answer when that wasn't Ok (<c>=no</c>, <c>=threw</c>).</summary>
    public static string Answered(string call, Answer answer) => answer switch
    {
        Answer.No => call + "=no",
        Answer.Threw => call + "=threw",
        _ => call,
    };

    /// <summary>A call as written, without its answer, and the answer (Ok when none is written).</summary>
    public static (string Call, Answer Answer) Split(string written) =>
        written.EndsWith(")=no", StringComparison.Ordinal) ? (written[..^3], Answer.No)
        : written.EndsWith(")=threw", StringComparison.Ordinal) ? (written[..^6], Answer.Threw)
        : (written, Answer.Ok);

    /// <summary>
    /// The event with its epoch counted from the state's own before the step: the build's for the build's play, the looks' for a look
    /// reload's two steps and a look update's end; the rules only compare the two, so a replay that starts its epochs at 0 decides alike.
    /// </summary>
    public static PlaybackEvent Relative(in PlaybackEvent happened, in PlaybackState before) =>
        happened with { Epoch = happened.Epoch - Own(happened.Kind, before) };

    /// <summary>The event <see cref="Relative"/> wrote, with its epoch on <paramref name="before"/>'s.</summary>
    public static PlaybackEvent Absolute(in PlaybackEvent written, in PlaybackState before) =>
        written with { Epoch = written.Epoch + Own(written.Kind, before) };

    private static int Own(PlaybackEventKind kind, in PlaybackState state) => kind switch
    {
        PlaybackEventKind.BuildPlay => state.BuildEpoch,
        PlaybackEventKind.BeforeReload or PlaybackEventKind.AfterReload or PlaybackEventKind.LooksEnded => state.LooksEpoch,
        _ => 0,
    };

    private static void Set(StringBuilder text, string? value, string name)
    {
        if (value != null)
            PlaybackFacts.Token(text, value.Length == 0 ? name + "=" + Empty : name);
    }

    private static string? Texted(string token) => token.EndsWith("=" + Empty, StringComparison.Ordinal) ? "" : "?";

    private static string Bound(string print) => print.Length == 0 ? Empty : print;

    private static string Binding(string value, string text) => value == Empty ? "" : PlaybackFacts.StandIn(value, text);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static float Seconds(string value, string text) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && float.IsFinite(seconds)
            ? seconds
            : throw new InvalidDataException($"Not a number \"{value}\" in \"{text}\".");

    private static long Long(string value, string text) =>
        long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new InvalidDataException($"Not a number \"{value}\" in \"{text}\".");

    private static T Named<T>(string value, string text) where T : struct, Enum =>
        Enum.TryParse<T>(value, false, out var named) && Enum.IsDefined(named) && named.ToString() == value
            ? named
            : throw new InvalidDataException($"Unknown {typeof(T).Name} \"{value}\" in \"{text}\".");
}
