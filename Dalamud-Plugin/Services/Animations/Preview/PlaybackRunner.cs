using System.Collections.Immutable;
using System.Globalization;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>The services and the content side, as the rules' orders reach them. The shell implements it over its port; tests fake it.</summary>
internal interface IPlaybackHands
{
    /// <summary>The facts as they are now: gathered again after a call or a stale mark; <see cref="PlaybackFacts.Unknown"/> when unreadable.</summary>
    PlaybackFacts Facts();

    PlaybackExtra Extra();

    /// <summary>Carries the order out: Ok, No with the service's error text, or Threw with the message when the order's catch catches.</summary>
    (Answer Answer, string? Text) Do(in PlaybackOrder order);

    /// <summary>A step begins, on <paramref name="before"/>, with what the rules are given: for the trace. Nothing by default.</summary>
    void Stepping(in PlaybackState before, in PlaybackEvent happened, PlaybackFacts facts, in PlaybackExtra extra) { }

    /// <summary>An order of the step was carried out, with its answer: for the trace. Nothing by default.</summary>
    void Done(in PlaybackOrder order, Answer answer) { }

    /// <summary>The step's orders are carried out, or one threw out of the loop: the state after them, for the trace. Nothing by default.</summary>
    void Stepped(in PlaybackState after) { }
}

internal delegate (PlaybackState Next, ImmutableArray<PlaybackOrder> Orders) PlaybackStep(PlaybackState state, PlaybackFacts facts,
    PlaybackEvent happened, PlaybackExtra extra, ICollection<string>? rows);

/// <summary>
/// The loop that carries the rules' orders out: it steps the rules, writes the state they give before the first order, then
/// carries the orders out in order through the hands, folding what each call gave back into the state through the rules' own
/// functions. It keeps no copy of the state across an order: a call may run another event on the same state. It tells the hands each
/// step it takes, each order's answer and the state after the step's orders (Stepping, Done, Stepped), and decides nothing on them.
/// </summary>
internal static class PlaybackRunner
{
    private static readonly PlaybackStep Rules = PlaybackRules.Step;

    /// <summary>Steps the rules for what happened and carries the orders out in order; an asking order's answer is stepped at once.</summary>
    public static void Run(ref PlaybackState state, IPlaybackHands hands, PlaybackEvent happened, ICollection<string>? rows = null) =>
        Run(ref state, hands, happened, Rules, rows);

    /// <summary>
    /// The same loop over any step function: the tests' way to check the loop by itself. A throw the order's catch doesn't catch
    /// leaves here, with the state as the step that ordered the call left it.
    /// </summary>
    internal static void Run(ref PlaybackState state, IPlaybackHands hands, PlaybackEvent happened, PlaybackStep step, ICollection<string>? rows = null)
    {
        var next = happened;
        while (true)
        {
            var facts = hands.Facts();
            var extra = hands.Extra();
            hands.Stepping(in state, in next, facts, in extra);
            try
            {
                var (stepped, orders) = step(state, facts, next, extra, rows);
                state = stepped;
                if (orders.IsDefaultOrEmpty)
                    return;
                var answered = false;
                var liveNoted = false;
                for (var i = 0; i < orders.Length; i++)
                {
                    var order = orders[i];
                    // StopLive's try: once one of its calls threw, the ones after it aren't made.
                    if (order.Catch == OrderCatch.LiveNote && liveNoted)
                        continue;
                    var (answer, text) = hands.Do(in order);
                    switch (order.Catch)
                    {
                        case OrderCatch.Guarded:
                            state = PlaybackRules.Guarded(state, answer, text);
                            break;
                        case OrderCatch.StopNote:
                            state = PlaybackRules.Noted(state, order.Catch, answer, text);
                            break;
                        case OrderCatch.LiveNote:
                            state = PlaybackRules.Noted(state, order.Catch, answer, text);
                            liveNoted = answer == Answer.Threw;
                            break;
                    }
                    hands.Done(in order, answer);
                    // One answer per order: an asking order whose throw was caught is stepped once, with Threw.
                    if (order.Asks || order.Catch == OrderCatch.Answer && answer == Answer.Threw)
                    {
                        next = new PlaybackEvent(PlaybackEventKind.Answered, Asked: order, Answer: answer, Text: text);
                        answered = true;
                        break;
                    }
                }
                if (!answered)
                    return;
            }
            finally { hands.Stepped(in state); }
        }
    }
}

/// <summary>
/// The text of a logged call's arguments, shared by the port and the tests' fake hands: bindings come as the trace's stand-ins,
/// numbers in the invariant culture, seconds and speeds to three decimals at most, an absent actor as <c>-</c>. A call without
/// arguments logs none.
/// </summary>
internal static class PlaybackCallText
{
    /// <summary>
    /// <c>&lt;timeline&gt; &lt;binding&gt; &lt;actor&gt; face|body</c>, then <c>paused=&lt;seconds&gt;</c> only for a play that pauses in its
    /// own call, so every play recorded before it reads as before.
    /// </summary>
    public static string Play(ushort timeline, string standIn, ushort? index, bool face, float? pausedAt = null) =>
        $"{Number(timeline)} {standIn} {Index(index)} {(face ? "face" : "body")}{(pausedAt is { } at ? $" paused={Number(at)}" : "")}";

    public static string Pause(bool holdSounds) => holdSounds ? "sounds" : "nosounds";

    public static string Seek(float seconds, string standIn) => $"{Number(seconds)} {standIn}";

    public static string SetSpeed(float speed) => Number(speed);

    public static string ShowMod(ushort index, int files) => $"{Number(index)} {Number(files)}files";

    public static string Redraw(ushort index) => Number(index);

    public static string StartDisplay(ushort actorIndex, string standIn) => $"{Number(actorIndex)} {standIn}";

    private static string Index(ushort? index) => index is { } value ? Number(value) : "-";

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Number(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
