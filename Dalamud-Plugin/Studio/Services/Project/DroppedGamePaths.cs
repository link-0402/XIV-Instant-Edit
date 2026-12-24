using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models.Resources;

namespace InstantEdit.Studio.Services.Project;

/// <summary>
/// What the folders of files on disk say about their game paths ("…/chara/equipment/e0001/…"), the files a dropped folder
/// adds, and what is worth saying about a typed game path. Dalamud-free.
/// </summary>
internal static class DroppedGamePaths
{
    /// <summary>The most files dropped folders add at once.</summary>
    public const int MaxFiles = 500;

    /// <summary>The most entries looked at in dropped folders, so one full of other files can't hold up the game.</summary>
    private const int MaxScanned = 20_000;

    /// <summary>The game's folders under chara/: a "chara" folder with another one in it is not the game's.</summary>
    private static readonly HashSet<string> CharaFolders = new(StringComparer.Ordinal)
        { "accessory", "action", "common", "demihuman", "equipment", "human", "monster", "weapon", "xls" };

    /// <summary>The other folders game paths start with, and the kinds of file each holds (null for any).</summary>
    private static readonly Dictionary<string, string[]?> Roots = new(StringComparer.Ordinal)
    {
        ["ui"]       = [".tex", ".atex", ".uld"],
        ["sound"]    = [".scd"],
        ["vfx"]      = null,
        ["bgcommon"] = null,
    };

    /// <summary>
    /// The full game path the folders of a file on disk give it, or null: from chara/ when one of the game's folders is under it, else
    /// from the outermost of the other folders that gives a path the game has, else from the outermost one that could. An image becomes
    /// a .tex (a VFX texture an .atex where the game has one). Not sure when neither the game nor chara/ confirms it: a folder of the
    /// user's own can be called "vfx" too.
    /// </summary>
    public static (string Path, bool Sure)? Of(string file, Func<string, bool> inGame)
    {
        var parts = PathNormalizer.GamePath(file).Split('/');
        var extension = Path.GetExtension(parts[^1]);
        bool image = extension is ".png" or ".jpg" or ".jpeg" or ".tga" or ".dds";
        if (image)
            extension = ".tex";

        var found = new List<string>();
        for (int i = 0; i < parts.Length - 2; i++)
        {
            bool chara = parts[i] == "chara" && CharaFolders.Contains(parts[i + 1]);
            if (!chara && !(Roots.TryGetValue(parts[i], out var kinds) && kinds?.Contains(extension) != false && !HoldsAnotherRoot(i)))
                continue;
            var path = string.Join('/', parts[i..]);
            if (image)
                path = Path.ChangeExtension(path, ".tex");
            if (image && !inGame(path) && Path.ChangeExtension(path, ".atex") is var effect && inGame(effect))
                path = effect;
            if (!PathNormalizer.LooksLikeGamePath(path) || !PathNormalizer.HasStorableSegments(path))
                continue;
            if (chara)
                return (path, true);
            found.Add(path);
        }
        return found.Count == 0 ? null : found.FirstOrDefault(inGame) is { } known ? (known, true) : (found[0], false);

        // A folder of the user's own that happens to be called "ui" or "vfx", with the game's folders in it. The game has
        // sound/vfx/ and bgcommon/vfx/ itself.
        bool HoldsAnotherRoot(int i)
            => (Roots.ContainsKey(parts[i + 1]) || parts[i + 1] == "chara") && !(parts[i] is "sound" or "bgcommon" && parts[i + 1] == "vfx");
    }

    /// <summary>
    /// The files dropped folders add, in name order: those a mod can use, in any folder under them (links and hidden ones
    /// left out). <paramref name="more"/> says that some were left out past <paramref name="max"/>.
    /// </summary>
    public static List<string> FilesIn(IEnumerable<string> folders, out bool more, int max = MaxFiles)
    {
        more = false;
        var files = new List<string>();
        int scanned = 0;
        foreach (var folder in folders)
        {
            var found = new List<string>();
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions
                         {
                             RecurseSubdirectories = true,
                             IgnoreInaccessible    = true,
                             AttributesToSkip      = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
                         }))
                {
                    bool usable = Usable(file);
                    if (++scanned > MaxScanned || usable && files.Count + found.Count >= max)
                    {
                        more = true;
                        break;
                    }
                    if (usable)
                        found.Add(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // a folder that is gone or can't be read adds what was found so far
            }
            files.AddRange(found.Order(StringComparer.OrdinalIgnoreCase));
            if (more)
                break;
        }
        return files;
    }

    /// <summary>Whether a file is of a kind a mod carries: an image, or one of the game's own.</summary>
    private static bool Usable(string file)
        => AddPathPattern.IsTexture(file) || ResourceKinds.FromGamePath(file) != ResourceKind.Other;

    /// <summary>
    /// A quiet note on a typed game path the game has no file at, or null. None for a path that isn't one yet, nor for one the mod
    /// already uses (<paramref name="inMod"/>: it has a file there, or one of its files loads it), which is new on purpose.
    /// </summary>
    public static string? Note(string typed, Func<string, bool> inMod, Func<string, bool> inGame)
    {
        var path = PathNormalizer.GamePath(typed);
        return PathNormalizer.LooksLikeGamePath(path) && PathNormalizer.HasStorableSegments(path) && !inMod(path) && !inGame(path)
            ? "The game has no file here."
            : null;
    }
}
