using InstantEdit.Services.History;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.PreviewMods;

/// <summary> What applying a preview wrote, with follow-up warnings. </summary>
internal sealed record PreviewApplyResult(IReadOnlyList<string> WrittenMods, int ModFiles, string? FixMod, int GameFiles, IReadOnlyList<string> Warnings,
    int NewFiles = 0, int BackupDays = 7)
{
    /// <summary>
    /// Whether the preview's mod is gone. When it isn't, the caller keeps the preview without its files, which are written now: applying or
    /// discarding it again then only deletes the mod.
    /// </summary>
    public bool PreviewRemoved { get; init; } = true;

    /// <summary> "&lt;applied&gt;: wrote 2 files into A, B (backups kept for 7 days); put 1 game file in the mod X." </summary>
    public string Describe(string applied)
    {
        var parts = new List<string>();
        if (ModFiles > 0 && NewFiles > 0)
            parts.Add($"wrote {ModFiles} file{(ModFiles == 1 ? "" : "s")} and added {NewFiles} new file{(NewFiles == 1 ? "" : "s")} in " +
                      $"{string.Join(", ", WrittenMods)} (backups kept for {BackupDays} days)");
        else if (NewFiles > 0)
            parts.Add($"added {NewFiles} new file{(NewFiles == 1 ? "" : "s")} to {string.Join(", ", WrittenMods)}");
        else if (ModFiles > 0)
            parts.Add($"wrote {ModFiles} file{(ModFiles == 1 ? "" : "s")} into {string.Join(", ", WrittenMods)} (backups kept for {BackupDays} days)");
        if (FixMod is not null)
            parts.Add($"put {GameFiles} game file{(GameFiles == 1 ? "" : "s")} in the mod {FixMod}");
        return parts.Count == 0 ? PreviewRemoved ? "Nothing needed writing; the preview was removed." : "The preview mod could not be deleted." : applied + ": " + string.Join("; ", parts) + ".";
    }
}

/// <summary> What discarding a preview did. The preview is gone unless <see cref="Removed"/> is false. </summary>
internal sealed record PreviewDiscardResult(bool Removed, string Message, IReadOnlyList<string> Warnings);

/// <summary>
/// The preview-mod workflow the Quick Actions share: changed files go into a new mod enabled for the
/// character above its other mods. Applying writes them over their files in the source mods (with
/// managed backups, after checking each source still hashes as it did) and puts changed game files
/// in a new mod; discarding deletes the preview mod.
/// </summary>
internal sealed class PreviewModService(PreviewModWriter writer)
{
    public Task<PreviewModResult> CreateAsync(string name, string description, IReadOnlyList<PreviewModEntry> files, int objectIndex,
        string fallbackName, CancellationToken token)
        => writer.CreatePreviewModAsync(name, description, files, objectIndex, fallbackName, token);

    /// <summary>
    /// Writes the preview's files over their sources: mod files in place (backed up first), game data
    /// into a new mod named <paramref name="fixModName"/>. Materials get their original texture paths
    /// back first. New files join the mod of the file they are added beside (a material, or for a face
    /// the model or material), or the new mod when that file is game data. Then the preview mod is deleted; forgetting the preview is up to the caller.
    /// </summary>
    /// <param name="recheck">What to do after a source changed, such as "Measure the seam again".</param>
    /// <param name="note">What the save history calls the write; without it, the write adds no entry.</param>
    public async Task<PreviewApplyResult> ApplyAsync(PreviewMod preview, string fixModName, string fixModDescription, string fallbackName,
        string recheck, HistoryNote? note = null)
    {
        var folder = await PreviewFolderAsync(preview).ConfigureAwait(false);
        var files = new List<(PreviewModFile File, byte[] Bytes)>();
        foreach (var file in preview.Files)
        {
            var path = Path.GetFullPath(Path.Combine(folder, file.PreviewRelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!PathRules.IsPathWithin(path, folder) || !File.Exists(path))
                throw new IOException($"The preview mod is missing its {file.Kind}. Discard the preview and make a new one.");
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            if (!string.Equals(PreviewSource.Hash(bytes), file.PreviewSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"The preview mod's {file.Kind} was edited. Discard the preview and make a new one.");
            files.Add((file, bytes));
        }

        var result = await WriteAsync(Writes(files), preview.ObjectIndex, fixModName, fixModDescription, fallbackName, recheck, note)
            .ConfigureAwait(false);
        var (removed, delete) = await writer.DeletePreviewModAsync(preview.ModDirectory, preview.ModIdentifier, preview.ObjectIndex).ConfigureAwait(false);
        return result with { PreviewRemoved = removed, Warnings = delete is null ? result.Warnings : [.. result.Warnings, delete] };
    }

    /// <summary>
    /// Where each preview file goes when written: materials get their original texture paths back first; a new
    /// file beside a mod file joins that file's mod; a mod file is written over its source unless its bytes are
    /// the source's; a game-data file goes into the new mod at Files/&lt;game path&gt;. Dalamud-free.
    /// </summary>
    public static PreviewWrites Writes(IEnumerable<(PreviewModFile File, byte[] Bytes)> files)
    {
        var modWrites = new List<(PreviewSource Source, byte[] Bytes)>();
        var additions = new List<(PreviewSource Material, string GamePath, byte[] Bytes)>();
        var gameFiles = new List<PreviewModEntry>();
        foreach (var (file, written) in files)
        {
            var bytes = file.TextureRewrites.Count > 0 ? MashupPlanning.RewriteMaterialTexturePaths(written, file.TextureRewrites) : written;
            if (file.NewFile && file.Source.IsModFile)
                additions.Add((file.Source, PathRules.NormalizeGamePath(file.GamePath), bytes));
            else if (file.Source.IsModFile)
            {
                if (!string.Equals(PreviewSource.Hash(bytes), file.Source.Sha256, StringComparison.OrdinalIgnoreCase))
                    modWrites.Add((file.Source, bytes));
            }
            else
                gameFiles.Add(new PreviewModEntry("Files/" + PathRules.NormalizeGamePath(file.GamePath), bytes, file.FixGamePaths));
        }
        return new PreviewWrites(modWrites, additions, gameFiles);
    }

    /// <summary>
    /// Writes mod files over their sources (backed up, after checking each source still hashes as it
    /// did) and game files into a new mod named <paramref name="fixModName"/>, with no preview mod. With <paramref name="note"/>, a write
    /// that replaced or added mod files adds one history entry once its fix mod is made.
    /// </summary>
    public async Task<PreviewApplyResult> WriteAsync(PreviewWrites writes, int objectIndex, string fixModName, string fixModDescription, string fallbackName,
        string recheck, HistoryNote? note = null)
    {
        var warnings = new List<string>();
        var undo = new PreviewWriteUndo();
        // Putting the write back (its fix mod failed) takes its files off again.
        var changed = note is null ? null : new List<HistoryFile>();
        if (writes.ModWrites.Count > 0 || writes.Additions.Count > 0)
            warnings.AddRange(await writer.WritePreviewSourcesAsync(writes.ModWrites, objectIndex, recheck, writes.Additions, undo, changed).ConfigureAwait(false));
        string? fixMod = null;
        if (writes.GameFiles.Count > 0)
        {
            PreviewModResult created;
            try
            {
                // A fix mod Penumbra won't add or enable is removed again and fails here.
                created = await writer.CreatePreviewModAsync(fixModName, fixModDescription, writes.GameFiles, objectIndex, fallbackName,
                    CancellationToken.None, removeIfInactive: true).ConfigureAwait(false);
            }
            catch (Exception error) when (!undo.IsEmpty)
            {
                // The mod files only make sense with the fix mod: put them back too.
                var left = await writer.UndoAsync(undo, objectIndex).ConfigureAwait(false);
                if (left.Count > 0)
                    throw new IOException($"{error.Message} {string.Join(", ", left)} couldn't be restored. Restore them from backups.", error);
                throw;
            }
            fixMod = created.ModDirectory;
            warnings.AddRange(created.Warnings);
        }
        if (note is not null && changed is { Count: > 0 })
            writer.History?.Add(HistoryEntries.Preview(note, changed, DateTimeOffset.UtcNow));
        return new PreviewApplyResult(writes.ModWrites.Select(w => w.Source.ModName).Concat(writes.Additions.Select(a => a.Material.ModName)).Distinct().ToList(),
            writes.ModWrites.Count, fixMod, writes.GameFiles.Count, warnings, writes.Additions.Count, writer.BackupDays);
    }

    /// <summary> Backups of the mod files among <paramref name="sources"/>, grouped by when they were made (one group per apply), newest first. </summary>
    public IReadOnlyList<PreviewBackupGroup> Backups(IEnumerable<PreviewSource> sources)
        => PreviewBackups.Group(sources.Where(s => s.IsModFile)
            .DistinctBy(s => (s.ModDirectory.ToLowerInvariant(), s.RelativePath.Replace('\\', '/').ToLowerInvariant()))
            .SelectMany(s => writer.ManagedBackupsFor(s).Select(b => new PreviewBackupFile(s, b, writer.RestoredFrom(b)))));

    /// <summary> Puts a group's backups back over their files (backing up the current files first), then reloads the mods and redraws the character. </summary>
    public Task<IReadOnlyList<string>> RestoreAsync(PreviewBackupGroup group, int objectIndex, string recheck)
        => writer.RestorePreviewSourcesAsync(group.Files.Select(f => (f.Source, f.Backup)).ToList(), objectIndex, recheck);

    /// <summary> Penumbra's mod folder, or null while Penumbra is unavailable. </summary>
    public Task<string?> ModRootAsync() => writer.PreviewModRootAsync();

    public async Task<PreviewDiscardResult> DiscardAsync(PreviewMod preview)
    {
        var (removed, warning) = await writer.DeletePreviewModAsync(preview.ModDirectory, preview.ModIdentifier, preview.ObjectIndex).ConfigureAwait(false);
        return new PreviewDiscardResult(removed, removed ? $"Discarded the preview mod {preview.ModDirectory}." : "The preview mod could not be deleted.",
            warning is null ? [] : [warning]);
    }

    private async Task<string> PreviewFolderAsync(PreviewMod preview)
    {
        var root = await writer.PreviewModRootAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(root) || !ModPaths.IsSafeModName(preview.ModDirectory))
            throw new IOException("Penumbra's mod folder is unavailable.");
        var folder = Path.GetFullPath(Path.Combine(root, preview.ModDirectory));
        if (!Directory.Exists(folder) || ModMetadata.ReadModStableIdentifier(folder) != preview.ModIdentifier)
            throw new IOException($"The preview mod {preview.ModDirectory} is missing or was replaced. Discard it and make a new preview.");
        return folder;
    }
}
