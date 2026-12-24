using System.Diagnostics;

namespace InstantEdit.Services;

/// <summary>
/// Runs the plugin's unload one named step at a time: a step that throws is logged and the next still runs, so one
/// failure can't leave temporary mods on or edits unsaved. A step that holds the game up is logged with its time.
/// </summary>
/// <param name="failed">Logs a step's exception with a message naming the step.</param>
/// <param name="slow">Logs the message about a slow step.</param>
/// <param name="clock">The time now, from any fixed start; the system's own when null.</param>
internal sealed class UnloadSteps(Action<Exception, string> failed, Action<string> slow, Func<TimeSpan>? clock = null)
{
    /// <summary>A step that takes this long or longer is logged.</summary>
    internal static readonly TimeSpan SlowStep = TimeSpan.FromMilliseconds(100);

    private readonly Func<TimeSpan> _clock = clock ?? (static () => Stopwatch.GetElapsedTime(0));

    /// <summary>Runs <paramref name="step"/> now, on this thread; never throws what it throws.</summary>
    public void Run(string name, Action step)
    {
        var started = _clock();
        try { step(); }
        catch (Exception error) { failed(error, $"Unload step failed: {name}. The steps after it still run."); }
        var took = _clock() - started;
        if (took >= SlowStep)
            slow($"Unload step took {took.TotalMilliseconds:N0} ms: {name}.");
    }
}
