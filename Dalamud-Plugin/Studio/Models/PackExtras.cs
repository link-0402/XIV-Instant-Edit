using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Studio.Models;

/// <summary>A file at a typed game path, of no item of the modpack.</summary>
[Serializable]
public class PackFile
{
    public string GamePath { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;

    public PackFile Clone() => new() { GamePath = GamePath, Source = Source };
}

/// <summary>A file swap: the game loads <see cref="Target"/> in place of <see cref="GamePath"/>.</summary>
[Serializable]
public class PackSwap
{
    public string GamePath { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;

    public PackSwap Clone() => new() { GamePath = GamePath, Target = Target };
}

/// <summary>What an option (or the default files) of the draft carries beside its items: files at typed game paths, file swaps and metadata entries.</summary>
[Serializable]
public class PackExtras
{
    public List<PackFile> Files { get; set; } = new();
    public List<PackSwap> Swaps { get; set; } = new();

    /// <summary>Penumbra manipulations, each as the JSON meta.json has.</summary>
    public List<string> Manipulations { get; set; } = new();

    [Newtonsoft.Json.JsonIgnore]
    public bool IsEmpty => Files.Count + Swaps.Count + Manipulations.Count == 0;

    [Newtonsoft.Json.JsonIgnore]
    public int Count => Files.Count + Swaps.Count + Manipulations.Count;

    public PackExtras Clone() => new()
    {
        Files = Files.Select(f => f.Clone()).ToList(), Swaps = Swaps.Select(s => s.Clone()).ToList(), Manipulations = Manipulations.ToList(),
    };

    /// <summary>
    /// Adds what <paramref name="other"/> has at places this one has nothing at; what it has already wins, as the option
    /// merged into does. Returns how many it left out.
    /// </summary>
    public int Take(PackExtras other)
    {
        int before = Count;
        foreach (var file in other.Files.Where(f => !Has(f.GamePath)).ToList())
            Files.Add(file.Clone());
        foreach (var swap in other.Swaps.Where(s => !Has(s.GamePath)).ToList())
            Swaps.Add(swap.Clone());
        var known = Manipulations.Select(Identity).ToHashSet(StringComparer.Ordinal);
        Manipulations.AddRange(other.Manipulations.Where(m => known.Add(Identity(m))));
        return other.Count - (Count - before);
    }

    /// <summary>Adds what <paramref name="other"/> has over what this one has at the same places; returns how many it replaced.</summary>
    public int Put(PackExtras other)
    {
        int before = Count;
        bool Theirs(string path) => other.Has(path);
        Files.RemoveAll(f => Theirs(f.GamePath));
        Swaps.RemoveAll(s => Theirs(s.GamePath));
        var identities = other.Manipulations.Select(Identity).ToHashSet(StringComparer.Ordinal);
        Manipulations.RemoveAll(m => identities.Contains(Identity(m)));
        int replaced = before - Count;
        Take(other);
        return replaced;
    }

    private bool Has(string gamePath)
        => Files.Any(f => PathNormalizer.SameGamePath(f.GamePath, gamePath)) || Swaps.Any(s => PathNormalizer.SameGamePath(s.GamePath, gamePath));

    internal static string Identity(string manipulation) => PenumbraModMeta.IdentityOf(Newtonsoft.Json.Linq.JObject.Parse(manipulation));
}

/// <summary>What can stand at a game path of an option, for the draft and for a mod.</summary>
internal static class PathEntries
{
    /// <summary>
    /// Why <paramref name="from"/> can't be swapped for <paramref name="to"/> in a place, or null.
    /// <paramref name="taken"/> says whether the place has a file or another swap at a path.
    /// </summary>
    public static string? WhyNotSwap(string from, string to, Func<string, bool> taken)
    {
        from = PathNormalizer.GamePath(from);
        to   = PathNormalizer.GamePath(to);
        if (from.Length == 0 || to.Length == 0)
            return "Enter both game paths.";
        if ((Bad(from) ?? Bad(to)) is { } bad)
            return bad;
        if (PathNormalizer.SameGamePath(from, to))
            return "Both paths are the same.";
        if (!string.Equals(System.IO.Path.GetExtension(from), System.IO.Path.GetExtension(to), StringComparison.OrdinalIgnoreCase))
            return "Both files must be of the same type.";
        return taken(from) ? "This option already has something at that path." : null;
    }

    /// <summary>Why a file can't go at a typed game path of a place, or null.</summary>
    public static string? WhyNotFile(string gamePath, string source, Func<string, bool> taken)
    {
        gamePath = PathNormalizer.GamePath(gamePath);
        if (gamePath.Length == 0)
            return "Enter a game path.";
        if (Bad(gamePath) is { } bad)
            return bad;
        if (source.Trim().Length == 0)
            return "Pick a file.";
        return taken(gamePath) ? "This option already has something at that path." : null;
    }

    private static string? Bad(string path)
        => PathNormalizer.LooksLikeGamePath(path) && PathNormalizer.HasStorableSegments(path) ? null : $"{path} is not a game path.";
}
