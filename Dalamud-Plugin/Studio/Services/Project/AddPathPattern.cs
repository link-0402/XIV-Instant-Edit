using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Resources;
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
    public static List<PatternPath> Of(PenumbraModMeta meta, ModGroupView group) => Of(meta, group.FileSets.Select(o => o.Ref));

    /// <summary>The game paths the whole mod carries files at, its default files and every option, the most used first.</summary>
    public static List<PatternPath> OfMod(PenumbraModMeta meta) => Of(meta, meta.FileCarriers());

    private static List<PatternPath> Of(PenumbraModMeta meta, IEnumerable<OptionRef> carriers)
        => carriers
            .SelectMany(o => meta.FilesOf(o).Select(f => (Path: PathNormalizer.GamePath(f.GamePath), f.RelPath)).DistinctBy(f => f.Path))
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
    /// For new files the group's pattern left open, with <paramref name="guesses"/> their first guesses, the game path the
    /// whole mod's paths (<paramref name="paths"/>, see <see cref="OfMod"/>) give each, else its guess: the one path named
    /// as the file, or with a file of its name (with a guess: in the guess's set, and no texture); for a model or material named
    /// for a race, the one path of its name with the race set aside, put in its own race; else the one path it fits, for
    /// a model or material whose name holds no game id, or another file with no guess. With <paramref name="distinct"/>
    /// (the files go into one option) a path two files would get goes to neither, nor does one in <paramref name="taken"/>
    /// (what the pattern gave the option's other files).
    /// </summary>
    public static string[] FromMod(IReadOnlyList<string> sources, IReadOnlyList<string> guesses, IReadOnlyList<PatternPath> paths,
        IReadOnlyCollection<string> taken, bool distinct)
    {
        var found = sources.Select((source, s) => ModPathFor(source, guesses[s], paths)).ToArray();
        if (distinct)
        {
            var twice = found.OfType<string>().GroupBy(p => p).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            for (int s = 0; s < found.Length; s++)
                if (found[s] is { } path && (twice.Contains(path) || taken.Contains(path)))
                    found[s] = null;
        }
        return found.Select((path, s) => path ?? guesses[s]).ToArray();
    }

    private static string? ModPathFor(string source, string guess, IReadOnlyList<PatternPath> paths)
    {
        var fits = paths.Where(p => Fits(source, p)).ToList();
        var stem = Stem(source);
        // A mod file's own name places a file with no guess. With a guess it places a model or material in the guess's
        // set only, and no texture: "mask.tex" may be another item's of the same set.
        bool ownName = guess.Length == 0 || !IsTexture(source);
        var set = guess.Length == 0 ? null : ResourceNaming.SetKey(PathNormalizer.GamePath(guess));
        var named = fits.Where(p => Stem(p.GamePath) == stem
                                    || ownName && (set == null || ResourceNaming.SetKey(p.GamePath) == set) && p.RelPaths.Any(r => Stem(r) == stem)).ToList();
        if (named.Count == 1)
            return named[0].GamePath;

        var name = Path.GetFileName(source).ToLowerInvariant();
        bool modelOrMaterial = Path.GetExtension(name) is ".mdl" or ".mtrl";
        var race = modelOrMaterial ? MaterialNaming.RaceCodeIn(name) : string.Empty;
        if (race.Length > 0)
        {
            var bare = MaterialNaming.WithRaceCode(name, "####");
            var twins = fits.Select(p => p.GamePath)
                            .Where(p => MaterialNaming.RaceCodeIn(Path.GetFileName(p)).Length > 0 && MaterialNaming.WithRaceCode(Path.GetFileName(p), "####") == bare)
                            .Select(p => p.Replace($"c{MaterialNaming.RaceCodeIn(Path.GetFileName(p))}", $"c{race}", StringComparison.Ordinal))
                            .Distinct()
                            .ToList();
            return twins.Count == 1 ? twins[0] : null;
        }
        // A model or material whose name holds a game id (w0101, b0001) says which game file it is: only its name places it.
        bool open = modelOrMaterial ? !HasGameId(name) : guess.Length == 0;
        return open && fits.Count == 1 ? fits[0].GamePath : null;
    }

    /// <summary>Whether a file name holds a game id: a letter followed by four digits ("c0101", "e0001", "w0101", "b0001").</summary>
    private static bool HasGameId(string name)
    {
        for (int i = 0; i + 4 < name.Length; i++)
            if (char.IsAsciiLetter(name[i]) && char.IsAsciiDigit(name[i + 1]) && char.IsAsciiDigit(name[i + 2])
                && char.IsAsciiDigit(name[i + 3]) && char.IsAsciiDigit(name[i + 4]))
                return true;
        return false;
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
