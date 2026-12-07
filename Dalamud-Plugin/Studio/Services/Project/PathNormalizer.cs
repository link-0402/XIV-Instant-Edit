using System;
using System.IO;

namespace InstantEdit.Studio.Services.Project;

/// <summary>
/// The one place paths are compared. Penumbra keys a mod's files by game path (forward slashes,
/// compared without case) and points them at files relative to the mod folder, written with
/// backslashes by Penumbra itself and with forward slashes by many tools. Stored strings are never
/// rewritten — only the keys used to compare them are normalised here.
/// </summary>
internal static class PathNormalizer
{
    /// <summary>A game path as a comparison key: forward slashes, no leading slash, lower case.</summary>
    public static string GamePath(string path)
        => path.Replace('\\', '/').Trim().TrimStart('/').ToLowerInvariant();

    /// <summary>A mod-relative path as a comparison key: forward slashes, no leading slash, lower case.</summary>
    public static string RelKey(string relPath)
    {
        var key = relPath.Replace('\\', '/').Trim().TrimStart('/').ToLowerInvariant();
        // "./a" and "a//b" name the same file as "a" and "a/b".
        return key.Contains("./", StringComparison.Ordinal) || key.Contains("//", StringComparison.Ordinal) || key.EndsWith("/.", StringComparison.Ordinal)
            ? string.Join('/', key.Split('/').Where(part => part is not ("" or ".")))
            : key;
    }

    /// <summary>A mod-relative path as written into meta.json: backslashes, as Penumbra writes them.</summary>
    public static string RelPathForMeta(string relPath)
        => relPath.Replace('/', '\\').Trim().TrimStart('\\');

    public static bool SameRel(string a, string b) => string.Equals(RelKey(a), RelKey(b), StringComparison.Ordinal);

    public static bool SameGamePath(string a, string b) => string.Equals(GamePath(a), GamePath(b), StringComparison.Ordinal);

    /// <summary>Whether a meta.json file value is an absolute path rather than one inside the mod folder (rare, legacy).</summary>
    public static bool IsAbsolute(string relPath)
        => relPath.Length > 2 && (Path.IsPathFullyQualified(relPath) || relPath.StartsWith(@"\\", StringComparison.Ordinal));

    /// <summary>
    /// Whether a relative path stays inside the mod folder: not rooted, and no ".." segment. Every
    /// path this plugin writes to goes through this, so a crafted meta.json cannot make it write
    /// anywhere else.
    /// </summary>
    public static bool IsSafeRel(string relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath) || IsAbsolute(relPath) || Path.IsPathRooted(relPath))
            return false;
        foreach (var part in relPath.Replace('\\', '/').Split('/'))
            if (part == "..")
                return false;
        return true;
    }

    /// <summary>Stands in for a value that points outside the mod folder: a place under it where no file is, so nothing outside is ever touched.</summary>
    public const string OutsideModName = "instant_edit_outside_the_mod_folder";

    /// <summary>
    /// The file on disk a meta.json value points at, under the mod folder. A value that is not a
    /// safe relative path (absolute, network, a drive like "C:x", or climbing with "..") is outside
    /// the mod: it maps to <see cref="OutsideModName"/> (never a file), so no caller stats, reads or
    /// writes whatever the mod's meta.json names.
    /// </summary>
    public static string ToDiskPath(string modFolder, string relPath)
        => !IsSafeRel(relPath)
            ? Path.Combine(modFolder, OutsideModName)
            : Path.Combine(modFolder, relPath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar));

    /// <summary>Whether a string looks like a game path at all: a folder, a file name and an extension, no drive or backslash.</summary>
    public static bool LooksLikeGamePath(string path)
    {
        var p = path.Trim();
        if (p.Length < 5 || p.Contains(':') || p.Contains('\\') || p.StartsWith('/') || p.Contains("//", StringComparison.Ordinal))
            return false;
        int slash = p.LastIndexOf('/');
        int dot = p.LastIndexOf('.');
        return slash > 0 && dot > slash + 1 && dot < p.Length - 1;
    }

    /// <summary>
    /// Whether every part of a typed game path can be a folder or file name in a mod folder: no "."
    /// or ".." part, and none of the characters Windows cannot store in a name.
    /// </summary>
    public static bool HasStorableSegments(string path)
    {
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var part in path.Trim().Split('/'))
            if (part is "." or ".." || part.IndexOfAny(invalid) >= 0)
                return false;
        return true;
    }

    /// <summary>
    /// A file or folder name made safe for a path segment (used for option folders inside a mod). A name
    /// Windows reads as a device (CON, NUL, COM1 and the like, with or without an extension) gets a '_' in
    /// front, as <c>PortSession.SanitizeFolderName</c> does: a folder or file of that name cannot be made.
    /// </summary>
    public static string SafeSegment(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = InstantEdit.Services.PathRules.PlainDashes(name.Trim()).ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (Array.IndexOf(invalid, chars[i]) >= 0)
                chars[i] = '_';
        var result = new string(chars).Trim().TrimEnd('.');
        if (result.Length == 0)
            return "_";
        return InstantEdit.Services.PathRules.IsReservedDeviceName(result) ? "_" + result : result;
    }
}
