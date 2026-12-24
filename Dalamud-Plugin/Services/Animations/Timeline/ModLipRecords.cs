using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using InstantEdit.Models;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>A lip made from a sound that a mod's own face pack holds, with the game path (lower case) of the timeline it was saved for.</summary>
internal sealed record ModLipRecord(string Timeline, GeneratedLip Lip);

/// <summary>
/// What an In place save changes in the lip records of the mod in <paramref name="ModRoot"/>: the ones it takes out and the ones it adds,
/// so its undo can take that back (<see cref="ModLipRecords.UndoAsync"/>).
/// </summary>
internal sealed record ModLipRecordsEdit(string ModRoot, List<ModLipRecord> Replaced, List<ModLipRecord> Added);

/// <summary>
/// The lips made from sounds a save copied into the mod itself, kept in the mod root as a library's marker keeps them: a reopened
/// timeline links them to their sounds again, and a later save of that timeline knows which of its lips it no longer plays.
/// </summary>
internal static class ModLipRecords
{
    public const string FileName = "instant-edit-lips.json";
    // Records are never trimmed: a lost record of another timeline would let a later save cut a lip that timeline still plays.
    private const long MaxBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new();

    /// <summary>The records in <paramref name="modRoot"/>; empty when the file is missing, too big or unreadable.</summary>
    public static ImmutableArray<ModLipRecord> Read(string modRoot) => TryRead(modRoot, out var records) ? records : [];

    /// <summary>
    /// Replaces the records of <paramref name="timelines"/> in <paramref name="modRoot"/> with <paramref name="records"/>, keeping the other
    /// timelines' records. While another program holds the
    /// file open (a search indexer or a virus scan reads it for a moment) its read or replace fails: it is tried again after each of
    /// <paramref name="waits"/>. True when the file holds the records; false when it stayed held or is over the size cap (it can't be
    /// read, so the other timelines' records would be lost), left as it was. Records for any other timeline are left out.
    /// </summary>
    public static Task<bool> ReplaceAsync(string modRoot, IReadOnlyCollection<string> timelines, IReadOnlyCollection<ModLipRecord> records,
        IReadOnlyList<TimeSpan> waits)
    {
        var added = Added(timelines, records);
        return RewriteAsync(modRoot, held => [.. held.Where(r => !Names(timelines, r.Timeline)), .. added], waits);
    }

    /// <summary>
    /// What <see cref="ReplaceAsync"/> with these <paramref name="timelines"/> and <paramref name="records"/> changes in a mod that holds
    /// <paramref name="held"/>; null when nothing.
    /// </summary>
    public static ModLipRecordsEdit? Edit(string modRoot, IReadOnlyCollection<string> timelines, ImmutableArray<ModLipRecord> held,
        IReadOnlyCollection<ModLipRecord> records)
    {
        var mine = held.Where(r => Names(timelines, r.Timeline)).ToList();
        var added = Added(timelines, records);
        var edit = new ModLipRecordsEdit(modRoot, [.. mine.Except(added)], [.. added.Except(mine)]);
        return edit.Replaced.Count == 0 && edit.Added.Count == 0 ? null : edit;
    }

    /// <summary>
    /// Takes <paramref name="edit"/> back, waiting as <see cref="ReplaceAsync"/> does, with its result. Every other record stays, also one a
    /// later save into another option added for the same timeline.
    /// </summary>
    public static Task<bool> UndoAsync(ModLipRecordsEdit edit, IReadOnlyList<TimeSpan> waits) =>
        RewriteAsync(edit.ModRoot, held => [.. held.Except(edit.Added).Union(edit.Replaced)], waits);

    /// <summary>
    /// What the undo of <paramref name="journal"/>, about to start, takes back: nothing for a save that wrote none of its files or whose files
    /// are back already, as a later save may have written the same records since.
    /// </summary>
    public static ModLipRecordsEdit? ToUndo(AnimationEditJournal journal) => journal.State is "Prepared" or "FilesUndone" ? null : journal.LipRecords;

    private static List<ModLipRecord> Added(IReadOnlyCollection<string> timelines, IReadOnlyCollection<ModLipRecord> records) =>
        [.. records.Where(r => Names(timelines, r.Timeline)).Select(r => r with { Timeline = r.Timeline.ToLowerInvariant() }).Distinct()];

    private static async Task<bool> RewriteAsync(string modRoot, Func<ImmutableArray<ModLipRecord>, List<ModLipRecord>> change, IReadOnlyList<TimeSpan> waits)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (OverCap(modRoot))
                    return false;
                // Read again each time: a held file must not pass for an empty one, or the other timelines' records would be lost.
                if (TryRead(modRoot, out var held))
                {
                    var kept = change(held);
                    if (kept.SequenceEqual(held))
                        return true;
                    AnimationJournalStore.WriteAtomic(Path.Combine(modRoot, FileName), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(kept, Json)));
                    return true;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
            if (attempt >= waits.Count)
                return false;
            await Task.Delay(waits[attempt]).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads the records in <paramref name="modRoot"/>: none when the file is missing or not valid. False, with none, while it can't be
    /// opened (another program holds it) or is over the size cap: what it holds isn't known.
    /// </summary>
    public static bool TryRead(string modRoot, out ImmutableArray<ModLipRecord> records)
    {
        records = [];
        try
        {
            var path = Path.Combine(modRoot, FileName);
            var info = new FileInfo(path);
            if (!info.Exists)
                return true;
            if (info.Length > MaxBytes)
                return false;
            var read = JsonSerializer.Deserialize<ModLipRecord[]>(File.ReadAllText(path), Json);
            records = read is null ? [] : [.. read.Where(r => r is { Timeline.Length: > 0, Lip: { Name.Length: > 0, SoundPath: not null, AudioHash: not null } })];
            return true;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException)
        {
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The lips <paramref name="held"/> records for <paramref name="timelines"/> that the save no longer plays (not in <paramref name="kept"/>)
    /// and that no record of another timeline names: the ones to leave out of the pack.
    /// </summary>
    public static IReadOnlySet<string> Drops(ImmutableArray<ModLipRecord> held, IReadOnlyCollection<string> timelines, IReadOnlySet<string> kept)
    {
        var others = held.Where(r => !Names(timelines, r.Timeline)).Select(r => r.Lip.Name).ToHashSet(StringComparer.Ordinal);
        return held.Where(r => Names(timelines, r.Timeline) && !kept.Contains(r.Lip.Name) && !others.Contains(r.Lip.Name))
            .Select(r => r.Lip.Name).ToHashSet(StringComparer.Ordinal);
    }

    private static bool Names(IReadOnlyCollection<string> timelines, string timeline) => timelines.Any(t => ModPaths.SameGamePath(t, timeline));

    private static bool OverCap(string modRoot) => new FileInfo(Path.Combine(modRoot, FileName)) is { Exists: true, Length: > MaxBytes };
}
