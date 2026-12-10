using System.Globalization;
using InstantEdit.Services.History;

namespace InstantEdit.Ui;

/// <summary> How a history row is shown. </summary>
internal enum HistoryRowState { Done, Undone, Expired, Unfinished }

/// <summary> One line of the History tab: a logged save, or an animation edit that did not finish (no entry). </summary>
internal sealed record HistoryRow(Guid? EntryId, Guid? JournalId, HistoryKind Kind, string Label, string Mod, string Files, DateTimeOffset At,
    HistoryRowState State, DateTimeOffset? UndoneAt, bool CanEditAgain, bool IsBatch, string SearchText)
{
    /// <summary> An unfinished edit's state ("Interrupted", or its journal's state); empty for any other row. </summary>
    public string StateLabel { get; init; } = string.Empty;

    /// <summary> Why an unfinished edit stopped, its journal's message; empty when it has none. </summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary> Pure presentation helpers for the History tab. </summary>
internal static class HistoryViews
{
    public static HistoryRow RowOf(HistoryEntry entry, bool expired)
    {
        var batch = entry.Source == HistorySource.AnimationBatch;
        var journal = entry.Source is HistorySource.Animation or HistorySource.AnimationBatch && Guid.TryParseExact(entry.Record, "N", out var id) ? id : (Guid?)null;
        var extension = entry.Files.Count > 0 ? Path.GetExtension(entry.Files[0].RelativePath) : string.Empty;
        var state = entry.State == HistoryState.Undone ? HistoryRowState.Undone : expired ? HistoryRowState.Expired : HistoryRowState.Done;
        return new HistoryRow(entry.Id, journal, HistoryEntry.KindOf(entry.Source, extension), entry.Label, entry.ModName, FilesSummary(entry),
            entry.LastAt == default ? entry.At : entry.LastAt, state, entry.UndoneAt, entry.Source == HistorySource.Animation && state == HistoryRowState.Done, batch, SearchTextOf(entry));
    }

    /// <param name="state">The journal's state, shown as <see cref="UnfinishedState"/>.</param>
    /// <param name="message">The journal's message, why it stopped.</param>
    public static HistoryRow UnfinishedRow(Guid journalId, string label, string mod, string file, DateTimeOffset at, string state = "", string message = "")
        => new(null, journalId, HistoryKind.Animations, label, mod, file, at, HistoryRowState.Unfinished, null, false, false, $"{mod} {file}")
        {
            StateLabel = UnfinishedState(state),
            Message = message,
        };

    /// <summary> An unfinished edit's journal state as its badge reads: "Interrupted" for a job that stopped midway, else the state itself. </summary>
    public static string UnfinishedState(string state)
        => state is "" or "Prepared" or "ClearingOffsets" ? "Interrupted" : state;

    private static string SearchTextOf(HistoryEntry entry)
        => string.Join(' ', entry.Files.SelectMany(file => new[] { Path.GetFileName(file.RelativePath), Path.GetFileName(file.PreviousRelativePath ?? string.Empty) })
            .Where(name => name.Length > 0).Prepend(entry.ModName));

    /// <summary> Rows by day, newest first with unfinished edits leading their day: Today, Yesterday, Earlier (empty days left out). </summary>
    public static IReadOnlyList<(string Day, IReadOnlyList<HistoryRow> Rows)> Group(IEnumerable<HistoryRow> rows, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = DayOf(now, zone);
        var ordered = rows.OrderBy(row => row.State == HistoryRowState.Unfinished ? 0 : 1).ThenByDescending(row => row.At).ToList();
        var result = new List<(string, IReadOnlyList<HistoryRow>)>();
        foreach (var (name, include) in new (string, Func<DateTime, bool>)[]
                 {
                     ("Today", day => day >= today),
                     ("Yesterday", day => day == today.AddDays(-1)),
                     ("Earlier", day => day < today.AddDays(-1)),
                 })
        {
            var members = ordered.Where(row => include(DayOf(row.At, zone))).ToArray();
            if (members.Length > 0)
                result.Add((name, members));
        }
        return result;
    }

    public static IEnumerable<HistoryRow> Filter(IEnumerable<HistoryRow> rows, string search, HistoryKind? kind)
    {
        var text = search.Trim();
        return rows.Where(row => (kind is null || row.Kind == kind)
            && (text.Length == 0 || row.SearchText.Contains(text, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary> "HH:mm" for today and yesterday, "MM/dd HH:mm" before. </summary>
    public static string Time(HistoryRow row, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(row.At, zone);
        var recent = DayOf(row.At, zone) >= DayOf(now, zone).AddDays(-1);
        return local.ToString(recent ? "HH:mm" : "MM/dd HH:mm", CultureInfo.InvariantCulture);
    }

    public static string FilesSummary(HistoryEntry entry)
    {
        if (entry.Source == HistorySource.AnimationBatch)
            return $"{entry.Files.Count} actors";
        // The files it lists beside the new one are only what it pointed away from.
        if (entry.Source == HistorySource.Physics && entry.Files.Count > 0)
            return Path.GetFileName(entry.Files[0].GamePath.Length > 0 ? entry.Files[0].GamePath : entry.Files[0].RelativePath);
        if (entry.Files.Count == 1)
        {
            var name = Path.GetFileName(entry.Files[0].RelativePath);
            return entry.Source == HistorySource.TextureSession && entry.Saves.Count > 1 ? $"{name} · {entry.Saves.Count} saves" : name;
        }
        return $"{entry.Files.Count} files";
    }

    public static string UndoLine(HistoryEntry entry)
        => entry.Source == HistorySource.AnimationBatch ? $"Undo restores all {entry.Files.Count}."
            : entry.Source == HistorySource.TextureSession ? "Undo restores the original."
            : entry.Source == HistorySource.Physics ? "Undo restores the previous physics and reloads the mod."
            : entry.Files.Count == 1 ? "Undo restores 1 file and reloads the mod."
            : $"Undo restores {entry.Files.Count} files and reloads the mod.";

    public static string TabLabel(int openSessions, int unfinished)
        => openSessions + unfinished == 0 ? "History" : $"History ({openSessions + unfinished})";

    /// <summary> The done animation row or batch whose journal or batch id is <paramref name="journalOrBatch"/>. </summary>
    public static HistoryEntry? ForJournal(IEnumerable<HistoryEntry> entries, Guid journalOrBatch)
    {
        var id = journalOrBatch.ToString("N");
        return entries.FirstOrDefault(entry => entry.State == HistoryState.Done && entry.Source is HistorySource.Animation or HistorySource.AnimationBatch
            && string.Equals(entry.Record, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary> The newest done entry of <paramref name="source"/> for the mod that lists every path (any when none are given). </summary>
    public static HistoryEntry? NewestPreview(IEnumerable<HistoryEntry> entries, HistorySource source, string modDirectory, IReadOnlyCollection<string> relativePaths)
        => entries.Where(entry => entry.State == HistoryState.Done && entry.Source == source
                && string.Equals(entry.ModDirectory, modDirectory, StringComparison.OrdinalIgnoreCase)
                && relativePaths.All(path => entry.Files.Any(file => string.Equals(file.RelativePath, path, StringComparison.OrdinalIgnoreCase))))
            .OrderByDescending(entry => entry.LastAt).FirstOrDefault();

    /// <summary>
    /// The done entry of <paramref name="source"/> for the mod whose file at <paramref name="relativePath"/> holds <paramref name="afterHash"/>:
    /// the save that wrote what the file holds now, not an older save of the same file.
    /// </summary>
    public static HistoryEntry? ForFix(IEnumerable<HistoryEntry> entries, HistorySource source, string modDirectory, string relativePath, string afterHash)
    {
        static string Key(string path) => path.Replace('\\', '/').TrimStart('/');
        var path = Key(relativePath);
        return entries.Where(entry => entry.State == HistoryState.Done && entry.Source == source
                && string.Equals(entry.ModDirectory, modDirectory, StringComparison.OrdinalIgnoreCase)
                && entry.Files.Any(file => string.Equals(Key(file.RelativePath), path, StringComparison.OrdinalIgnoreCase)
                    && afterHash.Length > 0 && string.Equals(file.AfterHash, afterHash, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(entry => entry.LastAt).FirstOrDefault();
    }

    public static HistoryEntry? ForSession(IEnumerable<HistoryEntry> entries, Guid session)
        => entries.FirstOrDefault(entry => entry.Source == HistorySource.TextureSession
            && string.Equals(entry.Record, session.ToString("N"), StringComparison.OrdinalIgnoreCase));

    /// <summary> The done compression rows of these runs and refit rows of these times, newest first. </summary>
    public static IReadOnlyList<HistoryEntry> Covering(IEnumerable<HistoryEntry> entries, IReadOnlySet<Guid> runs, IReadOnlySet<DateTimeOffset> refits)
        => entries.Where(entry => entry.State == HistoryState.Done && entry.Source switch
            {
                HistorySource.Compression => Guid.TryParseExact(entry.Record, "N", out var run) && runs.Contains(run),
                HistorySource.Refit => DateTimeOffset.TryParse(entry.Record, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time) && refits.Contains(time),
                _ => false,
            })
            .OrderByDescending(entry => entry.LastAt).ToArray();

    private static DateTime DayOf(DateTimeOffset at, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(at, zone).Date;
}
