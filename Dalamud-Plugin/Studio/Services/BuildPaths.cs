using System;
using System.Collections.Generic;
using System.IO;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services;

/// <summary>
/// The names of a build's variant files ("variants/…", "modelvariants/…"): one set for the whole
/// build, so variants of different items whose source files share a name each keep their own file.
/// </summary>
internal sealed class VariantFileNames
{
    private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A path in the mod, "folder/name.ext", that no other variant of this build has; "_2", "_3" and on are added when needed.</summary>
    public string Claim(string folder, string name, string extension)
    {
        var rel = $"{folder}/{name}{extension}";
        for (int n = 2; !_taken.Add(rel); n++)
            rel = $"{folder}/{name}_{n}{extension}";
        return rel;
    }
}

/// <summary>
/// Where a build writes each file in the mod folder, and which sources make it skip a file: <see cref="ModBuilder"/>
/// writes by these, and the build window's Files view (<see cref="BuildFilePlan"/>) predicts by them, so the
/// two can't drift. One per build. Dalamud-free.
/// </summary>
internal sealed class BuildPaths
{
    /// <summary>The folder in the mod each option's files are written under, by place.</summary>
    private readonly Dictionary<string, string> _folders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One folder per option, "Group/Option", made unique where two options would share one.</summary>
    public BuildPaths(IEnumerable<PackGroup> groups)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            foreach (var option in group.Options)
            {
                var folder = $"{Segment(group.Name)}/{Segment(option.Name)}";
                for (int n = 2; !taken.Add(folder); n++)
                    folder = $"{Segment(group.Name)}/{Segment(option.Name)} ({n})";
                _folders[PackPlace.Of(group.Id, option.Id)] = folder;
            }
        }

        // A combination's name joins those of all its options, which can be longer than a folder's may be.
        static string Segment(string name) => PathNormalizer.SafeSegment(name.Trim() is { Length: > MaxSegment } full ? full[..MaxSegment] : name);
    }

    /// <summary>The longest folder name a group or option gives.</summary>
    internal const int MaxSegment = 80;

    /// <summary>Every variant file of the build, across all items, so two never share one file.</summary>
    public VariantFileNames VariantFiles { get; } = new();

    /// <summary>A place the build knows, or the default files.</summary>
    public string Known(string? place) => !string.IsNullOrEmpty(place) && _folders.ContainsKey(place) ? place : PackPlace.Default;

    /// <summary>Where a file of a place is written in the mod folder: a default file at its game path, an option's under the option's folder.</summary>
    public string RelFor(string? place, string gamePath)
    {
        place = Known(place);
        return place.Length == 0 ? gamePath : $"{_folders[place]}/{gamePath}";
    }

    /// <summary>Whether a file a build copies or converts is not there: the build skips it.</summary>
    public static bool Missing(string? source) => !File.Exists(source);

    /// <summary>A mask made from the material's maps, which has no file of its own to look for.</summary>
    public static bool MadeMask(TextureSlot tex) => tex.UseMadeMask && tex.Type == TextureType.Mask;

    /// <summary>Whether a texture slot's own image is not there (a made mask has none): the build skips it.</summary>
    public static bool Missing(TextureSlot tex) => !MadeMask(tex) && Missing(tex.SourcePath);

    /// <summary>Whether an effect's file is not there: one read from the game comes as its bytes.</summary>
    public static bool Missing(string source, byte[]? content) => content == null && Missing(source);

    /// <summary>
    /// What a placeholder texture is made from, as its cached bytes are keyed: two placeholders with the same key
    /// are the same bytes, which a build writes once.
    /// </summary>
    public static string PlaceholderKey(TextureSlot tex)
        => TextureCache.KeyForGenerated(DummyTextureLibrary.Resolve(tex.Type, tex.DummyPreset), DummyTextureLibrary.Size,
            TextureCompressionInfo.ForPlaceholder(tex.Compression));
}
