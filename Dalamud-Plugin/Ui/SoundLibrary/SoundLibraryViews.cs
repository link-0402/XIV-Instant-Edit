using System.Collections.Immutable;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;

namespace InstantEdit.Ui.SoundLibrary;

/// <summary>
/// What the Sound library window's list says about one file, read once: how many sound entries it has, the first one's type and
/// sound count, and whether a random set in it holds more than the 16 sounds the game plays.
/// </summary>
internal sealed record SoundFileFacts(int Sounds, int Type, int Entries, bool PastPlayed);

/// <summary>One row of the Sound library window's list: a file the library has, or a new sound.</summary>
internal sealed record SoundLibraryRow(string GamePath, string Name, string Count, bool Warning, bool Edited, bool New, bool Removed,
    bool Converting, string? Failed, SoundLibraryBlock Block);

/// <summary>The rows of one folder of the library.</summary>
internal sealed record SoundLibraryGroup(string Folder, ImmutableArray<SoundLibraryRow> Rows);

/// <summary>The Sound library window's list, banners and footer, worked out from its pending changes. Dalamud-free.</summary>
internal static class SoundLibraryViews
{
    /// <summary>Under the list.</summary>
    public const string DropHint = "Drop audio files here to add them.";

    /// <summary>In place of the controls for a sound the panel can't change (a cycle and the other kinds).</summary>
    public const string CantEdit = "This kind of sound can't be edited here.";

    public static string GoesInto(string library) => $"Added to {library} when you save.";

    public static string DiscardQuestion(string library) => $"Discard changes to {library}?";

    /// <summary>The facts of a file read as <paramref name="model"/>; null when it has no sounds.</summary>
    public static SoundFileFacts? Facts(ScdModel model)
    {
        if (model.Sounds.Count == 0)
            return null;
        var first = model.Sounds[0];
        var past = model.Sounds.Any(sound => sound.Type == ScdSound.GroupRandom &&
                                             (sound.Entries.Count > ScdEdits.MaxPlayedSounds || ScdEdits.PastPlayedShare(sound) > 0));
        return new SoundFileFacts(model.Sounds.Count, first.Type, first.Entries.Count, past);
    }

    /// <summary>"One sound", "3 sounds", "3 sounds in file" for a file with several sound entries, "Cycle"; empty while unknown.</summary>
    public static string CountText(SoundFileFacts? facts) => facts switch
    {
        null => "",
        { Sounds: > 1 } => $"{facts.Sounds} sounds in file",
        { Type: ScdSound.Cycle } => "Cycle",
        { Entries: 1 } => "1 sound",
        _ => $"{facts.Entries} sounds",
    };

    /// <summary>Whether the window's controls change a sound of this type: a one-shot (or any plain sound) and a random set.</summary>
    public static bool Editable(int type) => type is ScdSound.Normal or ScdSound.GroupRandom;

    /// <summary>
    /// The library's files and new sounds whose file name holds <paramref name="filter"/>, by folder in path order, with their marks.
    /// <paramref name="facts"/> gives a file's facts by game path (as edited, where the window has them); null while unknown.
    /// </summary>
    public static ImmutableArray<SoundLibraryGroup> Groups(SoundLibraryEdits edits, Func<string, SoundFileFacts?> facts, string filter)
    {
        var text = filter.Trim();
        bool Shown(string path) => text.Length == 0 || Path.GetFileName(path).Contains(text, StringComparison.OrdinalIgnoreCase);
        var edited = edits.Edits.Keys.Select(key => key.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new List<SoundLibraryRow>();
        foreach (var file in edits.Contents.Files.Where(file => Shown(file.GamePath)))
        {
            var known = facts(file.GamePath);
            rows.Add(new SoundLibraryRow(file.GamePath, Path.GetFileName(file.GamePath), CountText(known), known?.PastPlayed == true,
                edited.Contains(file.GamePath), false, edits.Removed.Contains(file.GamePath), false, null, file.Block));
        }
        foreach (var added in edits.Added.Where(added => Shown(added.GamePath)))
        {
            var converting = added.Bytes is null && added.Error is null;
            var known = added.Bytes is null ? null : facts(added.GamePath);
            rows.Add(new SoundLibraryRow(added.GamePath, Path.GetFileName(added.GamePath),
                converting ? "Converting" : added.Error is not null ? "Failed" : CountText(known), known?.PastPlayed == true,
                edited.Contains(added.GamePath), true, false, converting, added.Error, SoundLibraryBlock.None));
        }
        return [.. rows.GroupBy(row => Folder(row.GamePath), StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new SoundLibraryGroup(group.Key, [.. group.OrderBy(row => row.GamePath, StringComparer.OrdinalIgnoreCase)]))];
    }

    /// <summary>A game path's folder, as the list heads its group.</summary>
    public static string Folder(string gamePath) => gamePath.Replace('\\', '/') is var path && path.LastIndexOf('/') is >= 0 and var at ? path[..at] : "";

    /// <summary>
    /// Why the pending changes can't be saved, as soon as the window knows: the library's own problem, a file in options that is edited
    /// or marked for removal, an edited file other paths share, then what the last save found (<paramref name="saveRefusals"/>).
    /// </summary>
    public static ImmutableArray<string> Banners(SoundLibraryEdits edits, IEnumerable<string> saveRefusals)
    {
        var contents = edits.Contents;
        var banners = new List<string>();
        if (contents.Problem is { } problem)
            banners.Add(problem);
        foreach (var file in contents.Files.Where(file => file.Block != SoundLibraryBlock.None))
        {
            var name = Path.GetFileNameWithoutExtension(file.GamePath);
            var removed = edits.Removed.Contains(file.GamePath);
            var edited = edits.Edits.Keys.Any(key => string.Equals(key.Path, file.GamePath, StringComparison.OrdinalIgnoreCase));
            if (file.Block == SoundLibraryBlock.InOptions && (removed || edited))
                banners.Add($"{name} is used by options in {contents.Name}, so it can't be changed here.");
            else if (file.Block == SoundLibraryBlock.Shared && edited && !removed)
                banners.Add($"{name} is shared with other paths in {contents.Name}, so it can't be changed here.");
        }
        banners.AddRange(saveRefusals);
        return [.. banners.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Why a file's controls only show it: it is in options of the library or shared with other paths; null when they change it.</summary>
    public static string? Blocked(SoundLibraryFile file, string library) => file.Block switch
    {
        SoundLibraryBlock.InOptions => $"{Path.GetFileNameWithoutExtension(file.GamePath)} is used by options in {library}, so it can't be changed here.",
        SoundLibraryBlock.Shared => $"{Path.GetFileNameWithoutExtension(file.GamePath)} is shared with other paths in {library}, so it can't be changed here.",
        _ => null,
    };

    /// <summary>Whether Remove is offered on a row: a new sound, or a file not in options (a shared one only loses its path).</summary>
    public static bool CanRemove(SoundLibraryRow row) => !row.Removed && row.Block != SoundLibraryBlock.InOptions;

    /// <summary>
    /// Whether Save can run: something is pending, nothing runs, no banner stands, no new sound is still converting and no sound for a
    /// set is still being added (<paramref name="placing"/>).
    /// </summary>
    public static bool CanSave(SoundLibraryEdits edits, bool busy, IReadOnlyCollection<string> banners, bool placing = false) =>
        edits.Dirty && !busy && !placing && banners.Count == 0 && !edits.Added.Any(added => added.Bytes is null && added.Error is null);

    /// <summary>Why Save waits for a sound still converting.</summary>
    public static string Waiting(string name) => $"Wait for {name} to finish converting.";

    /// <summary>Why the History tab can't undo a library while the window saves it.</summary>
    public const string SavingBlock = "The Sound library window is saving it.";

    /// <summary>
    /// Whether a save of <paramref name="library"/> failed on the way (a file it couldn't read, back up or write, then put back), so
    /// Save can run again: shown as a message, not a banner. A refusal that needs the library read again stays a banner.
    /// </summary>
    public static bool Retryable(string error, string library) => error.StartsWith($"{library} couldn't be saved. ", StringComparison.Ordinal);
}

/// <summary>
/// Files picked to go into one sound's set, converted and placed one after another in the order picked, as the Timeline adds several:
/// once the set holds the 16 sounds the game plays, the rest aren't converted. Several files end with one line for them all
/// (<see cref="Note"/>). Dalamud-free.
/// </summary>
internal sealed class SoundPlaceBatch(int generation, TimelineSoundKey key, string? replaceId, IReadOnlyList<string> files)
{
    private readonly Queue<string> waiting = new(files);
    private readonly List<(string Name, string Error)> failed = [];
    private readonly List<string> full = [];
    private int added;

    public int Generation { get; } = generation;
    public TimelineSoundKey Key { get; } = key;
    public string? ReplaceId { get; } = replaceId;
    public int Total { get; } = files.Count;

    /// <summary>The file converting now, with its name; null between files.</summary>
    public (string Name, Task<TimelineImport> Task)? Converting { get; set; }

    /// <summary>The name of the file converting now, else the next one; null once none is left.</summary>
    public string? Name => Converting?.Name ?? (waiting.TryPeek(out var next) ? Path.GetFileName(next) : null);

    /// <summary>The next file to convert, taken off the queue; null when none is left.</summary>
    public string? Next() => waiting.TryDequeue(out var next) ? next : null;

    /// <summary>
    /// Counts the file <paramref name="name"/>: placed, or not with <paramref name="error"/> (null: nothing to say, it was cancelled).
    /// A set that is full takes none of the files left either, so they aren't converted.
    /// </summary>
    public void Placed(string name, bool placed, string? error)
    {
        if (placed)
            added++;
        else if (error == TimelineWindowViews.SetFullError(name))
        {
            full.Add(name);
            full.AddRange(waiting.Select(file => Path.GetFileName(file)));
            waiting.Clear();
        }
        else if (error != null)
            failed.Add((name, error));
    }

    /// <summary>The one line for several files (<see cref="TimelineWindowViews.SoundBatchNote"/>); null for one file, or when none was placed or failed.</summary>
    public (string Text, bool Error)? Note() =>
        Total < 2 || added == 0 && failed.Count == 0 && full.Count == 0 ? null : TimelineWindowViews.SoundBatchNote(Total, added, failed, full);
}
