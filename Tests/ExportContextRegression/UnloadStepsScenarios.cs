using InstantEdit.Services;
using InstantEdit.Services.PenumbraMods;
using static InstantEdit.TestSupport.Assertions;

/// <summary>The plugin's unload: one step that throws or takes long is logged by name and never stops the steps after it.</summary>
internal static class UnloadStepsScenarios
{
    public static void Run()
    {
        ThrowingStepIsLoggedAndTheNextRuns();
        SlowStepIsReported();
        AThrowingHandlerStopsNoOther();
    }

    private static event Action<int>? Redrawn;

    /// <summary>Penumbra's events (PenumbraIpc): a handler that throws is reported, and the ones after it still hear of the event.</summary>
    private static void AThrowingHandlerStopsNoOther()
    {
        var heard = new List<string>();
        var failures = new List<string>();
        void Raise(int index) => EventHandlers.Raise(Redrawn, handler => handler(index), e => failures.Add(e.Message));
        Raise(1);
        Require(failures.Count == 0, "events: one nobody listens to raises nothing");
        Redrawn += index => heard.Add($"first {index}");
        Redrawn += _ => throw new InvalidOperationException("The handler failed.");
        Redrawn += index => heard.Add($"last {index}");
        Raise(7);
        Require(heard.SequenceEqual(["first 7", "last 7"]) && failures.SequenceEqual(["The handler failed."]),
            $"events: every handler hears of an event, also after one that throws ({string.Join(", ", heard)})");
    }

    private static void ThrowingStepIsLoggedAndTheNextRuns()
    {
        var ran = new List<string>();
        var failures = new List<(Exception Error, string Message)>();
        var slow = new List<string>();
        var steps = new UnloadSteps((error, message) => failures.Add((error, message)), slow.Add, () => TimeSpan.Zero);
        var thrown = new InvalidOperationException("already gone");

        steps.Run("first service", () => ran.Add("first"));
        steps.Run("second service", () =>
        {
            ran.Add("second");
            throw thrown;
        });
        steps.Run("third service", () => ran.Add("third"));
        steps.Run("settings", () => ran.Add("settings"));

        Require(ran.SequenceEqual(["first", "second", "third", "settings"]), "unload: every step runs, in order, after one that throws");
        Require(failures.Count == 1 && ReferenceEquals(failures[0].Error, thrown) && failures[0].Message.Contains("second service"),
            "unload: only the step that threw is logged, with its name and exception");
        Require(slow.Count == 0, "unload: quick steps aren't reported as slow");
    }

    private static void SlowStepIsReported()
    {
        var now = TimeSpan.FromHours(5);
        var failures = new List<string>();
        var slow = new List<string>();
        var steps = new UnloadSteps((_, message) => failures.Add(message), slow.Add, () => now);

        steps.Run("quick service", () => now += UnloadSteps.SlowStep - TimeSpan.FromMilliseconds(1));
        Require(slow.Count == 0, "unload: a step just under the limit isn't reported");

        steps.Run("slow service", () => now += TimeSpan.FromMilliseconds(250));
        Require(slow.Count == 1 && slow[0].Contains("slow service") && slow[0].Contains("250") && failures.Count == 0,
            "unload: a slow step is reported with its name and its own time");

        steps.Run("stuck service", () =>
        {
            now += TimeSpan.FromMilliseconds(300);
            throw new TimeoutException();
        });
        Require(slow.Count == 2 && slow[1].Contains("stuck service") && failures.Count == 1 && failures[0].Contains("stuck service"),
            "unload: a step that is slow and then throws is logged as both");
    }
}
