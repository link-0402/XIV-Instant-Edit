using System;
using System.Collections.Generic;
using InstantEdit.Services.Materials;

namespace InstantEdit.Studio.Models;

/// <summary>
/// A user-defined material for a ported item: which shader it uses, and the
/// list of textures that belong to it.
/// </summary>
[Serializable]
public class MaterialSetup
{
    /// <summary>
    /// Stays the same through renames and reordering, so a mesh part of another item can be set to
    /// this material (see <see cref="SharedMaterialLink"/>). A copy pasted as a material of its own gets a new one.
    /// </summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Display name of the material.</summary>
    public string Name { get; set; } = "Material";

    /// <summary>Shader / material type used by this material.</summary>
    public ShaderType ShaderType { get; set; } = ShaderType.Character;

    /// <summary>Textures assigned to this material, in order.</summary>
    public List<TextureSlot> Textures { get; set; } = new();

    /// <summary>Build mode: where its .mtrl files (and its textures, unless put elsewhere) go in the mod — see <see cref="PackPlace"/>. Null goes with the item.</summary>
    public string? Option { get; set; }

    /// <summary>An option's own copy of a material the item has elsewhere (see <see cref="MaterialCopy.IntoPlace"/>): "Use the one underneath" takes it away.</summary>
    public bool IsOptionCopy { get; set; }

    /// <summary>
    /// For an option's copy: the place (see <see cref="PackPlace"/>) of the material it was copied from, or read from for one
    /// read back. A mod window clones the copy from that place's own .mtrl while its own place has none yet.
    /// </summary>
    public string? CopiedFrom { get; set; }

    /// <summary>
    /// Written with the Translucent flag: the normal's opacity blends instead of being cut off at the
    /// alpha cutoff, for parts that are mostly see-through. Never on skin or stockings (that crashes the game).
    /// </summary>
    public bool Translucent { get; set; }

    /// <summary>Written without the Hide backfaces flag, so faces seen from behind are drawn. Off keeps the template's flag.</summary>
    public bool ShowBackfaces { get; set; }

    /// <summary>
    /// Another mod or the game has this material: no .mtrl is written, the model still names it and its
    /// textures are written (body and skin mods).
    /// </summary>
    public bool Provided { get; set; }

    /// <summary>
    /// The bundled .mtrl the build starts from instead of the shader's usual one, set by a preset that
    /// has its own (Metal). Only read while the shader is still the preset's; empty for the usual one.
    /// A skin made from the game's own material has that one's game path here (see <see cref="GameTemplate"/>).
    /// </summary>
    public string Template { get; set; } = string.Empty;

    /// <summary>
    /// The game's .mtrl a skin is made from, null for none: the bundled one is for a body, and a face's or a Hrothgar's
    /// has another skin type.
    /// </summary>
    internal string? GameTemplate
        => ShaderType == ShaderType.Skin && Template.StartsWith("chara/", StringComparison.Ordinal) ? Template : null;

    /// <summary>The user's own .mtrl this material is replaced by (see <see cref="Services.MaterialFile"/>); empty for none.</summary>
    public string SourcePath { get; set; } = string.Empty;

    public bool ShouldSerializeSourcePath() => SourcePath.Length > 0;

    /// <summary>The mod's .mtrl this set-up was read from, by game path; empty for the builder's own.</summary>
    public string FromMod { get; set; } = string.Empty;

    /// <summary>The game's .mtrl this set-up was read from, for a mod that replaces only its textures (a recolor); empty otherwise.</summary>
    public string FromGame { get; set; } = string.Empty;

    /// <summary>The shader the mod's .mtrl was read with; null for the builder's own. An edit keeps the mod's material while the shader stays this.</summary>
    public ShaderType? ModShader { get; set; }

    /// <summary>The game path of each copy the reader folded into this set-up, by race code ("" for a material without races); empty for the builder's own.</summary>
    public Dictionary<string, string> ModPaths { get; set; } = new();

    /// <summary>For each copy in <see cref="ModPaths"/> made here from a material somewhere else (a renamed one), that material's game path, by the copy's.</summary>
    public Dictionary<string, string> Origins { get; set; } = new();

    public MaterialSetup Clone()
    {
        var copy = new MaterialSetup
        {
            Id          = Id,
            Name        = Name,
            ShaderType  = ShaderType,
            Option      = Option,
            IsOptionCopy = IsOptionCopy,
        CopiedFrom   = CopiedFrom,
            Translucent = Translucent,
            ShowBackfaces = ShowBackfaces,
            Provided    = Provided,
            Template    = Template,
            SourcePath  = SourcePath,
            FromMod     = FromMod,
            FromGame    = FromGame,
            ModShader   = ModShader,
            ModPaths    = new Dictionary<string, string>(ModPaths),
            Origins     = new Dictionary<string, string>(Origins),
        };
        foreach (var t in Textures)
            copy.Textures.Add(t.Clone());
        return copy;
    }

    /// <summary>
    /// Creates a new material from a preset, with its shader and texture slots
    /// pre-configured and named after the material (e.g. "mt_c0101e0164_top_d").
    /// </summary>
    public static MaterialSetup FromPreset(MaterialPreset preset, string name)
    {
        var material = new MaterialSetup
        {
            Name       = name,
            ShaderType = preset.Shader,
            Template   = preset.Template,
        };
        foreach (var type in preset.Textures)
        {
            var slot = new TextureSlot
            {
                Type        = type,
                Postfix     = MaterialNaming.DefaultPostfix(type),
                Compression = TextureCompression.Auto,
            };
            FillPlaceholder(slot, preset);
            material.Textures.Add(slot);
        }
        return material;
    }

    /// <summary>A gear material made new in the builder, set up from a model or matched to vanilla, starts Translucent and showing its backfaces.</summary>
    public static void NewGearDefaults(MaterialSetup material)
    {
        if (!Services.GameNormal.ReadsBlueAsOpacity(material.ShaderType))
            return;
        material.Translucent   = true;
        material.ShowBackfaces = true;
    }

    /// <summary>A new slot of a role the preset fills with a placeholder gets that placeholder.</summary>
    public static void FillPlaceholder(TextureSlot slot, MaterialPreset preset)
    {
        if (preset.Placeholders == null || !preset.Placeholders.TryGetValue(slot.Type, out var key))
            return;
        slot.UseWhiteDummy = true;
        slot.DummyPreset   = key;
    }
}

/// <summary>How a normal file's green is taken: read from it, kept as it is (OpenGL), or flipped (DirectX).</summary>
public enum NormalGreenMode { Auto, OpenGl, DirectX }

/// <summary>One texture assignment inside a material.</summary>
[Serializable]
public class TextureSlot
{
    /// <summary>What the texture is used for (diffuse, normal, …).</summary>
    public TextureType Type { get; set; } = TextureType.Diffuse;

    /// <summary>
    /// User-editable postfix appended to the material's name to form the texture
    /// name, e.g. material "mt_c0201e0025_top_b" + postfix "normal" →
    /// "mt_c0201e0025_top_b_normal". Combined with the item's material folder to
    /// form the game path.
    /// </summary>
    public string Postfix { get; set; } = string.Empty;

    /// <summary>
    /// Path to a local image file (png/jpeg/dds) that fills this texture slot.
    /// Converted to .tex when the mod is created.
    /// </summary>
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>
    /// The old BC7-or-nothing flag. Still saved and loaded so set-ups made before the format was a
    /// choice keep working; <see cref="CompressionMode"/> wins once one has been picked.
    /// </summary>
    public bool CompressBc7 { get; set; }

    /// <summary>The format picked for this slot, or null while it still follows <see cref="CompressBc7"/>.</summary>
    public TextureCompression? CompressionMode { get; set; }

    /// <summary>How this texture is written: what the build compresses it to, if anything.</summary>
    public TextureCompression Compression
    {
        get => CompressionMode ?? (CompressBc7 ? TextureCompression.Bc7 : TextureCompression.None);
        set
        {
            CompressionMode = value;
            CompressBc7     = value == TextureCompression.Bc7;   // keep the old flag readable
        }
    }

    /// <summary>
    /// When true, <see cref="SourcePath"/> points to a folder of image files
    /// instead of a single file. Each image becomes a variant of this texture
    /// slot, switched via a single-select group in the mod.
    /// </summary>
    public bool UseVariants { get; set; }

    /// <summary>
    /// The image files that become variants when <see cref="UseVariants"/> is set. Empty reads the
    /// images of the folder in <see cref="SourcePath"/> instead, as set-ups did before files could be
    /// picked — see <see cref="Services.TextureSources.VariantImages"/>.
    /// </summary>
    public List<string> VariantPaths { get; set; } = new();

    /// <summary>The option names of variants that share a file name, kept once given (see <see cref="PortSession.VariantKeys"/>).</summary>
    public List<VariantName> VariantNames { get; set; } = new();

    public bool ShouldSerializeVariantNames() => VariantNames.Count > 0;

    /// <summary>
    /// When true, this slot is filled with a placeholder texture instead of a local file (or
    /// variant folder) — a quick way to bind a slot without a source image of your own. Which
    /// placeholder depends on the texture role: a mask can use a white or a metal square; a normal
    /// map always uses a flat (no-bump) one, since white is the wrong "no bump" colour for one.
    /// Every placeholder is generated, 16 × 16. See the DummyTextureLibrary service for the
    /// available options per role.
    /// </summary>
    public bool UseWhiteDummy { get; set; }

    /// <summary>
    /// Which placeholder fills this slot when <see cref="UseWhiteDummy"/> is set. Empty selects
    /// the role's default (white, where the role offers it).
    /// </summary>
    public string DummyPreset { get; set; } = string.Empty;

    /// <summary>
    /// When true (normal slots), the texture is <see cref="SourcePath"/> — a base normal map — with
    /// the image at <see cref="AlphaSourcePath"/> written into its opacity: black where there is no
    /// hair (or cloth), white where there is. Hair reads it from the alpha, gear from the blue.
    /// See <see cref="Services.AlphaNormal"/> and <see cref="Services.GameNormal"/>.
    /// </summary>
    public bool UseAlphaOverlay { get; set; }

    /// <summary>The black-and-white alpha map put into the base normal's opacity when <see cref="UseAlphaOverlay"/> is set.</summary>
    public string AlphaSourcePath { get; set; } = string.Empty;

    /// <summary>
    /// When true (mask slots), the mask is made from another game's maps the way the game's own are
    /// laid out: <see cref="SourcePath"/> is the roughness (or gloss) map, or empty, and
    /// <see cref="MetallicSourcePath"/> and <see cref="OcclusionSourcePath"/> the other two. See <see cref="Services.GameMask"/>.
    /// </summary>
    public bool UseMadeMask { get; set; }

    /// <summary>The metallic map a made mask reads, or empty.</summary>
    public string MetallicSourcePath { get; set; } = string.Empty;

    /// <summary>The ambient occlusion map a made mask reads, or empty.</summary>
    public string OcclusionSourcePath { get; set; } = string.Empty;

    /// <summary>
    /// When true (gear normal slots), <see cref="SourcePath"/> is a diffuse texture and the normal is
    /// made from its shading, with its alpha as the opacity. See <see cref="Services.DiffuseNormal"/>.
    /// </summary>
    public bool UseDiffuseNormal { get; set; }

    /// <summary>How strong the bumps of a normal made from a diffuse are; 1 is the default.</summary>
    public float DiffuseNormalStrength { get; set; } = 1f;

    /// <summary>
    /// When true (hair mask slots), <see cref="SourcePath"/> is the hair's diffuse and the mask is made
    /// at its size. See <see cref="Services.HairMask"/>.
    /// </summary>
    public bool UseHairDiffuseMask { get; set; }

    /// <summary>
    /// The slot's own file, kept aside while <see cref="UseDiffuseNormal"/> or <see cref="UseHairDiffuseMask"/>
    /// has a diffuse in <see cref="SourcePath"/>, and put back when that is switched off.
    /// </summary>
    public string NormalSourcePath { get; set; } = string.Empty;

    /// <summary>
    /// When true (character.shpk diffuse slots), the build makes the material dyeable from this diffuse: its
    /// index map and colortable, and with <see cref="DyeableKeepShading"/> the mask's shading. See <see cref="Services.DyeableSetup"/>.
    /// </summary>
    public bool UseDyeable { get; set; }

    /// <summary>How the diffuse's colours are grouped into parts, from 0 (Loose) to 1 (Strict).</summary>
    public float DyeableGrouping { get; set; } = DyeableParts.DefaultSlider;

    /// <summary>Whether the mask keeps the diffuse's shading once its colours move into the colortable.</summary>
    public bool DyeableKeepShading { get; set; } = true;

    /// <summary>Black-and-white images whose white texels each become one dye part; the rest of the diffuse is split by colour.</summary>
    public List<DyeableMask> DyeableMasks { get; set; } = new();

    /// <summary>What was changed by hand in the parts (Edit parts), or null. Never changed in place, so copies share it.</summary>
    public DyeableEdits? DyeableEdits { get; set; }

    /// <summary>
    /// Which way the green of a normal file points. Auto reads it from the image (and its name when
    /// the image does not say); a DirectX normal has its green flipped, as the game's point up.
    /// See <see cref="Services.NormalGreen"/>.
    /// </summary>
    public NormalGreenMode GreenDirection { get; set; } = NormalGreenMode.Auto;

    /// <summary>
    /// When set, this slot writes no texture of its own: the material points at this game path,
    /// which another material (usually on another model, e.g. the same hair for a second race)
    /// already writes. Set when a material is pasted with "keep texture paths". The source fields
    /// above are kept, so the slot can be made separate again without re-picking files.
    /// </summary>
    public string SharedGamePath { get; set; } = string.Empty;

    public bool IsShared => !string.IsNullOrEmpty(SharedGamePath);

    /// <summary>
    /// The material a shared slot was pasted from (its <see cref="MaterialSetup.Id"/>), so
    /// <see cref="SharedGamePath"/> follows that material when it is renamed. Null for a slot shared some other way.
    /// </summary>
    public Guid? SharedFrom { get; set; }

    /// <summary>
    /// Studio: the game path this slot's own texture is written at, typed in by the user. Empty
    /// derives it from the material's path and <see cref="Postfix"/>.
    /// </summary>
    public string GamePath { get; set; } = string.Empty;

    /// <summary>Build mode: where the texture goes in the mod — see <see cref="PackPlace"/>. Null goes with its material.</summary>
    public string? Option { get; set; }

    /// <summary>Build mode: the group whose options a folder of variants becomes, one per image (matched by file name).</summary>
    public Guid? VariantGroup { get; set; }

    /// <summary>Build mode: options that write their own file at this slot's game path, one per place (see <see cref="TextureChange"/>).</summary>
    public List<TextureChange> Changes { get; set; } = new();

    public TextureSlot Clone() => new()
    {
        Option         = Option,
        VariantGroup   = VariantGroup,
        SharedGamePath = SharedGamePath,
        SharedFrom     = SharedFrom,
        GamePath       = GamePath,
        Type           = Type,
        Postfix        = Postfix,
        SourcePath     = SourcePath,
        CompressBc7     = CompressBc7,
        CompressionMode = CompressionMode,
        UseVariants    = UseVariants,
        VariantPaths   = new List<string>(VariantPaths),
        VariantNames   = VariantNames.Select(n => n.Clone()).ToList(),
        UseWhiteDummy  = UseWhiteDummy,
        DummyPreset    = DummyPreset,
        UseAlphaOverlay = UseAlphaOverlay,
        AlphaSourcePath = AlphaSourcePath,
        UseMadeMask         = UseMadeMask,
        MetallicSourcePath  = MetallicSourcePath,
        OcclusionSourcePath = OcclusionSourcePath,
        UseDiffuseNormal      = UseDiffuseNormal,
        DiffuseNormalStrength = DiffuseNormalStrength,
        UseHairDiffuseMask    = UseHairDiffuseMask,
        NormalSourcePath      = NormalSourcePath,
        UseDyeable            = UseDyeable,
        DyeableGrouping       = DyeableGrouping,
        DyeableKeepShading    = DyeableKeepShading,
        DyeableMasks          = DyeableMasks.Select(m => m.Clone()).ToList(),
        DyeableEdits          = DyeableEdits,
        GreenDirection        = GreenDirection,
        Changes               = Changes.Select(c => c.Clone()).ToList(),
    };

    /// <summary>
    /// The slot as an option's <paramref name="change"/> writes it: the change's file in its place, as the texture itself,
    /// not variants, a placeholder or a texture made from other images. Its compression and green direction stay.
    /// </summary>
    public TextureSlot WithChange(TextureChange change)
    {
        var changed = Clone();
        changed.Changes.Clear();
        changed.Option     = change.Place;
        changed.SourcePath = change.SourcePath;
        changed.UseVariants = changed.UseWhiteDummy = false;
        changed.UseAlphaOverlay = changed.UseMadeMask = changed.UseDiffuseNormal = changed.UseHairDiffuseMask = false;
        return changed;
    }
}

/// <summary>The name a variant file gave its option: it keeps it when another file of its slot goes.</summary>
[Serializable]
public class VariantName
{
    public string File { get; set; } = string.Empty;

    public string Key { get; set; } = string.Empty;

    public VariantName Clone() => new() { File = File, Key = Key };
}

/// <summary>
/// A texture slot changed in one option: while that option is on, its own file is written at the slot's game path
/// instead. The slot's material is not copied, so its shader settings stay shared with every option.
/// </summary>
[Serializable]
public class TextureChange
{
    /// <summary>The option, as a <see cref="PackPlace"/> ("" for the default files).</summary>
    public string Place { get; set; } = string.Empty;

    /// <summary>The local image the option writes.</summary>
    public string SourcePath { get; set; } = string.Empty;

    public TextureChange Clone() => new() { Place = Place, SourcePath = SourcePath };
}

/// <summary>A region mask of a dyeable diffuse slot: the image and the dye its part takes.</summary>
[Serializable]
public class DyeableMask
{
    public string Path { get; set; } = string.Empty;

    public DyeablePick Dye { get; set; }

    public DyeableMask Clone() => new() { Path = Path, Dye = Dye };
}
