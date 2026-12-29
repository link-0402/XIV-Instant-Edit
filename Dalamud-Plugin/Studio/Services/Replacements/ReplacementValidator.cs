using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Studio.Services;

/// <summary>
/// Checks the resources being replaced or added for what keeps them out of the mod: a missing
/// source file, a file that cannot stand in for what it replaces, an option that is gone, two
/// replacements for the same file, and the size of images (the same rules Build mode's texture
/// slots get).
/// </summary>
internal static class ReplacementValidator
{
    public static List<PortIssue> Validate(ModSession session, ImageFileCache images)
    {
        var issues = new List<PortIssue>();
        var project = session.Project;
        if (project == null)
            return issues;

        var meta = project.Meta;
        var seen = new HashSet<(string Option, string Path)>();

        foreach (var replacement in project.Sidecar.Replacements)
        {
            var option = OptionRef.Parse(replacement.Option);
            var path = PathNormalizer.GamePath(replacement.GamePath);
            var target = session.Graph.Find(path, option)?.Target ?? Target.ForResource(string.Empty, path, replacement.Option);
            var who = Path.GetFileName(path);

            if (!PathNormalizer.LooksLikeGamePath(path))
            {
                issues.Add(new(Severity.Error, target, $"{replacement.GamePath}: not a valid game path, so the game will not load it."));
                continue;
            }

            if (!meta.OptionExists(option))
            {
                issues.Add(new(Severity.Error, target, $"{who}: its target option is no longer in the mod — pick another, or remove it."));
                continue;
            }

            if (!seen.Add((option.Serialize().ToLowerInvariant(), path)))
                issues.Add(new(Severity.Warning, target, $"{who}: replaced twice in {meta.OptionLabel(option)} — only one will be written."));

            if (MadeWithoutFile(replacement))
                continue;

            if (replacement.Authored is { } material)
            {
                ValidateDyeableMasks(replacement, target, who, issues);
                ValidateAuthored(replacement, material, path, target, who, images, issues);
                continue;
            }

            if (replacement.ReassignsMaterials)
            {
                ValidateReassigned(session, replacement, path, option, target, who, issues);
                if (string.IsNullOrWhiteSpace(replacement.SourcePath))
                    continue;
            }

            if (!string.IsNullOrWhiteSpace(replacement.GameSource))
                continue;   // a copy of a game file: nothing of the user's to check

            var source = replacement.SourcePath;
            if (string.IsNullOrWhiteSpace(source))
            {
                issues.Add(new(Severity.Warning, target, $"{who}: no file set — skipped."));
                continue;
            }
            if (!File.Exists(source))
            {
                issues.Add(new(Severity.Error, target, $"{who}: {Path.GetFileName(source)} no longer exists."));
                continue;
            }
            if (!ResourceKinds.Accepts(path, source))
            {
                issues.Add(new(Severity.Error, target, $"{who}: a {Path.GetExtension(source)} file cannot replace a {Path.GetExtension(path)} file."));
                continue;
            }
            if (IsInside(source, project.FolderPath))
                issues.Add(new(Severity.Info, target, $"{who}: file is already in the mod folder — it will be copied to its own location there."));

            if (!ResourceKinds.IsTexturePath(path))
                continue;

            var ext = Path.GetExtension(source).ToLowerInvariant();
            if (ext is ".tex" or ".atex")
            {
                if (!TexHeader.TryRead(source, out _))
                    issues.Add(new(Severity.Error, target, $"{who}: {Path.GetFileName(source)} is not a texture the game can read."));
                else if (TextureSources.SizeProblem(images.Read(source)) is { Length: > 0 } texSize)
                    issues.Add(new(Severity.Error, target, $"{who}: {texSize}"));
                continue;
            }

            var facts = images.Read(source);
            if (!facts.Ok)
            {
                issues.Add(new(Severity.Error, target, $"{who}: {Path.GetFileName(source)} could not be read as an image ({facts.Error})."));
                continue;
            }
            if (TextureSources.SizeProblem(facts) is { Length: > 0 } size)
                issues.Add(new(Severity.Error, target, $"{who}: {size}"));
            if (replacement.Compression == TextureCompression.None && facts.Pixels >= 1024 * 1024)
                issues.Add(new(Severity.Warning, target,
                    $"{who}: {facts.Size} uncompressed takes {ImageFacts.Mib(facts.UncompressedBytes)} of memory in game. A block format cuts that to a quarter."));
        }
        return issues;
    }

    /// <summary>
    /// What the update writes without a file of the user's (<see cref="ModWriter"/>): a removal, a dummy model, and a set-up
    /// texture that is a placeholder, a made mask, or a dyeable's index or mask. The rest is checked as a file.
    /// </summary>
    internal static bool MadeWithoutFile(Models.Project.ResourceReplacement replacement)
        => replacement.Removes
        || replacement.Generated is { Kind: Models.Project.GeneratedKind.DummyModel }
        || replacement.Generated is { Kind: Models.Project.GeneratedKind.Texture, Slot: { } slot } generated
           && (generated.Dyeable != null || slot.UseWhiteDummy || slot.UseMadeMask && slot.Type == TextureType.Mask);

    /// <summary>
    /// A model whose material slots are pointed elsewhere: only a model has slots, each name has to
    /// be a material, the slot has to exist, and what it names should be somewhere.
    /// </summary>
    private static void ValidateReassigned(ModSession session, Models.Project.ResourceReplacement replacement, string path, OptionRef option,
        Target target, string who, List<PortIssue> issues)
    {
        if (ResourceKinds.FromGamePath(path) != ResourceKind.Model)
        {
            issues.Add(new(Severity.Warning, target, $"{who}: only models have material slots — the reassignment is ignored."));
            return;
        }

        var model = session.Graph.Find(path, option);
        bool perMesh = replacement.MaterialNamesPerMesh;
        for (int slot = 0; slot < replacement.MaterialNames.Count; slot++)
        {
            var name = replacement.MaterialNames[slot];
            var label = perMesh ? $"mesh {slot}" : $"slot {slot + 1}";
            if (string.IsNullOrWhiteSpace(name))
                continue;
            if (!name.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new(Severity.Error, target, $"{who}: {label} uses {name}, which is not a material (.mtrl)."));
                continue;
            }
            if (model == null || model.MaterialSlots.Count == 0)
                continue;
            int count = perMesh ? model.MeshSlots.Count : model.MaterialSlots.Count;
            if (slot >= count)
            {
                issues.Add(new(Severity.Warning, target, perMesh
                    ? $"{who}: has {count} mesh(es), so mesh {slot} ({name}) is ignored."
                    : $"{who}: has {count} material slot(s), so slot {slot + 1} ({name}) is ignored."));
                continue;
            }

            var file = Path.GetFileName(name.Replace('\\', '/'));
            var loads = model.Children.Select(c => c.Node)
                .FirstOrDefault(n => n.Kind == ResourceKind.Material && string.Equals(n.FileName, file, StringComparison.OrdinalIgnoreCase));
            if (loads is { Origin: OriginKind.Missing })
                issues.Add(new(Severity.Warning, target, $"{who}: {label} uses {file}, which is not in the mod or the game — create it, or pick another."));
        }
    }

    /// <summary>A material made here: something to make it from, and an image (or a placeholder) for each slot.</summary>
    private static void ValidateAuthored(Models.Project.ResourceReplacement replacement, MaterialSetup material, string path,
        Target target, string who, ImageFileCache images, List<PortIssue> issues)
    {
        if (material.SourcePath.Length > 0)
        {
            if (!File.Exists(material.SourcePath))
                issues.Add(new(Severity.Error, target, $"{who}: {Path.GetFileName(material.SourcePath)} no longer exists."));
        }
        else if (!replacement.CloneGameMaterial && !replacement.CloneModMaterial
            && MaterialPresetLibrary.FindPresetPath(material.ShaderType, material.Textures.Select(t => t.Type).ToHashSet()) == null)
            issues.Add(new(Severity.Error, target,
                $"{who}: no bundled {ShaderInfo.DisplayName(material.ShaderType)} preset matches these texture slots."));

        if (material.Textures.Count == 0)
            issues.Add(new(Severity.Warning, target, $"{who}: has no texture slots — it will not be written."));

        foreach (var tex in material.Textures)
        {
            var slot = $"{who} / {TextureTypeInfo.DisplayName(tex.Type)}";
            if (tex.IsShared && MaterialPatcher.IsMatcapLibraryTexture(tex.SharedGamePath))
                issues.Add(new(Severity.Info, target,
                    $"{slot}: uses {tex.SharedGamePath} from the MatCap Library mod, which players must install. Pick an image to include your own instead."));
            if (tex.UseWhiteDummy || tex.IsShared)
                continue;
            if (!replacement.CloneGameMaterial && !replacement.CloneModMaterial && PortValidator.UsesMatcapLibrary(material, tex))
                issues.Add(new(Severity.Info, target, $"{slot}: {PortValidator.MatcapLibraryNote}"));
            else if (tex.UseVariants)
                issues.Add(new(Severity.Warning, target, $"{slot}: variant folders are not supported for materials created here — pick a single image."));
            else if (tex.UseMadeMask && tex.Type == TextureType.Mask)
            {
                if (GameMask.Maps(tex) is { Count: 0 })
                    issues.Add(new(Severity.Error, target, $"{slot}: no maps set to create the mask."));
                else if (GameMask.Maps(tex).FirstOrDefault(m => !File.Exists(m.Path)) is { Path: { } missing })
                    issues.Add(new(Severity.Error, target, $"{slot}: {Path.GetFileName(missing)} does not exist."));
            }
            else if (string.IsNullOrWhiteSpace(tex.SourcePath))
                issues.Add(new(Severity.Warning, target, $"{slot}: no image set — this slot will be left out."));
            else if (!File.Exists(tex.SourcePath))
                issues.Add(new(Severity.Error, target, $"{slot}: {Path.GetFileName(tex.SourcePath)} does not exist."));
            else if (!ResourceKinds.Accepts("x/x.tex", tex.SourcePath))
                issues.Add(new(Severity.Error, target, $"{slot}: {Path.GetFileName(tex.SourcePath)} is not an image."));
            else if (Path.GetExtension(tex.SourcePath).ToLowerInvariant() is not (".tex" or ".atex") && !images.Read(tex.SourcePath).Ok)
                issues.Add(new(Severity.Error, target, $"{slot}: {Path.GetFileName(tex.SourcePath)} could not be read as an image."));
            else if (TextureSources.SizeProblem(images.Read(tex.SourcePath)) is { Length: > 0 } size)
                issues.Add(new(Severity.Error, target, $"{slot}: {size}"));
            else if (tex.UseDiffuseNormal)
            {
                if (PortValidator.OpacityProblem(tex, images) is { } problem)
                    issues.Add(new(Severity.Error, target, $"{slot}: {problem}"));
            }
            else if (tex.UseAlphaOverlay && string.IsNullOrWhiteSpace(tex.AlphaSourcePath))
                issues.Add(new(Severity.Error, target, $"{slot}: no alpha map set."));
            else if (tex.UseAlphaOverlay && !File.Exists(tex.AlphaSourcePath))
                issues.Add(new(Severity.Error, target, $"{slot}: {Path.GetFileName(tex.AlphaSourcePath)} does not exist."));
        }
    }

    /// <summary>
    /// A material made dyeable: an error for each of its region masks whose file is missing. Only the material's recipe is
    /// checked; its index and mask are made from the same source.
    /// </summary>
    internal static void ValidateDyeableMasks(Models.Project.ResourceReplacement replacement, Target target, string who, List<PortIssue> issues)
    {
        foreach (var mask in replacement.Dyeable?.Masks ?? [])
            if (!File.Exists(mask.Path))
                issues.Add(new(Severity.Error, target, $"{who}: dyeable mask {Path.GetFileName(mask.Path)} does not exist."));
    }

    private static bool IsInside(string path, string folder)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
