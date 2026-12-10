using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Stash;

namespace InstantEdit.Studio.Services.Project;

/// <summary>A game path the options of a group carry a file at: how many of them do, and their files inside the mod folder.</summary>
internal sealed record PatternPath(string GamePath, int Options, IReadOnlyList<string> RelPaths);

/// <summary>
/// Where files added to an option of a group most likely go: the game paths the group's options already
/// carry files at, matched to each new file by its name (a file of the same name, or the same texture role:
/// "x_norm.png" for "..._normal.tex") and, for textures the names leave open, by which of those files it
/// looks like (see <see cref="TextureLook"/>).
/// </summary>
internal static class AddPathPattern
{
    /// <summary>How many of a path's files are read to tell what goes there.</summary>
    public const int LookSamples = 2;

    /// <summary>
    /// How unlike a path's files a texture may look and still go there, and how much closer it must be than to
    /// the next path. Measured on 25 mods' option groups (2026-11-29), one option's textures held out against the
    /// others' with names ignored: of 100, 56 went right, 2 wrong, 42 stayed open (most of them one file at two paths).
    /// </summary>
    private const double LookMatch = 1.0, LookMargin = 0.2;

    private static readonly int Normal = ModCheck.RoleOf("x_n.tex"), Diffuse = ModCheck.RoleOf("x_d.tex"), Mask = ModCheck.RoleOf("x_m.tex");

    /// <summary>The game paths a group's options carry files at, the most used first.</summary>
    public static List<PatternPath> Of(PenumbraModMeta meta, ModGroupView group)
        => group.FileSets
            .SelectMany(o => meta.FilesOf(o.Ref).Select(f => (Path: PathNormalizer.GamePath(f.GamePath), f.RelPath)).DistinctBy(f => f.Path))
            .GroupBy(f => f.Path)
            .Select(g => new PatternPath(g.Key, g.Count(), g.Select(f => f.RelPath).ToList()))
            .OrderByDescending(p => p.Options)
            .ThenBy(p => p.GamePath, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The game paths a path menu offers, each once and only those <paramref name="fits"/> takes: <paramref name="first"/> (the
    /// group's pattern, or the entry's paths), then the paths the mod's options point at, then those its files use, each set
    /// in name order. So an option of a group with no files yet still offers the mod's texture paths.
    /// </summary>
    public static List<(string Path, int Options)> MenuPaths(IEnumerable<(string Path, int Options)> first, IEnumerable<string> own,
        IEnumerable<string> used, Func<string, bool> fits, int max)
    {
        IEnumerable<(string Path, int Options)> Rest(IEnumerable<string> paths)
            => paths.Select(PathNormalizer.GamePath).Where(p => p.Length > 0).Order(StringComparer.Ordinal).Select(p => (p, 0));
        return first.Concat(Rest(own)).Concat(Rest(used))
                    .DistinctBy(p => p.Path)
                    .Where(p => fits(p.Path))
                    .Take(max)
                    .ToList();
    }

    /// <summary>Whether a new file could go to the path: a file of its kind, not named as another texture role.</summary>
    public static bool Fits(string source, PatternPath path)
    {
        if (!ResourceKinds.Accepts(path.GamePath, source))
            return false;
        int mine = RoleOf(source), theirs = RoleOf(path);
        return mine < 0 || theirs < 0 || mine == theirs;
    }

    /// <summary>
    /// For each new file the index of the path its name gives it, -1 where the names don't say: the one path a
    /// file of the same name is at, else the one path of its texture role, else for a texture the only path it
    /// could go to (a model or material is the file its name says, so it only goes where one of its name is).
    /// With <paramref name="distinct"/> (the files go into one option) a path two files would get goes to neither.
    /// </summary>
    public static int[] ByName(IReadOnlyList<string> sources, IReadOnlyList<PatternPath> paths, bool distinct)
    {
        var picked = new int[sources.Count];
        for (int s = 0; s < sources.Count; s++)
        {
            var source = sources[s];
            var fits = Enumerable.Range(0, paths.Count).Where(p => Fits(source, paths[p])).ToList();
            var stem = Stem(source);
            int role = RoleOf(source);
            var named = fits.Where(p => Stem(paths[p].GamePath) == stem || paths[p].RelPaths.Any(r => Stem(r) == stem)).ToList();
            var ofRole = role < 0 ? new List<int>() : fits.Where(p => RoleOf(paths[p]) == role).ToList();
            var among = named.Count > 0 ? named : ofRole.Count > 0 ? ofRole : IsTexture(source) ? fits : new List<int>();
            picked[s] = among.Count == 1 ? among[0] : -1;
        }
        if (distinct)
            foreach (var twice in picked.Where(p => p >= 0).GroupBy(p => p).Where(g => g.Count() > 1).Select(g => g.Key).ToList())
                for (int s = 0; s < picked.Length; s++)
                    if (picked[s] == twice)
                        picked[s] = -1;
        return picked;
    }

    /// <summary>
    /// <paramref name="picked"/> with what the names left open filled by look: a texture goes to the path whose
    /// files it looks most like, when it is like enough and clearly more than the next path (the closest pairs
    /// first; with <paramref name="distinct"/> each path once). A file or path without a look stays as it was.
    /// </summary>
    public static int[] ByLook(IReadOnlyList<int> picked, IReadOnlyList<string> sources, IReadOnlyList<PatternPath> paths, bool distinct,
        IReadOnlyList<TextureLook?> sourceLooks, IReadOnlyList<IReadOnlyList<TextureLook>> pathLooks)
    {
        var result = picked.ToArray();
        var taken = new HashSet<int>(distinct ? result.Where(p => p >= 0) : Enumerable.Empty<int>());
        var pairs = new List<(int Source, int Path, double Distance)>();
        for (int s = 0; s < sources.Count; s++)
        {
            if (result[s] >= 0 || sourceLooks[s] is not { } look)
                continue;
            for (int p = 0; p < paths.Count; p++)
                if (pathLooks[p].Count > 0 && Fits(sources[s], paths[p]))
                    pairs.Add((s, p, pathLooks[p].Min(look.Distance)));
        }

        var unsure = new HashSet<int>();
        foreach (var (source, path, distance) in pairs.OrderBy(p => p.Distance))
        {
            if (distance > LookMatch)
                break;
            if (result[source] >= 0 || unsure.Contains(source) || taken.Contains(path))
                continue;
            var next = pairs.Where(p => p.Source == source && p.Path != path && !taken.Contains(p.Path)).Select(p => p.Distance).DefaultIfEmpty(double.MaxValue).Min();
            if (next - distance < LookMargin)
            {
                unsure.Add(source);
                continue;
            }
            result[source] = path;
            if (distinct)
                taken.Add(path);
        }
        return result;
    }

    /// <summary>The looks of each path's first files that can be read, for <see cref="ByLook"/>; none for a path that takes no texture.</summary>
    public static List<IReadOnlyList<TextureLook>> LooksOf(IReadOnlyList<PatternPath> paths, string modFolder, CancellationToken cancel)
    {
        var looks = new List<IReadOnlyList<TextureLook>>();
        foreach (var path in paths)
        {
            var read = new List<TextureLook>();
            if (IsTexture(path.GamePath))
                foreach (var rel in path.RelPaths.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (read.Count == LookSamples)
                        break;
                    try
                    {
                        if (TextureLook.Of(Backups.ModPaths.Resolve(modFolder, rel), cancel) is { } look)
                            read.Add(look);
                    }
                    catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                    {
                        // a file outside the mod folder, or one that can't be reached, shows nothing
                    }
                }
            looks.Add(read);
        }
        return looks;
    }

    /// <summary>Whether a file (or game path) is a texture whose look can be read.</summary>
    public static bool IsTexture(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".tex" or ".png" or ".jpg" or ".jpeg" or ".tga" or ".dds";

    /// <summary>
    /// The texture role a new file's name gives it (as <see cref="ModCheck.RoleOf"/> numbers them), -1 for none:
    /// the game's suffixes first, then for an image the words other tools name their maps with ("Stripes Normal.png").
    /// </summary>
    private static int RoleOf(string source)
    {
        int role = ModCheck.RoleOf(source);
        if (role >= 0 || !IsTexture(source))
            return role;
        return TexturePurposes.FromFileName(Path.GetFileName(source)) switch
        {
            TexturePurpose.Normal  => Normal,
            TexturePurpose.Diffuse => Diffuse,
            TexturePurpose.Mask    => Mask,
            _                      => -1,
        };
    }

    /// <summary>The texture role of a path: its own name's, else that of the first file there whose name has one.</summary>
    private static int RoleOf(PatternPath path)
    {
        int role = ModCheck.RoleOf(path.GamePath);
        return role >= 0 ? role : path.RelPaths.Select(ModCheck.RoleOf).FirstOrDefault(r => r >= 0, -1);
    }

    private static string Stem(string path) => Path.GetFileNameWithoutExtension(path).TrimStart('-').ToLowerInvariant();
}
