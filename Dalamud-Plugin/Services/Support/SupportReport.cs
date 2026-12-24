using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace InstantEdit.Services.Support;

/// <summary>What a support report says about this installation, read on the framework thread; the log comes from the file.</summary>
/// <param name="Versions">A program or plugin and its version, or why there is none.</param>
/// <param name="Features">A feature and what stops it; null when it works.</param>
/// <param name="Settings">The settings a problem can depend on, never paths or names.</param>
/// <param name="Private">Text to take out and what stands for it: folders and the character's name.</param>
internal sealed record SupportFacts(
    IReadOnlyList<(string Name, string Version)> Versions,
    IReadOnlyList<(string Name, string? Problem)> Features,
    IReadOnlyList<(string Name, string Value)> Settings,
    IReadOnlyList<(string Text, string Stands)> Private);

/// <summary>
/// The text behind Settings' Copy report: versions, features that don't work, settings and Instant Edit's own lines of dalamud.log, with
/// folders and names taken out. Dalamud-free.
/// </summary>
internal static partial class SupportReport
{
    /// <summary>How much of the log's end is read; the file grows to many megabytes and other plugins fill most of it.</summary>
    internal const int LogBytes = 24 * 1024 * 1024;
    internal const int MaxEntries = 120;
    internal const int MaxEntryLines = 25;
    internal const int MaxLineLength = 400;

    // An entry starts with a time and a level: 2026-12-22 07:03:42.176 +01:00 [INF]. A line without them, such as a stack trace's,
    // belongs to the entry above.
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d+ \S+ \[(?<level>[A-Z]{3})\] ")]
    private static partial Regex EntryStart();

    // A folder no stand-in covers, on a drive, a share or in the user's profile (AppData there is the same for everyone), in either slash,
    // also doubled as JSON has it. Folder names have spaces, so what follows the last slash is only kept when it ends like a file this
    // plugin handles; otherwise it could be a folder too, and goes with the text after it.
    [GeneratedRegex(@"(?:(?<![A-Za-z])[A-Za-z]:(?:\\\\|\\|/)|(?<![\w>\\])\\\\(?:\\\\)?(?=[^\\/\s])|<user>(?:\\\\|\\|/)(?!AppData\b))" +
                    @"(?:(?:(?![A-Za-z]:[\\/])[^\\/:*?""<>|\r\n])+(?<slash>\\\\|\\|/))*" +
                    @"(?:(?<file>(?:(?![A-Za-z]:[\\/])[^\\/:*?""<>|\r\n])*?\.(?:mdl|mtrl|tex|atex|avfx|tga|png|dds|jpe?g|psd|pap|tmb|sklb|skp|phyb|pbd|scd|" +
                    @"wav|ogg|mp3|json|bak|tmp|log|cs|py|dll|exe|blend|fbx|obj|glb|gltf|zip|7z|rar|pmp|ttmp2?|unitypackage|package))\b|" +
                    @"(?:(?![A-Za-z]:[\\/])[^\\/:*?""<>|\r\n])*)", RegexOptions.IgnoreCase)]
    private static partial Regex OtherFolder();

    /// <summary>The report's text at <paramref name="now"/>; <paramref name="log"/> is null when the log couldn't be read.</summary>
    public static string Build(SupportFacts facts, IReadOnlyList<string>? log, DateTimeOffset now)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"XIV Instant Edit report, {now:yyyy-MM-dd HH:mm zzz}").AppendLine();
        foreach (var (name, version) in facts.Versions)
            text.AppendLine($"{name}: {version}");
        var broken = facts.Features.Where(feature => feature.Problem != null).ToList();
        text.AppendLine().AppendLine(broken.Count == 0 ? "Every feature is available." : "Not available:");
        foreach (var (name, problem) in broken)
            text.AppendLine($"- {name}: {problem}");
        text.AppendLine().AppendLine("Settings:");
        foreach (var (name, value) in facts.Settings)
            text.AppendLine($"- {name}: {value}");
        text.AppendLine().AppendLine(log == null ? "dalamud.log could not be read." : log.Count == 0 ? "No Instant Edit lines in dalamud.log." : "Log:");
        foreach (var entry in log ?? [])
            text.AppendLine(entry);
        return Clean(text.ToString(), facts.Private);
    }

    /// <summary>
    /// The last <see cref="MaxEntries"/> entries of Dalamud's log about Instant Edit, oldest first, each with the lines that follow it.
    /// Every plugin writes there, so an entry counts when its first line names <paramref name="plugin"/>; warnings and errors are kept
    /// before information when there are too many. <paramref name="hidden"/> goes (<see cref="Clean"/>) before a long line is cut: half a
    /// folder or name would no longer be recognised.
    /// </summary>
    public static IReadOnlyList<string> Entries(IEnumerable<string> lines, IReadOnlyList<(string Text, string Stands)> hidden, string plugin = "InstantEdit")
    {
        var entries = new List<(bool Problem, List<string> Lines)>();
        List<string>? open = null;
        foreach (var line in lines)
        {
            if (EntryStart().Match(line) is { Success: true } start)
            {
                open = null;
                if (!line.Contains(plugin, StringComparison.Ordinal))
                    continue;
                open = [line];
                entries.Add((start.Groups["level"].Value is "WRN" or "ERR" or "FTL", open));
            }
            else if (open is { Count: < MaxEntryLines } && line.Length > 0)
                open.Add(line);
        }
        var problems = entries.Count(entry => entry.Problem);
        var skipProblems = Math.Max(0, problems - MaxEntries);
        var skipOthers = Math.Max(0, entries.Count - problems - (MaxEntries - (problems - skipProblems)));
        var kept = new List<string>();
        foreach (var (problem, text) in entries)
        {
            ref var skip = ref problem ? ref skipProblems : ref skipOthers;
            if (skip > 0)
                skip--;
            else
                kept.Add(string.Join(Environment.NewLine, text.Select(line => Short(Clean(line, hidden)))));
        }
        return kept;

        static string Short(string line) => line.Length <= MaxLineLength ? line : line[..MaxLineLength] + " (cut)";
    }

    /// <summary>The lines of the last <paramref name="bytes"/> of the log, which Dalamud holds open; null when it can't be read.</summary>
    public static IReadOnlyList<string>? ReadEnd(string path, int bytes = LogBytes)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var cut = file.Length > bytes;
            if (cut)
                file.Seek(-bytes, SeekOrigin.End);
            using var reader = new StreamReader(file, Encoding.UTF8);
            // The first line starts somewhere in the middle.
            if (cut)
                reader.ReadLine();
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
                lines.Add(line);
            return lines;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// <paramref name="text"/> without the reader's folders and names: each private text in any case and slash (longest first, so a folder
    /// inside another keeps its own stand-in), then every other folder. A file keeps its name.
    /// </summary>
    public static string Clean(string text, IEnumerable<(string Text, string Stands)> hidden)
    {
        foreach (var (what, stands) in hidden.Select(entry => (Text: entry.Text.Trim().TrimEnd('\\', '/'), entry.Stands)).Where(entry => entry.Text.Length > 2)
                     .OrderByDescending(entry => entry.Text.Length))
        {
            var back = what.Replace('/', '\\');
            foreach (var spelling in new[] { back.Replace(@"\", @"\\"), back, what.Replace('\\', '/') }.Distinct())
                text = text.Replace(spelling, stands, StringComparison.OrdinalIgnoreCase);
        }
        return OtherFolder().Replace(text, match => match.Groups["file"].Success ? $"<folder>{match.Groups["slash"].Value}{match.Groups["file"].Value}" : "<folder>");
    }
}
