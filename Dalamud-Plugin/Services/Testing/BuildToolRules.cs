using System.Globalization;
using System.IO.Compression;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;

namespace InstantEdit.Services.Testing;

/// <summary>A material's answer the build tool's caller gave: the material by name or by its index in the fit.</summary>
internal sealed record DyeableAnswer(string Material, bool Dyeable, bool Normal);

/// <summary>
/// The checks of XIV Bridge's build tool that need no game: race codes, the build's confirmation, the caller's dyeable
/// answers, name lookups and the .pmp it writes. Dalamud-free.
/// </summary>
internal static class BuildToolRules
{
    /// <summary>A playable race from "0201", "c0201" or "201"; null for anything else.</summary>
    public static RaceGender? ParseRace(string? text)
    {
        var code = text?.Trim().TrimStart('c', 'C');
        return ushort.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? RaceInfo.FromCode(number) : null;
    }

    /// <summary>Why a build may not start with <paramref name="confirm"/>, or null when it names the folder the build writes.</summary>
    public static string? ConfirmProblem(string? confirm, string folderName)
        => string.Equals(confirm, folderName, StringComparison.Ordinal)
            ? null
            : $"Pass confirm = \"{folderName}\", the folder this build makes in Penumbra's mod directory, once the user has asked for it.";

    /// <summary>
    /// The choices for every candidate of a pending fit, as the caller gave them; null with <paramref name="error"/> when one is
    /// missing, named twice or names no candidate. Nothing is taken from the fit's own defaults.
    /// </summary>
    public static List<DyeableChoice>? Choices(IReadOnlyList<DyeableCandidate> candidates, IReadOnlyList<string> materialNames,
        IReadOnlyList<DyeableAnswer> answers, out string? error)
    {
        error = null;
        var byMaterial = new Dictionary<int, DyeableAnswer>();
        foreach (var answer in answers)
        {
            var index = int.TryParse(answer.Material, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number
                : IndexOf(materialNames, answer.Material);
            if (index < 0 || !candidates.Any(c => c.Material == index))
            {
                error = $"\"{answer.Material}\" is not one of the materials the fit asks about.";
                return null;
            }
            if (!byMaterial.TryAdd(index, answer))
            {
                error = $"\"{answer.Material}\" is answered twice.";
                return null;
            }
        }
        var missing = candidates.Where(c => !byMaterial.ContainsKey(c.Material)).Select(c => Name(materialNames, c.Material)).ToList();
        if (missing.Count > 0)
        {
            error = $"Answer every material the fit asks about; missing: {string.Join(", ", missing)}.";
            return null;
        }
        return candidates.Select(c => new DyeableChoice(c.Material, byMaterial[c.Material].Dyeable, byMaterial[c.Material].Normal)).ToList();
    }

    private static int IndexOf(IReadOnlyList<string> names, string name)
    {
        for (int i = 0; i < names.Count; i++)
            if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    private static string Name(IReadOnlyList<string> names, int index) => index >= 0 && index < names.Count ? names[index] : $"#{index}";

    /// <summary>
    /// What a name finds: the entries named exactly that (ignoring case), or else every entry with each word of it, in
    /// the item browser's way (see <see cref="Studio.Services.Library.ItemSearch.Matches"/>).
    /// </summary>
    public static List<T> FindByName<T>(IEnumerable<T> entries, Func<T, string> name, string query)
    {
        var list = entries.ToList();
        var exact = list.Where(e => string.Equals(name(e), query.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return exact.Count > 0 ? exact : list.Where(e => Studio.Services.Library.ItemSearch.Matches(name(e), query)).ToList();
    }

    /// <summary>Why a .pmp may not be written at <paramref name="path"/>, or null when it may: a new file, outside Penumbra's mod directory.</summary>
    public static string? PmpProblem(string? path, string? modRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return "Give the .pmp's full path.";
        if (!path.EndsWith(".pmp", StringComparison.OrdinalIgnoreCase))
            return "The file must end in .pmp.";
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return "That is not a file path."; }
        if (File.Exists(full) || Directory.Exists(full))
            return $"{full} is already there. Pick a new file.";
        if (!Directory.Exists(Path.GetDirectoryName(full)))
            return "The folder for the .pmp doesn't exist.";
        if (!string.IsNullOrWhiteSpace(modRoot))
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modRoot)) + Path.DirectorySeparatorChar;
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return "Write the .pmp outside Penumbra's mod directory.";
        }
        return null;
    }

    /// <summary>
    /// Writes the mod in <paramref name="modFolder"/> as a .pmp: a zip with meta.json at its root, every file but .bak
    /// files. The file is new (an existing one is never replaced) and is deleted again when the write fails.
    /// </summary>
    public static (int Files, long Bytes) WritePmp(string modFolder, string path)
    {
        if (!File.Exists(Path.Combine(modFolder, "meta.json")))
            throw new InvalidOperationException($"{modFolder} has no meta.json, so it is no Penumbra mod.");
        var files = Directory.EnumerateFiles(modFolder, "*", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modFolder)) + Path.DirectorySeparatorChar;
        // Throws for a file that is there already, before anything of ours exists to delete.
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (stream)
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (var file in files)
                    zip.CreateEntryFromFile(file, Path.GetFullPath(file)[root.Length..].Replace('\\', '/'), CompressionLevel.Optimal);
            }
            return (files.Count, new FileInfo(path).Length);
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
