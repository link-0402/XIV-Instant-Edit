using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using InstantEdit.Studio.Services.Unity;

namespace InstantEdit.Studio.Services.Stash;

/// <summary>
/// A Unity material as the stash lists it: its textures by purpose, and what its values say that no texture does. A material
/// without a main texture is one plain colour (a chain, a gem), and lilToon's alpha mask cuts a material out whatever the
/// file is named.
/// </summary>
internal static class UnityLook
{
    /// <summary>lilToon's opaque shaders, plain and with an outline: they never read the alpha mask.</summary>
    private static readonly HashSet<string> OpaqueShaders = new(StringComparer.OrdinalIgnoreCase)
        { "df12117ecd77c31469c224178886498e", "efa77a80ca0344749b4f19fdd5891cbe" };

    /// <summary>In a property's name, they say it is no main texture, whatever its file is named (lilToon's _MatCapBumpMap).</summary>
    private static readonly string[] NoColour = { "bump", "normal", "mask", "matcap" };

    /// <summary>The greys a modelling program gives a material nobody coloured (0.8, 0.8 for the screen, 0.5): they say as little as white.</summary>
    private static readonly HashSet<string> DefaultGreys = new(StringComparer.Ordinal) { "#CCCCCC", "#E7E7E7", "#808080" };

    /// <summary>
    /// The material with the files <paramref name="fileOf"/> gives its textures' GUIDs (null for one not at hand), or null
    /// when it has neither a texture with a purpose nor a colour that says something.
    /// </summary>
    public static StashMaterial? Listed(UnityMaterial material, Func<string, string?> fileOf)
    {
        var listed = new StashMaterial { Name = material.Name };
        foreach (var (property, texture) in material.Textures)
            if (TexturePurposes.FromUnityProperty(property) is { } purpose && fileOf(texture) is { } file)
                listed.Textures.TryAdd(purpose, file);

        // A main texture that isn't at hand is still one: the colour only tints it. So is one a shader we don't know has under a
        // name of its own, as its file name tells. A variant's file leaves out what its parent says, a texture too.
        if (!material.IsVariant && !material.Textures.Any(t => TexturePurposes.FromUnityProperty(t.Key) switch
            {
                TexturePurpose.Diffuse => true,
                null                   => !NoColour.Any(w => t.Key.Contains(w, StringComparison.OrdinalIgnoreCase)) && fileOf(t.Value) is { } file && TexturePurposes.FromFileName(file) == TexturePurpose.Diffuse,
                _                      => false,   // a normal can be named "base.png"
            }))
        {
            var color = material.Colors.TryGetValue("_Color", out var tint) || material.Colors.TryGetValue("_BaseColor", out tint) ? tint : Vector3.One;
            bool white = color.X >= 0.98f && color.Y >= 0.98f && color.Z >= 0.98f;
            listed.Metal = material.Floats.GetValueOrDefault("_Metallic") >= 0.5f;
            listed.Color = white ? listed.Metal ? MetalColor(material.Name) : null
                         : listed.Metal || !DefaultGreys.Contains(Hex(color)) ? Hex(color) : null;
        }
        if (CutOutBy(material) is { } mask)
            listed.Opacity = fileOf(mask);
        return listed.Textures.Count > 0 || listed.Color != null ? listed : null;
    }

    /// <summary>
    /// The texture lilToon's alpha mask cuts the material out by: switched on (1 replaces the alpha, 2 multiplies it) and
    /// read as it is. With a scale or an offset the map alone would hide parts that show.
    /// </summary>
    private static string? CutOutBy(UnityMaterial material)
        => material.Floats.GetValueOrDefault("_AlphaMaskMode") is 1f or 2f && !OpaqueShaders.Contains(material.Shader)
        && Math.Abs(material.Floats.GetValueOrDefault("_AlphaMaskScale", 1f) - 1f) < 0.01f && Math.Abs(material.Floats.GetValueOrDefault("_AlphaMaskValue")) < 0.01f
            ? material.Textures.GetValueOrDefault("_AlphaMask")
            : null;

    /// <summary>The colour of a metal its material leaves white, its look coming from a matcap: what its name says, else silver.</summary>
    private static string MetalColor(string name)
    {
        var words = TexturePurposes.Words(MapNames.Spaced(name));
        return words.Contains("gold")   ? words.Contains("rose") ? "#F7CDBE" : "#FFDF94"
             : words.Contains("copper") ? "#F4BAA0"
             : words.Contains("brass")  ? "#F3E1A5"
             : words.Contains("bronze") ? "#E4C29D"
             : "#FBFAF4";
    }

    private static string Hex(Vector3 color)
    {
        static int Byte(float c) => (int)MathF.Round(Math.Clamp(c, 0f, 1f) * 255f);
        return $"#{Byte(color.X):X2}{Byte(color.Y):X2}{Byte(color.Z):X2}";
    }
}
