using System;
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

/// <summary>A file of the user's own copied into the mod: written over the mod's file, or added and still to be pointed at.</summary>
internal sealed record ReplaceDone(string GamePath, OptionRef Option, string Source, ReplaceTarget Target, string FullPath, BackupOperation? Backup);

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
    /// place when the option has none or shares its file with other entries. Null when the file there is one this plugin made or added:
    /// that one stays a set-up.
    /// </summary>
    public static ReplaceTarget? Target(PenumbraModMeta meta, WriteLedger ledger, ResourceReplacement? record, OptionRef option, string gamePath,
        Func<string, bool> taken)
    {
        if (record is { Authored: not null } or { Generated: not null } or { Removes: true } or { IsNew: true })
            return null;

        var key = WriteConflict.KeyFor(option, gamePath);
        if (ledger.Files.FirstOrDefault(f => WriteConflict.KeyFor(OptionRef.Parse(f.Option), f.GamePath) == key) is { } written)
            return string.IsNullOrEmpty(written.OriginalRelPath) || !PathNormalizer.IsSafeRel(written.OriginalRelPath)
                ? null
                : new ReplaceTarget(written.OriginalRelPath, Adds: false);

        if (meta.TryGetFile(option, gamePath, out var rel))
        {
            if (!PathNormalizer.IsSafeRel(rel))
                return null;
            // A file other entries point at too (a white mask and index sharing one) gets a new file for this entry, so theirs stay.
            if (!meta.AllFiles().Any(f => !f.IsAbsolute && PathNormalizer.SameRel(f.RelPath, rel) && WriteConflict.KeyFor(f.Option, f.GamePath) != key))
                return new ReplaceTarget(rel, Adds: false);
        }

        if (!PathNormalizer.IsSafeRel(PathNormalizer.GamePath(gamePath)))
            return null;
        return new ReplaceTarget(ModPaste.Free(ModWriter.ReplacementRel(meta, gamePath, option), taken), Adds: true);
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
