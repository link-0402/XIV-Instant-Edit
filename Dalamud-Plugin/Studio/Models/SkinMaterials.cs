using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Models;

/// <summary>Whose skin material: the game's, or the one a body mod's models ask for.</summary>
public enum SkinKind { Vanilla, Bibo, Gen3 }

/// <summary>
/// The skin materials a face or a body can be given, made from the game's own. The game has only its own body material
/// (mt_c0201b0001_a); body mods bring theirs beside it, under another ending, with textures laid out for their models.
/// </summary>
internal static class SkinMaterials
{
    /// <summary>The skins a body can be given: Bibo+ and Gen3 are female, a male's _b is its body mod's. Only those a body mod has a material for.</summary>
    private static IReadOnlyList<SkinKind> BodyChoices(FeatureSubject body)
        => BiboModel(body.Race.RaceCode, body.Id) is { } model ? model.StartsWith("old_", StringComparison.Ordinal) ? [SkinKind.Vanilla, SkinKind.Bibo] : [SkinKind.Vanilla, SkinKind.Bibo, SkinKind.Gen3]
         : MaleMod(body.Race.RaceCode, body.Id) != null ? [SkinKind.Vanilla, SkinKind.Gen3]
         : [SkinKind.Vanilla];

    /// <summary>What Bibo+ calls a female body in its texture names, null for a body it has no material for. The old ones have no Gen3 material.</summary>
    private static string? BiboModel(string raceCode, int body) => (raceCode, body) switch
    {
        ("0201", 1)   => "mid",
        ("0201", 91)  => "old_mid",
        ("0401", 1)   => "high",
        ("1401", 1)   => "raen",
        ("1401", 91)  => "old_raen",
        ("1401", 101) => "xaela",
        ("1401", 191) => "old_xaela",
        ("1601", 1)   => "hroth",
        ("1801", 1)   => "viera",
        _             => null,
    };

    /// <summary>The body mod with a _b skin for a male body, null for a body none is known for.</summary>
    private static string? MaleMod(string raceCode, int body) => (raceCode, body) switch
    {
        ("0101", 1 or 91) or ("0301", 1) or ("1301", 1 or 91 or 101 or 191) or ("1701", 1) => "TBSE",
        ("0901" or "1501", 1) => "HrBody",
        _ => null,
    };

    /// <summary>The skins <paramref name="subject"/> can be given: a body its own, a face the game's, anything else none.</summary>
    public static IReadOnlyList<SkinKind> Choices(PortSubject subject) => subject.Kind switch
    {
        SubjectKind.Body when subject is FeatureSubject body => BodyChoices(body),
        SubjectKind.Face => [SkinKind.Vanilla],
        _                => [],
    };

    public static string Label(SkinKind skin, PortSubject subject) => skin switch
    {
        SkinKind.Bibo => "Bibo+",
        SkinKind.Gen3 => (subject is FeatureSubject body ? MaleMod(body.Race.RaceCode, body.Id) : null) ?? "Gen3",
        _             => "Vanilla",
    };

    /// <summary>The same feature, starting with <paramref name="skin"/> when it is added.</summary>
    public static FeatureSubject StartWith(FeatureSubject feature, SkinKind skin) => new(feature.Kind, feature.Race, feature.Id) { StartSkin = skin };

    private static readonly Regex ModSkin = new(@"^mt_c(\d{4})b(\d{4})_(bibo|b)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GameSkin = new(@"^mt_(c(\d{4})(?:f\d{4}_fac|b\d{4}))_a$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The texture path a skin material reads, by the material's name; null for any other material. The game's own (a face's
    /// or a body's _a) names its textures without "mt_" and "_a", in its own folder; a body mod's are as Bibo+'s, TBSE's or
    /// HrBody's own materials have them. The mask of a Hrothgar body is the first fur pattern's.
    /// </summary>
    public static string? TexturePath(PortSubject subject, MaterialSetup material, TextureType type)
    {
        var map = type switch { TextureType.Diffuse => "base", TextureType.Normal => "norm", TextureType.Mask => "mask", _ => null };
        if (map == null || subject is not FeatureSubject { Kind: SubjectKind.Body or SubjectKind.Face } feature)
            return null;
        if (GameSkin.Match(material.Name) is { Success: true } own)
        {
            bool furred = feature.Kind == SubjectKind.Body && type == TextureType.Mask && own.Groups[2].Value is "1501" or "1601";
            return $"{feature.TextureFolder}/{(furred ? "v01_" : "")}{own.Groups[1].Value.ToLowerInvariant()}_{map}.tex";
        }
        if (feature.Kind != SubjectKind.Body || ModSkin.Match(material.Name) is not { Success: true } name)
            return null;
        var (race, body) = (name.Groups[1].Value, name.Groups[2].Value);
        if (MaleMod(race, int.Parse(body)) != null && name.Groups[3].Value.Equals("b", StringComparison.OrdinalIgnoreCase))
        {
            var channel = type switch { TextureType.Diffuse => "d", TextureType.Normal => "n", _ => "s" };
            var fur = race == "1501" && type == TextureType.Mask ? "v01_" : "";
            return $"chara/human/c{race}/obj/body/b{body}/texture/{fur}c{race}b{body}_b_{channel}.tex";
        }
        if (BiboModel(race, int.Parse(body)) is not { } model)
            return null;
        bool hrothMask = model == "hroth" && type == TextureType.Mask;
        if (name.Groups[3].Value.Equals("bibo", StringComparison.OrdinalIgnoreCase))
        {
            if (type == TextureType.Mask && model is ("old_raen" or "old_xaela"))
                map = "multi";
            return $"chara/bibo_{model}_{map}{(hrothMask ? "_v01" : "")}.tex";
        }
        if (model.StartsWith("old_", StringComparison.Ordinal))
            return null;
        var gen3 = $"tfgen3{model}{(model == "viera" ? "" : "f")}_{map}";
        return $"chara/human/c{race}/obj/body/b{body}/texture/{(hrothMask ? "v01_" : "")}{gen3}.tex";
    }

    /// <summary>
    /// The set-up of a skin, with an empty slot per texture the material has, made from the first of the game's materials
    /// (<paramref name="game"/>): that one (a face's _a; an Au Ra face has a _b too), or a body mod's under its name.
    /// </summary>
    public static List<MaterialSetup> For(PortSubject subject, SkinKind skin, IReadOnlyList<(string GamePath, MtrlInfo Material)> game)
    {
        if (subject is not FeatureSubject feature || !Choices(subject).Contains(skin))
            return [];
        var ending = skin switch { SkinKind.Bibo => "bibo", SkinKind.Gen3 => "b", _ => null };
        return game.Take(1).Select(from => new MaterialSetup
        {
            Name       = ending == null ? Path.GetFileNameWithoutExtension(from.GamePath) : $"mt_c{feature.Race.RaceCode}{feature.IdDisplay}_{ending}",
            ShaderType = ShaderType.Skin,
            Template   = from.GamePath,
            Provided   = ending != null,   // the body mod has the material
            Textures   = MaterialPatcher.TextureTypes(from.Material)
                .Select(type => new TextureSlot { Type = type, Postfix = MaterialNaming.DefaultPostfix(type), Compression = TextureCompression.Auto }).ToList(),
        }).ToList();
    }
}
