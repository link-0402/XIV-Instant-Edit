using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Studio.Services.Project;

/// <summary>Where a file of the user's own goes: over the mod's file at <see cref="RelPath"/>, or into a new file there (<see cref="Adds"/>).</summary>
internal sealed record ReplaceTarget(string RelPath, bool Adds);

/// <summary>
/// A file copied into the mod: written over the mod's file, or added and still to be pointed at.
/// <see cref="Unique"/>: a copy of one of the mod's own files for one option (Make unique), not a file of the user's.
/// <see cref="Options"/>: every option the file is for, where one node of a group's view stood for it in several.
/// </summary>
internal sealed record ReplaceDone(string GamePath, OptionRef Option, string Source, ReplaceTarget Target, string FullPath, BackupOperation? Backup,
    bool Unique = false, IReadOnlyList<OptionRef>? Options = null)
{
    /// <summary>The options whose entry the file is for.</summary>
    public IReadOnlyList<OptionRef> Entries => Options ?? [Option];
}

/// <summary>
/// Replacing one of the mod's files with a local file, once: the file is converted (an image) or
/// copied as it is into the mod folder, over the mod's own file, and nothing keeps pointing at the
/// local file afterwards. A game path the option has no file for gets a new file and an entry.
/// Dalamud-free.
/// </summary>
internal static class ModFileReplace
{
    /// <summary>
    /// Why a local file can't go in at <paramref name="gamePath"/>, or empty: a texture many materials
    /// share (see <see cref="InstantEdit.Services.SharedTextures.EditBlock"/>), when the game's own file
    /// shows there (<paramref name="vanilla"/>) or it is a blank one.
    /// </summary>
    public static string Block(string gamePath, bool vanilla)
        => ResourceKinds.IsTexturePath(gamePath) ? InstantEdit.Services.SharedTextures.EditBlock(gamePath, vanilla) : string.Empty;

    /// <summary>
    /// Whether Penumbra reads the mod again once a copy is done: it was finished here
    /// (<paramref name="applied"/>), or it was written in place after the window closed. A file
    /// added after the window closed is deleted again, so nothing changed.
    /// </summary>
    public static bool ReloadsMod(bool applied, bool open, bool adds) => applied || !open && !adds;

    /// <summary>
    /// Where <paramref name="gamePath"/> in <paramref name="option"/> takes a file: the mod's own file
    /// there (the one before this plugin pointed the entry elsewhere), or a free name at its natural
    /// place when the option has none or shares its file with other entries. Null when the file there is one this plugin made or added,
    /// or stands in for one other entries share: that one stays a set-up.
    /// </summary>
    public static ReplaceTarget? Target(PenumbraModMeta meta, WriteLedger ledger, ResourceReplacement? record, OptionRef option, string gamePath,
        Func<string, bool> taken)
    {
        if (record is { Authored: not null } or { Generated: not null } or { Removes: true } or { IsNew: true })
            return null;

        var key = WriteConflict.KeyFor(option, gamePath);
        if (ledger.Files.FirstOrDefault(f => WriteConflict.KeyFor(OptionRef.Parse(f.Option), f.GamePath) == key) is { } written)
            return string.IsNullOrEmpty(written.OriginalRelPath) || !PathNormalizer.IsSafeRel(written.OriginalRelPath) || OthersUse(written.OriginalRelPath)
                ? null
                : new ReplaceTarget(written.OriginalRelPath, Adds: false);

        if (meta.TryGetFile(option, gamePath, out var rel))
        {
            if (!PathNormalizer.IsSafeRel(rel))
                return null;
            // A file other entries point at too (a white mask and index sharing one) gets a new file for this entry, so theirs stay.
            if (!OthersUse(rel))
                return new ReplaceTarget(rel, Adds: false);
        }

        if (!PathNormalizer.IsSafeRel(PathNormalizer.GamePath(gamePath)))
            return null;
        return new ReplaceTarget(ModPaste.Free(ModWriter.ReplacementRel(meta, gamePath, option), taken), Adds: true);

        // Another entry points at the file, or goes back to it once its set-up here goes.
        bool OthersUse(string file)
            => meta.AllFiles().Any(f => !f.IsAbsolute && PathNormalizer.SameRel(f.RelPath, file) && WriteConflict.KeyFor(f.Option, f.GamePath) != key)
               || ledger.Files.Any(f => !string.IsNullOrEmpty(f.OriginalRelPath) && PathNormalizer.SameRel(f.OriginalRelPath, file)
                                        && WriteConflict.KeyFor(OptionRef.Parse(f.Option), f.GamePath) != key);
    }

    /// <summary>
    /// Where one file goes for the entries several options have at <paramref name="gamePath"/> (one node of a
    /// group's view standing for the file in each): over the file they share when no other entry points at it,
    /// else into a new file at the game path's own place, which they all get, so the other entries keep theirs.
    /// Null, with <paramref name="odd"/> naming the option to open instead, when one of them has a set-up there,
    /// an entry a save here wrote, or a file of its own.
    /// </summary>
    public static ReplaceTarget? SharedTarget(PenumbraModMeta meta, WriteLedger ledger, Func<OptionRef, ResourceReplacement?> record,
        IReadOnlyList<OptionRef> options, string gamePath, Func<string, bool> taken, out OptionRef? odd)
    {
        odd = null;
        var keys = options.Select(option => WriteConflict.KeyFor(option, gamePath)).ToHashSet();
        string? shared = null;
        foreach (var option in options)
        {
            var key = WriteConflict.KeyFor(option, gamePath);
            if (record(option) != null || ledger.Files.Any(f => WriteConflict.KeyFor(OptionRef.Parse(f.Option), f.GamePath) == key)
                || !meta.TryGetFile(option, gamePath, out var rel) || !PathNormalizer.IsSafeRel(rel)
                || shared != null && !PathNormalizer.SameRel(shared, rel))
            {
                odd = option;
                return null;
            }
            shared = rel;
        }
        if (shared == null)
            return null;
        if (!meta.AllFiles().Any(f => !f.IsAbsolute && PathNormalizer.SameRel(f.RelPath, shared) && !keys.Contains(WriteConflict.KeyFor(f.Option, f.GamePath))))
            return new ReplaceTarget(shared, Adds: false);

        if (!PathNormalizer.IsSafeRel(PathNormalizer.GamePath(gamePath)))
        {
            odd = options[0];
            return null;
        }
        // A file several options share belongs to none of them: it goes where the default files' would.
        return new ReplaceTarget(ModPaste.Free(ModWriter.ReplacementRel(meta, gamePath, OptionRef.Default), taken), Adds: true);
    }

    /// <summary>
    /// The mod's file <paramref name="relPath"/> itself, for every entry that uses it (<paramref name="entries"/>, a node of the
    /// Files view): written over where it is. Null, with <paramref name="odd"/> naming the option to open instead, when an entry has
    /// a set-up there or goes back to the file once its set-up goes; null without one when no entry uses the file.
    /// </summary>
    public static ReplaceTarget? FileTarget(PenumbraModMeta meta, WriteLedger ledger, Func<string, OptionRef, ResourceReplacement?> record,
        string relPath, out IReadOnlyList<(OptionRef Option, string GamePath)> entries, out OptionRef? odd)
    {
        odd = null;
        entries = meta.AllFiles().Where(f => !f.IsAbsolute && PathNormalizer.SameRel(f.RelPath, relPath)).Select(f => (f.Option, f.GamePath)).ToList();
        if (entries.Count == 0 || !PathNormalizer.IsSafeRel(relPath))
            return null;

        foreach (var (option, gamePath) in entries)
        {
            var key = WriteConflict.KeyFor(option, gamePath);
            if (record(gamePath, option) != null || ledger.Files.Any(f => WriteConflict.KeyFor(OptionRef.Parse(f.Option), f.GamePath) == key))
            {
                odd = option;
                return null;
            }
        }
        if (ledger.Files.FirstOrDefault(f => !string.IsNullOrEmpty(f.OriginalRelPath) && PathNormalizer.SameRel(f.OriginalRelPath, relPath)) is { } backTo)
        {
            odd = OptionRef.Parse(backTo.Option);
            return null;
        }
        return new ReplaceTarget(relPath, Adds: false);
    }

    /// <summary>What the save history calls a file copied into the mod.</summary>
    public static string BackupLabel(string gamePath) => $"Replaced {Path.GetFileName(gamePath)}";

    /// <summary>
    /// Where <paramref name="option"/> takes a copy of its own of a file of the mod at <paramref name="gamePath"/>
    /// (Make unique): always a new file with an entry of its own, so the file it only uses, or shares with
    /// other entries, stays as it is. Null, with <paramref name="block"/> saying why, when the option has
    /// its own file there already, a set-up here makes it, or the file to copy is gone.
    /// </summary>
    public static ReplaceTarget? UniqueTarget(PenumbraModMeta meta, WriteLedger ledger, ResourceReplacement? record, OptionRef option, string gamePath,
        bool sourceExists, Func<string, bool> taken, out string block)
    {
        const string setUp = "A set-up here already replaces this file.";
        block = string.Empty;
        if (!sourceExists)
            block = $"{Path.GetFileName(gamePath)} is missing from the mod folder.";
        else if (Block(gamePath, vanilla: false) is { Length: > 0 } blocked)
            block = blocked;
        else if (record != null)
            block = setUp;
        if (block.Length > 0)
            return null;

        // An entry this plugin wrote is a set-up's file, whether or not its record is still here.
        var key = WriteConflict.KeyFor(option, gamePath);
        bool written = ledger.Files.Any(f => WriteConflict.KeyFor(OptionRef.Parse(f.Option), f.GamePath) == key);
        var target = written ? null : Target(meta, ledger, null, option, gamePath, taken);
        if (target is { Adds: true })
            return target;
        block = written ? setUp
              : target == null ? "This file can't be copied here."
              : "This option already has its own copy.";
        return null;
    }

    /// <summary>
    /// What the worker does for Make unique: the mod's own file <paramref name="source"/> goes, byte for
    /// byte, into the new file <paramref name="target"/> names, with meta.json kept in the backup
    /// <paramref name="begin"/> opens.
    /// </summary>
    public static ReplaceDone CopyUnique(string modFolder, string gamePath, OptionRef option, string source, ReplaceTarget target,
        Func<BackupOperation?> begin, CancellationToken token = default)
    {
        var content = File.ReadAllBytes(source);
        token.ThrowIfCancellationRequested();
        var backup = begin();
        ReplaceDone Copy() => new(gamePath, option, source, target, Write(modFolder, target, content, backup, token), backup, Unique: true);
        return backup is null ? Copy() : backup.OrEnd(Copy);
    }

    /// <summary>
    /// The bytes <paramref name="source"/> goes into the mod as: an image converted to a texture
    /// (Auto, checked through <paramref name="check"/> when Penumbra is there, else uncompressed),
    /// anything else as it is. Throws with the reason when it can't be made.
    /// </summary>
    public static byte[] Make(string source, string gamePath, TexConvert? check, CancellationToken token)
    {
        if (!ResourceKinds.IsTexturePath(gamePath))
            return File.ReadAllBytes(source);
        if (TextureSources.IsTex(source))
            return TexHeader.TryRead(source, out _) ? File.ReadAllBytes(source) : throw new InvalidDataException("not a valid .tex file");
        if (TextureSources.SizeProblem(ImageFileCache.ReadHeader(source)) is { Length: > 0 } size)
            throw new InvalidDataException(size);

        string? decoded = null;
        try
        {
            var input = source;
            if (TextureSources.NeedsDecoding(source))
                input = decoded = TextureSources.DecodeToPng(source, out var error) ?? throw new InvalidDataException(error);

            if (check != null)
            {
                try
                {
                    return AutoCompression.Encode(input, AutoCompression.UsesFor(gamePath, source), check, token).Tex;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Penumbra couldn't encode it: written uncompressed below, which loses nothing.
                }
            }
            return TextureConverter.Convert(input, TextureCompression.None, out var data, out var failure) ? data : throw new InvalidDataException(failure);
        }
        finally
        {
            if (decoded != null)
            {
                try { File.Delete(decoded); } catch (Exception) { /* harmless */ }
            }
        }
    }

    /// <summary>
    /// Writes <paramref name="content"/> to <paramref name="relPath"/> in the mod folder through a
    /// temporary file, after keeping what is there in <paramref name="backup"/> (and meta.json, for a
    /// file that is added). A file written in place has its backup recorded at once, so the undo stays
    /// when the plugin unloads before the copy is finished; an added one's waits for its entry in
    /// meta.json. Returns the file's full path. Once <paramref name="token"/> is cancelled (the mod
    /// window let go of the mod, as when the plugin unloads) nothing more goes into the mod.
    /// </summary>
    public static string Write(string modFolder, ReplaceTarget target, byte[] content, BackupOperation? backup, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var full = PathNormalizer.ToDiskPath(modFolder, target.RelPath);
        if (target.Adds && File.Exists(full))
            throw new IOException($"a file appeared at {target.RelPath} in the meantime");
        backup?.Keep(target.RelPath);
        if (target.Adds)
            backup?.KeepMeta();

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + PenumbraModMeta.TempSuffix;
        try
        {
            File.WriteAllBytes(temp, content);
            token.ThrowIfCancellationRequested();
            File.Move(temp, full, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (Exception) { /* harmless */ }
            throw;
        }
        if (target.Adds && token.IsCancellationRequested)
        {
            // Let go of while it was moved in: nothing will point at an added file, so it goes again.
            try { File.Delete(full); } catch (Exception) { /* left unreferenced */ }
            token.ThrowIfCancellationRequested();
        }
        if (!target.Adds)
        {
            try
            {
                backup?.Commit();
            }
            catch (Exception)
            {
                // Recorded again when the copy is finished (ModSession.ApplyReplace); the file is in place.
            }
        }
        return full;
    }
}
