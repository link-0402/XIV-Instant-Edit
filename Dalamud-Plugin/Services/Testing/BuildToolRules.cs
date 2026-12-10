using System.Globalization;
using System.IO.Compression;
using System.Text.Json.Nodes;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;

namespace InstantEdit.Services.Testing;

/// <summary>
/// A material's answer the build tool's caller gave: the material by name or by its index in the fit; of colour variants, the
/// diffuse it is made dyeable from by file name or index (null: the first); whether it takes its part masks (null: as the window would tick).
/// </summary>
internal sealed record DyeableAnswer(string Material, bool Dyeable, bool Normal, string? From = null, bool? Masks = null);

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
    /// missing, named twice, names no candidate or a diffuse it doesn't have. Dyeable and normal are never taken from the fit's own
    /// defaults; an answer that leaves out the part masks gets what the window would tick.
    /// </summary>
    public static List<DyeableChoice>? Choices(IReadOnlyList<DyeableCandidate> candidates, IReadOnlyList<string> materialNames,
        IReadOnlyList<DyeableAnswer> answers, out string? error)
    {
        error = null;
        var byMaterial = new Dictionary<int, (DyeableAnswer Answer, string? From)>();
        foreach (var answer in answers)
        {
            var index = int.TryParse(answer.Material, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number
                : IndexOf(materialNames, answer.Material);
            if (index < 0 || candidates.FirstOrDefault(c => c.Material == index) is not { } candidate)
            {
                error = $"\"{answer.Material}\" is not one of the materials the fit asks about.";
                return null;
            }
            string? from = null;
            if (answer.From != null && (from = DiffuseNamed(candidate, answer.From, out error)) == null)
                return null;
            if (!byMaterial.TryAdd(index, (answer, from)))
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
        var window = DyeableFit.Defaults(candidates);
        return candidates.Select(c =>
        {
            var (answer, from) = byMaterial[c.Material];
            return new DyeableChoice(c.Material, answer.Dyeable, answer.Normal, from, answer.Masks ?? window.First(w => w.Material == c.Material).Masks);
        }).ToList();
    }

    /// <summary>
    /// The candidate's diffuse <paramref name="from"/> names: its index among the candidate's diffuses, or its file name (or full path);
    /// null with why for none, or for a file name two of them share.
    /// </summary>
    private static string? DiffuseNamed(DyeableCandidate candidate, string from, out string? error)
    {
        error = null;
        var diffuses = DyeableFit.DiffusesOf(candidate);
        if (int.TryParse(from, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            if (index < diffuses.Count)
                return diffuses[index];
        }
        else
        {
            var named = diffuses.Where(d => string.Equals(d, from, StringComparison.OrdinalIgnoreCase)
                                            || string.Equals(Path.GetFileName(d), from, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 1)
                return named[0];
            if (named.Count > 1)
            {
                error = $"\"{from}\" names {named.Count} diffuses; pass its index instead.";
                return null;
            }
        }
        error = $"\"{from}\" is not one of the diffuses the fit found for that material.";
        return null;
    }

    /// <summary>
    /// A pending fit's candidate as the build tool's status shows it: its material, diffuses and part masks (file names), what the
    /// stash had for it, and what the window would tick (<paramref name="suggestion"/>; masks only when it found any).
    /// </summary>
    public static JsonObject CandidateJson(DyeableCandidate candidate, IReadOnlyList<string> materialNames, DyeableChoice? suggestion) => new()
    {
        ["index"]             = candidate.Material,
        ["material"]          = candidate.Material >= 0 && candidate.Material < materialNames.Count ? materialNames[candidate.Material] : null,
        ["diffuse"]           = candidate.Diffuse,
        ["diffuses"]          = new JsonArray(DyeableFit.DiffusesOf(candidate).Select(d => (JsonNode?)Path.GetFileName(d)).ToArray()),
        ["masks"]             = new JsonArray(candidate.Masks.Select(m => (JsonNode?)Path.GetFileName(m)).ToArray()),
        ["only_diffuse"]      = candidate.OnlyDiffuse,
        ["has_normal"]        = candidate.HasNormal,
        ["has_variants"]      = candidate.HasVariants,
        ["window_would_tick"] = new JsonObject
        {
            ["dyeable"] = suggestion?.Dyeable,
            ["normal"]  = suggestion?.Normal,
            ["masks"]   = candidate.Masks.Count > 0 ? suggestion?.Masks : null,
        },
    };

    /// <summary>A texture's part masks as the build tool's status shows them, each by file name with its dye ("auto", "dye1", "dye2", "none"); null for none.</summary>
    public static JsonArray? MaskStatus(TextureSlot texture)
        => texture.DyeableMasks.Count == 0 ? null
         : new JsonArray(texture.DyeableMasks.Select(m => (JsonNode?)new JsonObject
         {
             ["name"] = Path.GetFileName(m.Path),
             ["pick"] = m.Dye.ToString().ToLowerInvariant(),
         }).ToArray());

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
