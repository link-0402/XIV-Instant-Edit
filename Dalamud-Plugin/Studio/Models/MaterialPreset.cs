using System;
using System.Collections.Generic;
using System.Linq;

namespace InstantEdit.Studio.Models;

/// <summary>
/// A pre-made material type: a shader pack plus the texture slots that are
/// pre-configured when the preset is applied, mirroring the texture sets the
/// game uses for each shader pack. <paramref name="Template"/> names a bundled .mtrl other than the
/// shader's usual one (see MaterialPresetLibrary); <paramref name="Placeholders"/> fills those slots with
/// a placeholder, by its DummyTextureLibrary key (empty for the role's default).
/// </summary>
public sealed record MaterialPreset(string Name, ShaderType Shader, IReadOnlyList<TextureType> Textures,
    string Template = "", IReadOnlyDictionary<TextureType, string>? Placeholders = null);

/// <summary>Static list of pre-made material presets.</summary>
public static class MaterialPresets
{
    /// <remarks>
    /// Texture sets follow the TexTools preset materials bundled under Resources/MaterialPresets
    /// (each preset's .mtrl lists exactly these textures). Since 7.0 the specular map is folded
    /// into the mask everywhere except the legacy shader's "Diffuse + Specular" layout.
    /// Matcap is characterreflection.shpk with the matcap image in its catchlight sampler; left
    /// empty, that slot reads the MatCap Library mod's shared texture (see MaterialPatcher).
    /// Metal is the Gear material with every colour row a gold metal (read off a piercing mod's material,
    /// roughness 0.2 as the material editor's Metal preset) and placeholders in every slot, so it shines without textures of its own.
    /// </remarks>
    public static readonly IReadOnlyList<MaterialPreset> All = new List<MaterialPreset>
    {
        new("Gear",                                ShaderType.Character,       new[] { TextureType.Normal, TextureType.Mask, TextureType.Index }),
        new("Gear with Diffuse",                   ShaderType.Character,       new[] { TextureType.Diffuse, TextureType.Normal, TextureType.Mask, TextureType.Index }),
        new("Gear Legacy (Diffuse + Mask)",        ShaderType.CharacterLegacy, new[] { TextureType.Diffuse, TextureType.Normal, TextureType.Mask, TextureType.Index }),
        new("Gear Legacy (Diffuse + Specular)",    ShaderType.CharacterLegacy, new[] { TextureType.Diffuse, TextureType.Normal, TextureType.Specular, TextureType.Index }),
        new("Glass",                               ShaderType.CharacterGlass,  new[] { TextureType.Normal, TextureType.Mask, TextureType.Index }),
        new("Scroll",                              ShaderType.CharacterScroll, new[] { TextureType.Normal, TextureType.Mask, TextureType.Index }),
        new("Skin",                                ShaderType.Skin,            new[] { TextureType.Diffuse, TextureType.Normal, TextureType.Mask }),
        new("Hair",                                ShaderType.Hair,            new[] { TextureType.Normal, TextureType.Mask }),
        new("Iris",                                ShaderType.Iris,            new[] { TextureType.Diffuse, TextureType.Normal, TextureType.Mask }),
        new("Face Tattoo",                         ShaderType.CharacterTattoo, new[] { TextureType.Normal }),
        new("Matcap",                              ShaderType.CharacterReflection, new[] { TextureType.Normal, TextureType.Mask, TextureType.Reflection }),
        new("Metal",                               ShaderType.Character,       new[] { TextureType.Normal, TextureType.Mask, TextureType.Index },
            MetalTemplate, new Dictionary<TextureType, string>
            {
                [TextureType.Normal] = string.Empty,
                [TextureType.Mask]   = Services.DummyTextureLibrary.MetalKey,
                [TextureType.Index]  = string.Empty,
            }),
    };

    /// <summary>The Metal preset's bundled material, in the character.shpk preset folder.</summary>
    public const string MetalTemplate = "Metal.mtrl";

    /// <summary>The same with white rows, so the metal takes the diffuse's colour (the shader tints metal by it).</summary>
    public const string WhiteMetalTemplate = "Metal - White.mtrl";

    /// <summary>Preset names in list order, for ImGui combo boxes.</summary>
    public static readonly string[] Names = All.Select(p => p.Name).ToArray();

    /// <summary>Index of the preset that suits the subject (hair → Hair, face → Skin, tails and ears → their vanilla shader), or -1.</summary>
    internal static int SuggestedIndex(PortSubject subject, Services.GameDataService gameData)
    {
        ShaderType? shader = subject.Kind switch
        {
            SubjectKind.Hair => ShaderType.Hair,
            SubjectKind.Face => ShaderType.Skin,
            SubjectKind.Gear or SubjectKind.Weapon or SubjectKind.Minion or SubjectKind.Mount => ShaderType.Character,
            _ => subject.BaseRace is { } race
                ? gameData.ReadVanillaMaterialLayout(subject, race)?.FirstOrDefault()?.ShaderType
                : null,
        };
        for (int i = 0; shader != null && i < All.Count; i++)
            if (All[i].Shader == shader)
                return i;
        return -1;
    }
}
