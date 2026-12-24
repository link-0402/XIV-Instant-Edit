using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace InstantEdit.Studio.Services;

/// <summary>
/// A mod folder a build made, as it was once Penumbra had read it: its meta.json, and every other file's size and time.
/// "Build again" replaces the folder only while it still reads the same, so nothing written into it since is lost.
/// </summary>
internal sealed class BuiltModFolder
{
    private readonly string _state;

    private BuiltModFolder(string folder, string state)
    {
        Folder = folder;
        _state = state;
    }

    public string Folder { get; }

    /// <summary>The folder as it is now, or null when it can't be read.</summary>
    public static BuiltModFolder? Of(string folder) => StateOf(folder) is { } state ? new BuiltModFolder(folder, state) : null;

    /// <summary>Whether the folder still holds what the build left in it. Reads the disk.</summary>
    public bool Unchanged => ReadsTheSame(Folder);

    /// <summary>A path beside <paramref name="folder"/> that isn't taken, for a build that will replace it or the mod it replaces.</summary>
    public static string Beside(string folder, string tag) => $"{folder}.{tag}-{Guid.NewGuid().ToString("N")[..8]}";

    /// <summary>
    /// Puts the finished mod in <paramref name="built"/> where this one is: this one is set aside, checked once more and
    /// deleted last. Returns why it wasn't done, with this mod back in its place, or null. <paramref name="leftover"/> is
    /// what to say when the replaced mod couldn't be deleted.
    /// </summary>
    public string? ReplaceWith(string built, out string? leftover)
    {
        leftover = null;
        var aside = Beside(Folder, "old");
        if (Move(Folder, aside) is { } held)
            return $"the mod built before is in use ({held})";

        // Checked where nothing else writes it any more.
        var problem = ReadsTheSame(aside) ? Move(built, Folder) : "the mod built before was changed since";
        if (problem != null)
            return Move(aside, Folder) is { } stuck ? $"{problem}. The mod built before is now in {aside} ({stuck})" : problem;

        if (ModBuilder.DeleteLeftovers(aside) is { } kept)
            leftover = $"the mod built before could not be removed ({kept}). Delete {aside}.";
        return null;
    }

    private bool ReadsTheSame(string folder) => StateOf(folder) == _state;

    /// <summary>meta.json by its content, every other file by its path, size and time; null when something can't be read.</summary>
    private static string? StateOf(string folder)
    {
        try
        {
            var meta = Path.Combine(folder, "meta.json");
            var state = new StringBuilder(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(meta))));
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)
                         .Select(f => (Rel: Path.GetRelativePath(folder, f.FullName), f.Length, f.LastWriteTimeUtc))
                         .Where(f => f.Rel != "meta.json").OrderBy(f => f.Rel, StringComparer.Ordinal))
                state.Append('\n').Append(file.Rel).Append('|').Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks);
            return state.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Renames a folder, trying again while something briefly holds a file in it. Returns why it failed, or null.</summary>
    private static string? Move(string from, string to)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 4 || !Directory.Exists(from))
                    return ex.Message;
                Thread.Sleep(100 * (attempt + 1));
            }
        }
    }
}
