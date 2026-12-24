using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace InstantEdit.Studio.Services.Stash;

/// <summary>What a texture's name says it holds of the maps the game has no slot for.</summary>
internal enum MapKind { None, Opacity, Alpha, Roughness, Metallic, Occlusion, Packed }

/// <summary>Which channel (0 red, 1 green, 2 blue) of a packed map holds what; -1 for none.</summary>
internal sealed record PackedChannels(int Roughness, int Metallic, int Occlusion);

/// <summary>
/// Reads another game's roughness, metallic, occlusion and opacity maps from their file names. The words are split on
/// capitals too ("BodyRoughness"), and a map word run together with another ("ambientocclusion") is split off it. The last
/// map word decides, so an item's name ("Metal_Belt_AO") doesn't (see <see cref="KindOf"/>).
/// </summary>
internal static partial class MapNames
{
    private static readonly HashSet<string> OpacityWords   = new(StringComparer.Ordinal) { "opacity", "transparency" };
    private static readonly HashSet<string> GlossWords     = new(StringComparer.Ordinal) { "gloss", "glossiness", "smooth", "smoothness" };
    private static readonly HashSet<string> RoughnessWords = new(StringComparer.Ordinal) { "rough", "roughness" };
    private static readonly HashSet<string> MetallicWords  = new(StringComparer.Ordinal) { "metallic", "metalness" };
    private static readonly HashSet<string> OcclusionWords = new(StringComparer.Ordinal) { "ao", "occlusion" };

    /// <summary>Words that only name what a map is for as the last word: "Belt_Metal" is a map, "Metal_Belt" a belt.</summary>
    private const string MetalWord = "metal";

    /// <summary>Words said after a map's own that change nothing about it.</summary>
    private static readonly HashSet<string> Trailing = new(StringComparer.Ordinal)
        { "map", "maps", "tex", "texture", "opengl", "directx", "mixed", "l", "r", "left", "right" };

    /// <summary>Before an opacity word they make one file of both: Substance's "Body_AlbedoTransparency" is a diffuse.</summary>
    private static readonly HashSet<string> ColourWords = new(StringComparer.Ordinal) { "albedo", "diffuse", "basecolor", "basecolour", "color", "colour" };

    /// <summary>A name that ends in one of these is that, whatever stands before it ("Metal_Belt_BaseColor").</summary>
    private static readonly HashSet<string> OtherRoles = new(StringComparer.Ordinal)
        { "color", "colour", "col", "diffuse", "albedo", "basecolor", "base", "d", "normal", "normals", "nrm", "n", "height", "emission", "emissive", "id" };

    /// <summary>Long map words found at the end of a word without a break before them.</summary>
    private static readonly string[] RunTogether =
        { "roughness", "metallic", "metalness", "glossiness", "smoothness", "occlusion", "opacity" };

    /// <summary>The packed layouts named by their letters: O(cclusion), R(oughness), M(etallic), in red, green and blue.</summary>
    private static readonly Dictionary<string, PackedChannels> Packs = new(StringComparer.Ordinal)
    {
        ["orm"]  = new(1, 2, 0),
        ["rma"]  = new(0, 1, 2),
        ["mra"]  = new(1, 0, 2),
        ["mrao"] = new(1, 0, 2),
    };

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex Capitals();

    [GeneratedRegex(@"^\d*k$")]
    private static partial Regex Size();

    [GeneratedRegex("metal(?:lic|ness)?(?:gloss|glossiness|smooth|smoothness)$")]
    private static partial Regex MetalGloss();

    [GeneratedRegex("specular(?:gloss|glossiness|smooth|smoothness)$")]
    private static partial Regex SpecularGloss();

    [GeneratedRegex("(occlusion|ao)?(?:rough(?:ness)?metal(?:lic|ness)?|metal(?:lic|ness)?rough(?:ness)?)$")]
    private static partial Regex RoughMetal();

    /// <summary>A file's stem with a break before each word that starts with a capital ("BodyBaseColor" → "Body_Base_Color").</summary>
    public static string Spaced(string stem) => Capitals().Replace(stem, "_");

    /// <summary>
    /// What the file's name says it holds: its last word, capitals counting as breaks ("BodyRoughness"), else the last map word
    /// among the words split at anything else ("Body_Metallic_Red"), so an item's own name ("SmoothDress_Red") says nothing.
    /// </summary>
    public static MapKind KindOf(string file)
    {
        var (words, plain, joined) = Read(file);
        if (words.Count == 0 || OtherRoles.Contains(words[^1]) || words.Contains("mochie")   // Mochie's metallic maps have a layout of their own
            || SpecularGloss().IsMatch(joined)                                               // a specular colour, the smoothness in its alpha
            || OpacityWords.Contains(words[^1]) && words.Count > 1 && ColourWords.Contains(words[^2]))   // a diffuse with its opacity in alpha
            return MapKind.None;
        if (PackedIn(file) != null)
            return MapKind.Packed;
        if (MetalGloss().IsMatch(joined))
            return MapKind.Metallic;
        if (KindAt(words, words.Count - 1) is var kind and not MapKind.None)
            return kind;
        for (int i = plain.Count - 1; i >= 0; i--)
            if (KindAt(plain, i) is var earlier and not MapKind.None)
                return earlier;
        return MapKind.None;
    }

    private static MapKind KindAt(List<string> words, int i)
    {
        var word = words[i];
        // "Metallic_Smoothness" is Unity's metallic map, with the smoothness in its alpha.
        if (GlossWords.Contains(word) && i > 0 && MetallicWords.Contains(words[i - 1])) return MapKind.Metallic;
        if (RoughnessWords.Contains(word) || GlossWords.Contains(word)) return MapKind.Roughness;
        if (MetallicWords.Contains(word) || word == MetalWord && i == words.Count - 1) return MapKind.Metallic;
        if (OcclusionWords.Contains(word)) return MapKind.Occlusion;
        if (OpacityWords.Contains(word)) return MapKind.Opacity;
        return word == "alpha" ? MapKind.Alpha : MapKind.None;
    }

    /// <summary>
    /// <see cref="KindOf"/> for a file with nothing beside it to tell by: only a name that ends in a word that is nothing but a
    /// map's. "Body_Smooth" can be a smooth body, "CoatMetal" the coat's metal part.
    /// </summary>
    public static MapKind EndsAs(string file)
        => Read(file).Words is { Count: > 0 } words && words[^1] is not ("smooth" or "rough" or "gloss" or MetalWord)
           && (PackedIn(file) != null || KindAt(words, words.Count - 1) != MapKind.None)
            ? KindOf(file)
            : MapKind.None;

    /// <summary>Whether a word of a file's name (see <see cref="TexturePurposes.Words(string)"/>) names one of these maps.</summary>
    public static bool IsMapWord(string word)
        => word is "alpha" or MetalWord || OpacityWords.Contains(word) || RoughnessWords.Contains(word) || GlossWords.Contains(word)
        || MetallicWords.Contains(word) || OcclusionWords.Contains(word);

    /// <summary>Whether a roughness map holds gloss or smoothness instead, so it is turned around.</summary>
    public static bool IsGloss(string file)
    {
        static bool Tells(string word) => GlossWords.Contains(word) || RoughnessWords.Contains(word);
        var (words, plain, _) = Read(file);
        if (words.Count == 0 || PackedIn(file) != null)
            return false;
        return (Tells(words[^1]) ? words[^1] : plain.FindLast(Tells)) is { } last && GlossWords.Contains(last);
    }

    /// <summary>The channels of a packed map ("T_Body_ORM", glTF's "Body_metallicRoughness"), or null for any other.</summary>
    public static PackedChannels? PackedIn(string file)
    {
        var (words, _, joined) = Read(file);
        if (words.Count == 0)
            return null;
        if (Packs.TryGetValue(words[^1], out var named))
            return named;
        // glTF's layout, also written out as Unreal's: occlusion red, roughness green, metallic blue.
        if (RoughMetal().Match(joined) is { Success: true } together)
            return new PackedChannels(1, 2, together.Groups[1].Success ? 0 : -1);
        if (words.Count < 2 || !(words[^2] == "roughness" && words[^1] == "metallic" || words[^2] == "metallic" && words[^1] == "roughness"))
            return null;
        return new PackedChannels(1, 2, words.Count > 2 && OcclusionWords.Contains(words[^3]) ? 0 : -1);
    }

    /// <summary>
    /// A file's name in lower case, without what says nothing at its end (a size, a side, "map", "OpenGL"): its words with
    /// capitals as breaks, its words without, and the last of those whole.
    /// </summary>
    private static (List<string> Words, List<string> Plain, string Joined) Read(string file)
    {
        static List<string> Trimmed(List<string> words)
        {
            while (words.Count > 1 && (Trailing.Contains(words[^1]) || Size().IsMatch(words[^1])))
                words.RemoveAt(words.Count - 1);
            return words;
        }
        var stem = Path.GetFileNameWithoutExtension(file);
        var whole = Trimmed(TexturePurposes.Words(stem));
        var joined = whole.Count == 0 ? string.Empty : whole[^1];
        foreach (var ending in new[] { "maps", "map", "texture", "tex" })
            if (joined.Length > ending.Length && joined.EndsWith(ending, StringComparison.Ordinal))
            {
                joined = joined[..^ending.Length];
                break;
            }
        return (Trimmed(TexturePurposes.Words(Spaced(stem)).SelectMany(Parts).ToList()), Trimmed(whole.SelectMany(Parts).ToList()), joined);
    }

    private static IEnumerable<string> Parts(string word)
    {
        foreach (var map in RunTogether)
            if (word.Length > map.Length && word.EndsWith(map, StringComparison.Ordinal))
                return Parts(word[..^map.Length]).Append(map);
        return new[] { word };
    }
}
