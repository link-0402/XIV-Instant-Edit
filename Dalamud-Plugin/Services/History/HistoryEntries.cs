using System.Text.Json;
using InstantEdit.Models;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Services.Backups;

namespace InstantEdit.Services.History;

/// <summary>What a preview writer's caller names its save in the history.</summary>
internal sealed record HistoryNote(HistorySource Source, string Label);

/// <summary>An animation save as the history lists it, read from its journal when it was saved.</summary>
internal sealed record AnimationSave(Guid JournalId, Guid? Batch, string Label, IReadOnlyList<HistoryFile> Files, DateTimeOffset At);

/// <summary>The history entries each writer adds. Dalamud-free.</summary>
internal static class HistoryEntries
{
    /// <summary>One entry for a save through the preview writer, named after the first file's mod ("A and 2 more" over several).</summary>
    public static HistoryEntry Preview(HistoryNote note, IReadOnlyList<HistoryFile> files, DateTimeOffset at)
    {
        if (files.Count == 0)
            throw new ArgumentException("A history entry needs a file.", nameof(files));
        var first = files[0];
        var more = files.Select(file => file.ModDirectory).Distinct(StringComparer.OrdinalIgnoreCase).Count() - 1;
        return new HistoryEntry
        {
            Source = note.Source,
            Label = note.Label,
            ModDirectory = first.ModDirectory,
            ModName = more == 0 ? first.ModName : $"{first.ModName} and {more} more",
            At = at,
            LastAt = at,
            Files = [.. files],
            State = HistoryState.Done,
        };
    }

    /// <summary>
    /// One entry for a model export over files the mod already had: a Blender import ("Imported from Blender"), a race export
    /// ("Race export", its one file the imported model's restore point) or sizes ("Sizes export", one file per size it replaced).
    /// </summary>
    public static HistoryEntry Model(HistorySource source, string label, IReadOnlyList<HistoryFile> files, DateTimeOffset at)
        => Preview(new HistoryNote(source, label), files, at);

    /// <summary> One compression run: a file per texture it replaced, keyed by the run, named after the first texture's mod. </summary>
    public static HistoryEntry Compression(Guid run, IReadOnlyList<CompressedTexture> written, DateTimeOffset at)
    {
        var entry = Preview(new HistoryNote(HistorySource.Compression, "Compressed textures"),
            written.Select(texture => StoreFile(texture.File, texture.RelativePath, texture.ModDirectory, texture.ModName, texture.ModStableId,
                texture.OriginalSha256, texture.CompressedSha256, texture.Backup)).ToList(), at);
        entry.Record = run.ToString("N");
        return entry;
    }

    /// <summary> One refit group: a file per model, material and texture it changed, keyed by the refit's time. </summary>
    public static HistoryEntry Refit(RefitGroup group, string modDirectory, string modName)
    {
        var entry = Preview(new HistoryNote(HistorySource.Refit, "Refit"),
            group.Files.Select(file => StoreFile(file.File, file.RelativePath, modDirectory, modName, group.ModStableId, file.OriginalSha256, file.NewSha256,
                file.Backup)).ToList(), group.Refit);
        entry.Record = group.Refit.ToString("O");
        return entry;
    }

    /// <summary>
    /// A completed animation save; null for any other state, and for a save that wrote no file. A save of a Save every actor batch joins
    /// its batch's row (<paramref name="existing"/>, or a new one), "Saved N animations" ("Saved 1 animation" for one) with one <see cref="HistoryEntry.Saves"/> per save:
    /// a file written again keeps the first save's before-hash and backup and takes the last save's hash, and a save seen again adds nothing.
    /// Any other save is its own entry, named for what it did.
    /// </summary>
    public static HistoryEntry? Animation(HistoryEntry? existing, AnimationEditJournal journal, string modName, bool instantStartup = false)
        => journal.State == "Completed" ? AnimationOf(existing, journal, modName, instantStartup) : null;

    /// <summary>As <see cref="Animation"/>, whatever the journal's state: the import also lists saves that were undone since.</summary>
    internal static HistoryEntry? AnimationOf(HistoryEntry? existing, AnimationEditJournal journal, string modName, bool instantStartup = false)
        => AnimationSaveOf(journal, modName, instantStartup, DateTimeOffset.UtcNow) is { } save ? AnimationOf(existing, save) : null;

    /// <summary>What an animation save gives the history, read from its journal at <paramref name="at"/>; null for a save that wrote no file.</summary>
    internal static AnimationSave? AnimationSaveOf(AnimationEditJournal journal, string modName, bool instantStartup, DateTimeOffset at)
    {
        // An alias shares another entry's file, and nothing is written for it.
        var files = journal.Files.Where(file => file.AliasOf == null).Select(file => JournalFile(file, modName)).ToList();
        // The library's own file, then its race files: one per race and face folder an All races save wrote lips for.
        if (journal.Library is { File: { } libraryFile } library)
        {
            var name = library.Name.Length > 0 ? library.Name : library.ModDirectory;
            files.Add(JournalFile(libraryFile, name));
            files.AddRange((journal.RaceLibraries ?? []).Select(race => race?.File).OfType<AnimationFileChange>().Select(race => JournalFile(race, name)));
        }
        // Files this save deleted are listed as deleted, so undoing an earlier save that wrote them chains through this one: an earlier
        // save's game prop slot files and the face packs a new one replaced in the Expressions and lip sync group (their backups sit beside
        // the journal, and only the journal's own undo puts them back, so none is named here), and the silent twins the Sounds and effects
        // switch took out (backed up in the store, like the save's own files).
        var listed = files.Select(file => Path.GetFullPath(file.FullPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deletedFiles = journal.DroppedFiles.Concat(journal.DroppedFacePacks).Select(file => file with { Backup = string.Empty }).Concat(journal.DroppedTwins);
        foreach (var dropped in deletedFiles.DistinctBy(file => file.Target, StringComparer.OrdinalIgnoreCase).Where(file => !File.Exists(file.Target)))
            if (JournalFile(dropped with { AfterHash = string.Empty }, modName) is var deleted && listed.Add(Path.GetFullPath(deleted.FullPath)))
                files.Add(deleted);
        return files.Count == 0 ? null : new AnimationSave(journal.Id, journal.Request.Batch, AnimationLabel(journal, instantStartup), files, at);
    }

    /// <summary>As <see cref="Animation"/>, from a save already read from its journal.</summary>
    internal static HistoryEntry AnimationOf(HistoryEntry? existing, AnimationSave save)
    {
        var (files, at) = (save.Files, save.At);
        if (save.Batch is not { } batch)
        {
            var single = Preview(new HistoryNote(HistorySource.Animation, save.Label), files, at);
            single.Record = save.JournalId.ToString("N");
            if (existing is not null)
            {
                single.Id = existing.Id;
                single.At = existing.At;
            }
            return single;
        }
        var row = existing ?? new HistoryEntry { Source = HistorySource.AnimationBatch, Record = batch.ToString("N"), At = at, State = HistoryState.Done };
        var changed = false;
        foreach (var file in files)
        {
            var index = row.Files.FindIndex(listed => string.Equals(listed.FullPath, file.FullPath, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                row.Files.Add(file);
            else if (!string.Equals(row.Files[index].AfterHash, file.AfterHash, StringComparison.OrdinalIgnoreCase))
                row.Files[index] = row.Files[index] with { AfterHash = file.AfterHash };
            else
                continue;
            changed = true;
        }
        if (!changed)
            return row;
        row.Saves.Add(new HistorySave { At = at });
        var first = row.Files[0];
        var more = row.Files.Select(file => file.ModDirectory).Distinct(StringComparer.OrdinalIgnoreCase).Count() - 1;
        row.Label = row.Saves.Count == 1 ? "Saved 1 animation" : $"Saved {row.Saves.Count} animations";
        row.ModDirectory = first.ModDirectory;
        row.ModName = more == 0 ? first.ModName : $"{first.ModName} and {more} more";
        row.LastAt = at;
        return row;
    }

    private static string AnimationLabel(AnimationEditJournal journal, bool instantStartup) =>
        instantStartup ? "Instant startup"
        : journal.Request.Destination == AnimationDestination.Library ? "Face library save"
        : journal.Request.Operation switch
        {
            AnimationOperation.RepairSkeleton => "Repair skeleton",
            AnimationOperation.ExcludeBones => "Exclude bones",
            // Use for's new mod: a library save's expression playing the saved face.
            AnimationOperation.CopyFaces => "Expression mod",
            _ => "Timeline save",
        };

    /// <summary>
    /// A file an animation save wrote. The journal's ModRoot is the mod's own folder: the history's is the folder that holds it, and the
    /// mod's folder name is its directory, so <see cref="HistoryFile.FullPath"/> is the file the save wrote. Its backup is a model backup
    /// store's file, in its target's folder; none for a file the save added.
    /// </summary>
    private static HistoryFile JournalFile(AnimationFileChange file, string modName)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(file.ModRoot));
        return new HistoryFile
        {
            ModDirectory = Path.GetFileName(folder),
            ModName = modName,
            ModRoot = Path.GetDirectoryName(folder) ?? string.Empty,
            RelativePath = file.RelativePath,
            PreviousRelativePath = file.RenamedFromRelativePath,
            GamePath = file.GamePath,
            BeforeHash = file.BeforeHash,
            AfterHash = file.AfterHash,
            BackupTargetId = file.Backup.Length == 0 ? string.Empty : Path.GetFileName(Path.GetDirectoryName(file.Backup)) ?? string.Empty,
            BackupName = file.Backup.Length == 0 ? string.Empty : Path.GetFileName(file.Backup),
        };
    }

    /// <summary>
    /// One Mod Browser operation, keyed by its id. Its mod folder is a full path, whose name stands for the mod's name too (the
    /// operation keeps no other). A moved file is listed where it went, with where it was; a file that didn't exist before or
    /// after has no hash there.
    /// </summary>
    public static HistoryEntry ModBrowser(BackupEntry entry)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.ModFolder));
        var name = Path.GetFileName(folder);
        var at = new DateTimeOffset(DateTime.SpecifyKind(entry.At, DateTimeKind.Utc));
        return new HistoryEntry
        {
            Source = HistorySource.ModBrowser,
            Label = entry.Label,
            ModDirectory = name,
            ModName = name,
            At = at,
            LastAt = at,
            Record = entry.Id.ToString("N"),
            State = HistoryState.Done,
            Files =
            [
                .. entry.Files.Select(file => new HistoryFile
                {
                    ModDirectory = name,
                    ModName = name,
                    ModRoot = Path.GetDirectoryName(folder) ?? string.Empty,
                    RelativePath = file.MovedTo ?? file.RelPath,
                    PreviousRelativePath = file.MovedTo is null ? null : file.RelPath,
                    ModStableId = entry.ModId == Guid.Empty ? null : entry.ModId,
                    BeforeHash = file.ShaBefore ?? string.Empty,
                    AfterHash = file.ShaAfter ?? string.Empty,
                }),
            ],
        };
    }

    /// <summary>
    /// One Sound library save, keyed by its backup operation: "Spell Pack: 2 sounds changed, 1 added, 1 removed", naming only what it did
    /// (a path unmapped from a shared file counts as removed). The sounds it added are counted but not listed: its undo keeps them, and
    /// one edited since would read as changed outside Instant Edit.
    /// </summary>
    public static HistoryEntry SoundLibrary(string modDirectory, string modName, IReadOnlyList<HistoryFile> files, string record, DateTimeOffset at)
    {
        var kinds = files.Select(SoundLibraryUndoer.KindOf).ToList();
        var parts = new List<(int Count, string Done)>
        {
            (kinds.Count(kind => kind == SoundLibraryChange.Overwritten), "changed"),
            (kinds.Count(kind => kind == SoundLibraryChange.Added), "added"),
            (kinds.Count(kind => kind is SoundLibraryChange.Removed or SoundLibraryChange.Unmapped), "removed"),
        };
        var said = parts.Where(part => part.Count > 0)
            .Select((part, i) => i > 0 ? $"{part.Count} {part.Done}" : $"{part.Count} {(part.Count == 1 ? "sound" : "sounds")} {part.Done}");
        return new HistoryEntry
        {
            Source = HistorySource.SoundLibrary,
            Label = $"{modName}: {string.Join(", ", said)}",
            ModDirectory = modDirectory,
            ModName = modName,
            At = at,
            LastAt = at,
            Files = [.. files.Where(file => SoundLibraryUndoer.KindOf(file) != SoundLibraryChange.Added)],
            Record = record,
            State = HistoryState.Done,
        };
    }

    public const string PhysicsLabel = "Saved physics";

    /// <summary>
    /// A physics save into another mod (the mod a loaded file comes from, or a hair's mod), or a re-save into one of the builder's own mods,
    /// keyed by the edit, which its undo takes back.
    /// It lists the new file (no before-hash when the save made it) and, unchanged, each file the options mapped before: a later save that
    /// replaced this one's file shares it, so undoing this one undoes that one first. A re-save (<see cref="PhysicsOwnerEdit.OldHash"/>)
    /// lists its old file, once the save deleted it, with the hash it had and its copy (<see cref="PhysicsOwnerEdit.OldBackup"/>); when
    /// another mapping kept it, unchanged and without the copy, as its undo only maps it again. meta.json isn't listed: Penumbra rewrites it.
    /// <paramref name="modRoot"/> is Penumbra's mod folder; <paramref name="hashOf"/> hashes a file by its full path, "" when it is absent.
    /// </summary>
    public static HistoryEntry Physics(PhysicsOwnerEdit edit, string modRoot, string modName, Func<string, string> hashOf, DateTimeOffset at)
    {
        static string Key(string relative) => relative.Replace('\\', '/').Trim().TrimStart('/');
        var name = modName.Length > 0 ? modName : edit.ModDirectory;
        HistoryFile FileOf(string relative, bool created)
        {
            var file = new HistoryFile
            {
                ModDirectory = edit.ModDirectory, ModName = name, ModRoot = modRoot, RelativePath = relative, GamePath = edit.GamePath,
            };
            var hash = hashOf(file.FullPath);
            return file with { BeforeHash = created ? string.Empty : hash, AfterHash = hash };
        }
        // A re-save's old file the save deleted comes back from its copy; one another mapping kept is only mapped again, so it is listed unchanged.
        HistoryFile OldOf(string relative) => FileOf(relative, false) is var old && edit.OldHash is { } oldHash && old.AfterHash.Length == 0
            ? old with { BeforeHash = oldHash, BackupPath = edit.OldBackup ?? string.Empty }
            : old;
        var added = Key(edit.NewRelative);
        var previous = (edit.Mappings is { } set ? set.Select(mapping => mapping.Old) : [edit.OldRelative]).OfType<string>().Select(Key)
            .Where(old => old.Length > 0 && !string.Equals(old, added, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var entry = Preview(new HistoryNote(HistorySource.Physics, PhysicsLabel), [FileOf(added, edit.CreatedFile), .. previous.Select(OldOf)], at);
        entry.Record = PhysicsRecord(edit);
        return entry;
    }

    /// <summary>A physics save's <see cref="HistoryEntry.Record"/>: its edit as JSON, the same text for the same edit.</summary>
    public static string PhysicsRecord(PhysicsOwnerEdit edit) => JsonSerializer.Serialize(edit);

    /// <summary>The edit a physics row's record holds; null when it can't be read.</summary>
    public static PhysicsOwnerEdit? PhysicsEditOf(HistoryEntry entry)
    {
        try { return JsonSerializer.Deserialize<PhysicsOwnerEdit>(entry.Record); }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException) { return null; }
    }

    /// <summary>
    /// A file of the texture backup store, from its full path: the folder that holds its mod's folder is what is left once the
    /// path inside the mod and the mod's folder are taken off. Its backup is a full path.
    /// </summary>
    private static HistoryFile StoreFile(string file, string relativePath, string modDirectory, string modName, Guid? modStableId, string beforeHash,
        string afterHash, string backup)
    {
        var full = Path.GetFullPath(file);
        var relative = Path.DirectorySeparatorChar + relativePath.Replace('/', Path.DirectorySeparatorChar);
        var modFolder = full.EndsWith(relative, StringComparison.OrdinalIgnoreCase) ? full[..^relative.Length] : Path.GetDirectoryName(full) ?? string.Empty;
        var name = modName.Length > 0 ? modName : modDirectory;
        return new HistoryFile
        {
            ModDirectory = modDirectory,
            ModName = name,
            ModRoot = Path.GetDirectoryName(modFolder) ?? string.Empty,
            RelativePath = relativePath,
            ModStableId = modStableId,
            BeforeHash = beforeHash,
            AfterHash = afterHash,
            BackupPath = backup,
        };
    }

    /// <summary>
    /// A texture session's save, added to its one row (<paramref name="existing"/>, or a new row for null). The row's file keeps the first
    /// save's before-hash and backup and takes the last save's hash. <paramref name="backupOf"/> turns a backup's path into its target and name.
    /// </summary>
    public static HistoryEntry TextureSave(HistoryEntry? existing, TextureEditSession s, TextureCommit commit, string beforeHash, bool replaced,
        DateTimeOffset at, Func<string, (string TargetId, string Name)> backupOf)
    {
        var backup = backupOf(commit.Backup);
        var entry = existing ?? Texture(HistorySource.TextureSession, "Texture edit", s.Id.ToString("N"), s,
            SessionFile(s, s.RelativePath, s.GamePath, beforeHash, commit.Hash, backup), at);
        entry.Files[0] = entry.Files[0] with { AfterHash = commit.Hash };
        entry.Saves.Add(new HistorySave
        {
            At = at, BeforeHash = beforeHash, AfterHash = commit.Hash, BackupTargetId = backup.TargetId, BackupName = backup.Name, Replaced = replaced,
        });
        entry.LastAt = at;
        return entry;
    }

    /// <summary>The material a texture save pointed at the session's new copy; null for a save that made no copy.</summary>
    public static HistoryEntry? TextureCopy(TextureEditSession s, TextureCommit commit, DateTimeOffset at, Func<string, (string TargetId, string Name)> backupOf)
        => commit.CopyBackup.Length == 0
            ? null
            : Texture(HistorySource.TextureCopy, "Texture copy", s.Id.ToString("N"), s,
                SessionFile(s, commit.CopyMaterialRelativePath, "", commit.CopyBeforeHash, commit.CopyAfterHash, backupOf(commit.CopyBackup)), at);

    /// <summary>One overwrite of a variant's own file, keyed by the session and the variant's name.</summary>
    public static HistoryEntry TextureVariantSave(TextureEditSession s, TextureVariantCommit commit, string variantName, string beforeHash, DateTimeOffset at,
        Func<string, (string TargetId, string Name)> backupOf)
        => Texture(HistorySource.TextureVariant, "Texture variant", $"{s.Id:N}/{variantName}", s,
            SessionFile(s, commit.RelativePath, s.GamePath, beforeHash, commit.Hash, backupOf(commit.Backup)), at);

    private static HistoryEntry Texture(HistorySource source, string label, string record, TextureEditSession s, HistoryFile file, DateTimeOffset at) => new()
    {
        Source = source,
        Label = label,
        ModDirectory = s.ModDirectory,
        ModName = s.ModDirectory,
        At = at,
        LastAt = at,
        Files = [file],
        Record = record,
        State = HistoryState.Done,
    };

    /// <summary>A file in the session's mod; the session's ModRoot is the mod's own folder.</summary>
    private static HistoryFile SessionFile(TextureEditSession s, string relativePath, string gamePath, string beforeHash, string afterHash,
        (string TargetId, string Name) backup) => new()
    {
        ModDirectory = s.ModDirectory,
        ModName = s.ModDirectory,
        ModRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(s.ModRoot)) ?? string.Empty,
        RelativePath = relativePath,
        GamePath = gamePath,
        BeforeHash = beforeHash,
        AfterHash = afterHash,
        BackupTargetId = backup.TargetId,
        BackupName = backup.Name,
    };
}
