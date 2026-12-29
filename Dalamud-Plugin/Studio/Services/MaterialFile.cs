using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services;

/// <summary>
/// A material replaced by a .mtrl file of the user's (<see cref="MaterialSetup.SourcePath"/>). One the mod or the game
/// already has is written as the file is; one made here starts from the file, with the set-up's own textures wired into it.
/// Dalamud-free.
/// </summary>
internal static class MaterialFile
{
    public static bool IsMaterial(string path) => Path.GetExtension(path).Equals(".mtrl", StringComparison.OrdinalIgnoreCase);

    /// <summary>The material in the file at <paramref name="path"/>, or null with why it can't be used.</summary>
    public static MtrlInfo? Read(string path, out string error)
    {
        error = string.Empty;
        try
        {
            if (!File.Exists(path))
            {
                error = "file not found";
                return null;
            }
            var bytes = File.ReadAllBytes(path);
            if (MtrlReader.LooksLikeMtrl(bytes))
                return MtrlReader.Read(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            // Said below: a file cut short or in use reads as no material.
        }
        error = "not a material the game can read";
        return null;
    }

    /// <summary>Whether the material's file is written as it is: the mod or the game has the material, and its slots describe that one, not the file.</summary>
    public static bool CopiedAsIs(MaterialSetup mat) => mat.SourcePath.Length > 0 && !MadeHere(mat);

    private static bool MadeHere(MaterialSetup mat) => mat.FromMod.Length == 0 && mat.FromGame.Length == 0;

    /// <summary>
    /// Sets <paramref name="mat"/> to the file at <paramref name="path"/>, read as <paramref name="info"/>. A material made here
    /// takes the file's shader and, for each role it has no texture of its own for, the texture the file points at.
    /// </summary>
    public static void Take(MaterialSetup mat, string path, MtrlInfo info)
    {
        var before = SlotsOf(mat);
        mat.SourcePath = path;
        if (!MadeHere(mat))
            return;

        mat.ShaderType    = ShaderInfo.FromShaderPack(info.ShaderPackageName) ?? mat.ShaderType;
        mat.Template      = string.Empty;
        mat.Translucent   = false;   // the file's own flags count
        mat.ShowBackfaces = false;
        mat.Textures.RemoveAll(slot => before.Contains(slot) || !HasOwnTexture(slot));
        foreach (var slot in mat.Textures)
            DyeableSetup.Disable(slot);   // the file has its colour table
        foreach (var (type, texture) in TexturesOf(info))
            if (!mat.Textures.Exists(slot => slot.Type == type))
                mat.Textures.Add(new TextureSlot { Type = type, Postfix = MaterialNaming.DefaultPostfix(type), SharedGamePath = texture });
    }

    /// <summary>Takes the file away again. The slots of a material made here that pointed at its textures stay, empty.</summary>
    public static void Clear(MaterialSetup mat)
    {
        foreach (var slot in SlotsOf(mat))
            slot.SharedGamePath = string.Empty;
        mat.SourcePath = string.Empty;
    }

    /// <summary>The slots of a material made here that point at its file's own textures; none once the file is gone.</summary>
    public static List<TextureSlot> SlotsOf(MaterialSetup mat)
        => mat.SourcePath.Length > 0 && MadeHere(mat) && Read(mat.SourcePath, out _) is { } info ? SlotsOf(mat, info) : [];

    /// <summary>The slots of <paramref name="mat"/> that point at the textures of its file, read as <paramref name="info"/>.</summary>
    public static List<TextureSlot> SlotsOf(MaterialSetup mat, MtrlInfo info)
    {
        var textures = TexturesOf(info);
        return mat.Textures.Where(slot => slot.SharedFrom == null && textures.TryGetValue(slot.Type, out var path) && slot.SharedGamePath == path).ToList();
    }

    /// <summary>The texture of each role the file has once. One with two of a role keeps both as they are: a slot would point them at one texture.</summary>
    private static Dictionary<TextureType, string> TexturesOf(MtrlInfo info)
        => Enumerable.Range(0, info.TextureOffsets.Length)
            .Where(i => info.TextureOffsets[i].Path.Length > 0)
            .GroupBy(i => MaterialPatcher.TypeOf(info, i))
            .Where(role => role.Key != null && role.Count() == 1)
            .ToDictionary(role => role.Key!.Value, role => info.TextureOffsets[role.First()].Path);

    /// <summary>Whether the user set the slot up: its file, its variants or an option's, the maps of a made mask, or a texture of another material.</summary>
    private static bool HasOwnTexture(TextureSlot slot)
        => slot.IsShared || slot.Changes.Count > 0
           || !slot.UseWhiteDummy && (slot.SourcePath.Length > 0 || slot.UseVariants && slot.VariantPaths.Count > 0
                                      || slot.UseMadeMask && slot.MetallicSourcePath.Length + slot.OcclusionSourcePath.Length > 0);
}
