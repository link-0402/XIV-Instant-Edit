using System.Collections.Immutable;

namespace InstantEdit.Services.Animations.Timeline;

internal enum SoundLibraryWriteKind { Overwrite, Add, Remove, Unmap }

/// <summary>
/// One file a Sound library save writes: its new bytes (none for a removal), and the hash the library's file had when the window read
/// it (empty for a new sound). <see cref="SoundLibraryWriteKind.Unmap"/> takes out only the path's mapping, for a file other paths share.
/// </summary>
internal sealed record SoundLibraryWrite(SoundLibraryWriteKind Kind, string GamePath, string RelativePath, byte[]? Bytes, string BeforeHash);

/// <summary>
/// What a save writes, the lines its question lists ("thunder_set: changed"; none when it only adds sounds), and why it can't be saved
/// (none when it can).
/// </summary>
internal sealed record SoundLibraryPlan(ImmutableArray<SoundLibraryWrite> Writes, ImmutableArray<string> Question, ImmutableArray<string> Refusals);

/// <summary>Turns the Sound library window's pending changes into the files a save writes. Dalamud-free.</summary>
internal static class SoundLibraryPlanner
{
    /// <summary>The question asked before a save writes over or removes a library's own files, above its <see cref="SoundLibraryPlan.Question"/> lines.</summary>
    public static string Asks(string library) => $"These files are in {library}, so other animations may play them too.";

    /// <summary>
    /// Each edited file with its edited sounds applied one after another in sound order (a result equal to the file writes nothing),
    /// each removal, and each new sound with its edits. <paramref name="readFile"/> reads a library file by its full path; a file whose
    /// bytes changed since the window read it is refused. Reads files: off the framework thread.
    /// </summary>
    public static SoundLibraryPlan Build(SoundLibraryEdits edits, Func<string, byte[]> readFile)
    {
        var contents = edits.Contents;
        if (contents.Problem is { } problem)
            return new SoundLibraryPlan([], [], [problem]);
        var library = contents.Name;
        var writes = ImmutableArray.CreateBuilder<SoundLibraryWrite>();
        var question = ImmutableArray.CreateBuilder<string>();
        var refusals = ImmutableArray.CreateBuilder<string>();
        string Options(string file) => $"{file} is inside {library}'s options, so it can't be changed here.";

        foreach (var file in contents.Files)
        {
            var name = Path.GetFileNameWithoutExtension(file.GamePath);
            if (edits.Removed.Contains(file.GamePath))
            {
                if (file.Block == SoundLibraryBlock.InOptions)
                {
                    refusals.Add(Options(name));
                    continue;
                }
                writes.Add(new SoundLibraryWrite(file.Block == SoundLibraryBlock.Shared ? SoundLibraryWriteKind.Unmap : SoundLibraryWriteKind.Remove,
                    file.GamePath, file.RelativePath, null, file.Hash));
                question.Add($"{name}: removed");
                continue;
            }
            var sounds = Sounds(edits, file.GamePath);
            if (sounds.Count == 0)
                continue;
            if (file.Block != SoundLibraryBlock.None)
            {
                refusals.Add(file.Block == SoundLibraryBlock.InOptions ? Options(name) : $"{name} is shared with other paths in {library}, so it can't be changed here.");
                continue;
            }
            byte[] original;
            try { original = readFile(file.FullPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { original = []; }
            if (!string.Equals(AnimationPap.Hash(original), file.Hash, StringComparison.OrdinalIgnoreCase))
            {
                refusals.Add($"{name} changed in {library}. Revert to reload it.");
                continue;
            }
            if (Applied(original, sounds, edits.Imports, name, refusals) is { } bytes && !bytes.AsSpan().SequenceEqual(original))
            {
                writes.Add(new SoundLibraryWrite(SoundLibraryWriteKind.Overwrite, file.GamePath, file.RelativePath, bytes, file.Hash));
                question.Add($"{name}: changed");
            }
        }

        // A shared file every path of which is removed in this save goes with the last of them.
        foreach (var unmaps in Enumerable.Range(0, writes.Count).Where(index => writes[index].Kind == SoundLibraryWriteKind.Unmap)
                     .GroupBy(index => Relative(writes[index].RelativePath), StringComparer.OrdinalIgnoreCase))
        {
            var users = contents.Files.First(file => string.Equals(file.GamePath, writes[unmaps.First()].GamePath, StringComparison.OrdinalIgnoreCase)).Users;
            if (unmaps.Count() == users)
                writes[unmaps.Last()] = writes[unmaps.Last()] with { Kind = SoundLibraryWriteKind.Remove };
        }

        foreach (var added in edits.Added)
        {
            if (added.Error is not null)
                continue;
            var name = Path.GetFileNameWithoutExtension(added.GamePath);
            if (added.Bytes is null)
            {
                refusals.Add($"Wait for {name} to finish converting.");
                continue;
            }
            if (Applied(added.Bytes, Sounds(edits, added.GamePath), edits.Imports, name, refusals) is { } bytes)
                writes.Add(new SoundLibraryWrite(SoundLibraryWriteKind.Add, added.GamePath, added.GamePath.Replace('/', '\\'), bytes, string.Empty));
        }
        return new SoundLibraryPlan(writes.ToImmutable(), question.ToImmutable(), refusals.ToImmutable());
    }

    /// <summary>A mod-relative file as meta.json's paths compare it, for a comparer that ignores case.</summary>
    private static string Relative(string relativePath) => relativePath.Replace('\\', '/').Trim().TrimStart('/');

    /// <summary>The edits of the file at <paramref name="gamePath"/>, in sound order.</summary>
    private static List<KeyValuePair<TimelineSoundKey, TimelineSoundEdit>> Sounds(SoundLibraryEdits edits, string gamePath) =>
        [.. edits.Edits.Where(pair => string.Equals(pair.Key.Path, gamePath, StringComparison.OrdinalIgnoreCase)).OrderBy(pair => pair.Key.Sound)];

    /// <summary><paramref name="bytes"/> with each edit written in; null, with the refusal added, when one can't be.</summary>
    private static byte[]? Applied(byte[] bytes, IReadOnlyList<KeyValuePair<TimelineSoundKey, TimelineSoundEdit>> sounds, IReadOnlyDictionary<string, byte[]> imports,
        string name, ICollection<string> refusals)
    {
        try
        {
            foreach (var (key, edit) in sounds)
                bytes = TimelineSoundEdits.Apply(bytes, key.Sound, edit, path => imports.GetValueOrDefault(path)).Bytes;
            return bytes;
        }
        catch (InvalidDataException e)
        {
            refusals.Add($"{name} can't be saved. {e.Message}");
            return null;
        }
    }
}
