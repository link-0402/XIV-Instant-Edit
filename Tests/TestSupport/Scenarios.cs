using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace InstantEdit.TestSupport;

/// <summary>
/// Runs a suite's scenarios one after another. An exception that escapes a scenario is reported as a
/// failure with its stack trace and the next scenario still runs; <see cref="Finish"/> prints the summary.
/// Scenarios share the process, so one that changes static state must put it back, as before.
/// <c>--only Name[,Name]</c> runs the scenarios whose name holds one of these with all they run themselves,
/// <c>--list</c> names them and runs none, <c>--part 1/3</c> runs every third one, so a long suite can run as three processes at once.
/// </summary>
public static class Scenarios
{
    private const int Slowest = 10;
    private static readonly string[] Only = Option("--only");
    private static readonly (int Index, int Of) Part = ReadPart();
    private static readonly bool List = Environment.GetCommandLineArgs().Contains("--list");
    private static readonly List<(string Name, TimeSpan Took)> Times = [];
    // How many scenarios deep the run is: one started by another belongs to it.
    private static int count, skipped, depth, wanted;

    public static void Run(Action scenario, [CallerArgumentExpression(nameof(scenario))] string name = "")
    {
        if (!Wanted(name))
            return;
        var clock = Stopwatch.StartNew();
        depth++;
        try { scenario(); }
        catch (Exception e) { Stopped(name, e); }
        finally { depth--; }
        Times.Add((Describe(name), clock.Elapsed));
    }

    public static async Task RunAsync(Func<Task> scenario, [CallerArgumentExpression(nameof(scenario))] string name = "")
    {
        if (!Wanted(name))
            return;
        var clock = Stopwatch.StartNew();
        depth++;
        try { await scenario(); }
        catch (Exception e) { Stopped(name, e); }
        finally { depth--; }
        Times.Add((Describe(name), clock.Elapsed));
    }

    /// <summary>Prints the totals and every failure again; the result is the process exit code.</summary>
    public static int Finish(string suite)
    {
        if (List)
            return 0;
        if (Only.Length > 0 && count == 0)
            Assertions.Fail($"No scenario is named like {string.Join(" or ", Only)}; --list names them");
        var failures = Assertions.Failures;
        Console.WriteLine();
        if (Times.Count > 1)
        {
            Console.WriteLine("Slowest scenarios:");
            foreach (var (name, took) in Times.OrderByDescending(entry => entry.Took).Take(Slowest))
                Console.WriteLine($"  {took.TotalSeconds,6:0.0} s  {name}");
        }
        if (skipped > 0)
            Console.WriteLine($"Only a part of the suite ran: {(Part.Of > 1 ? "--part" : "--only")} left out {skipped} scenarios.");
        if (failures.Count == 0)
        {
            Console.WriteLine($"{suite}: {Assertions.PassCount} passed in {count} scenarios.");
            return 0;
        }
        Console.WriteLine($"{suite}: {failures.Count} failed, {Assertions.PassCount} passed in {count} scenarios.");
        foreach (var failure in failures)
            Console.WriteLine($"  [FAIL] {failure}");
        return 1;
    }

    /// <summary>Whether to run the scenario; counts it, or names it for --list.</summary>
    private static bool Wanted(string expression)
    {
        var name = Describe(expression);
        if (List)
        {
            Console.WriteLine(name);
            return false;
        }
        if (depth == 0 && (Only.Length > 0 && !Only.Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase)) ||
                wanted++ % Part.Of != Part.Index - 1))
        {
            skipped++;
            return false;
        }
        count++;
        return true;
    }

    private static (int Index, int Of) ReadPart()
    {
        if (Option("--part") is not [var value, ..])
            return (1, 1);
        return value.Split('/') is [var index, var of] && int.TryParse(index, out var i) && int.TryParse(of, out var n) && i >= 1 && i <= n
            ? (i, n)
            : throw new ArgumentException("--part needs a part like 1/3.");
    }

    private static string[] Option(string option)
    {
        var args = Environment.GetCommandLineArgs();
        var at = Array.IndexOf(args, option);
        if (at < 0)
            return [];
        var names = at + 1 < args.Length ? args[at + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        return names.Length > 0 ? names : throw new ArgumentException($"{option} needs a value.");
    }

    private static void Stopped(string name, Exception e)
    {
        Assertions.Fail($"{Describe(name)} stopped: {e.GetType().Name}: {e.Message}");
        Console.WriteLine(e);
    }

    /// <summary>"() => Fixture.Run(Check, Reject)" reads as "Fixture.Run".</summary>
    private static string Describe(string expression)
    {
        var arrow = expression.IndexOf("=>", StringComparison.Ordinal);
        var body = (arrow < 0 ? expression : expression[(arrow + 2)..]).Trim();
        if (body.StartsWith("await ", StringComparison.Ordinal))
            body = body[6..].TrimStart();
        var call = body.IndexOf('(');
        return call > 0 ? body[..call] : body;
    }
}
