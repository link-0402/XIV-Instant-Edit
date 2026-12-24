using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services.Stash;

/// <summary>
/// The maps of a texture set the game has no slot for, found beside the textures a material was given or
/// among those its stash material uses: another game's opacity, roughness (or gloss), metallic and occlusion
/// maps ("ASA_Opacity" beside "ASA_Base_color", as Substance Painter writes them; "Texture/Opacity/P1_Opacity"
/// a Unity material names), told by their names (see <see cref="MapNames"/>). A packed map ("Body_ORM") is each of the
/// maps it holds. They go into what the game reads instead: the
/// opacity into the normal's blue, the rest into a made mask (see <see cref="GameNormal"/>, <see cref="GameMask"/>).
/// </summary>
internal sealed record SetMaps(string? Opacity, string? Roughness, string? Metallic, string? Occlusion)
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".tga", ".dds" };

    public bool ForMask => Roughness != null || Metallic != null || Occlusion != null;

    /// <summary>
    /// The maps of the set the given textures belong to, by the words their names end in: the <paramref name="ownOpacity"/>
    /// the material itself says it is cut out by (see <see cref="FoundTextures.Opacity"/>), whatever its name, the stash's own
    /// mask and occlusion picks, then the files of their folder named for the same set (see
    /// <see cref="TexturePurposes.SetNames"/>), then the <paramref name="used"/> files in the order given (those the
    /// stash material uses elsewhere, see <see cref="FoundTextures.Used"/>). The first of each kind wins. A .tex is the
    /// game's own and is left out; so is the diffuse itself (a "Body_Alpha" diffuse is a variant, not an opacity map).
    /// </summary>
    public static SetMaps Find(IReadOnlyDictionary<TexturePurpose, string> textures, IEnumerable<string>? used = null, string? ownOpacity = null)
    {
        var diffuse = textures.GetValueOrDefault(TexturePurpose.Diffuse);
        var normal  = textures.GetValueOrDefault(TexturePurpose.Normal);
        string? opacity = null, roughness = null, metallic = null, occlusion = null;
        Dictionary<string, TexturePurpose>? purposes = null;
        void Take(string file)
        {
            if (!ImageExtensions.Contains(Path.GetExtension(file)) || TexturePurposes.IsPreview(file) || string.Equals(file, diffuse, StringComparison.OrdinalIgnoreCase))
                return;
            switch (MapNames.KindOf(file))
            {
                case MapKind.Metallic:  metallic  ??= file; break;
                case MapKind.Roughness: roughness ??= file; break;
                case MapKind.Occlusion: occlusion ??= file; break;
                case MapKind.Opacity:   opacity   ??= file; break;
                // The one opacity word that also names a diffuse's variant with an alpha of its own ("Body_Alpha" beside "Body").
                case MapKind.Alpha when !ListedAsDiffuse(file): opacity ??= file; break;
                case MapKind.Packed when MapNames.PackedIn(file) is { } holds:
                    if (holds.Roughness >= 0) roughness ??= file;
                    if (holds.Metallic >= 0)  metallic  ??= file;
                    if (holds.Occlusion >= 0) occlusion ??= file;
                    break;
            }
        }
        // A file not in the diffuse's folder isn't in purposes: it counts as no diffuse.
        bool ListedAsDiffuse(string file) => purposes != null && purposes.TryGetValue(file, out var listed) && listed == TexturePurpose.Diffuse;

        if (File.Exists(ownOpacity) && ImageExtensions.Contains(Path.GetExtension(ownOpacity)) && !string.Equals(ownOpacity, diffuse, StringComparison.OrdinalIgnoreCase))
            opacity = ownOpacity;
        foreach (var purpose in new[] { TexturePurpose.Mask, TexturePurpose.Occlusion })
            if (textures.TryGetValue(purpose, out var file) && File.Exists(file))
                Take(file);

        var anchor = new[] { diffuse, normal }.FirstOrDefault(f => f != null && File.Exists(f));
        if (anchor != null && Path.GetDirectoryName(anchor) is { } folder)
        {
            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(folder).Where(f => ImageExtensions.Contains(Path.GetExtension(f))).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                files = new List<string>();
            }
            var sets = TexturePurposes.SetNames(files.Append(anchor));
            purposes = TexturePurposes.FromFileNames(files);
            var set = sets.GetValueOrDefault(anchor);
            foreach (var file in files.Where(f => set != null && string.Equals(sets.GetValueOrDefault(f), set, StringComparison.OrdinalIgnoreCase))
                                      .Where(f => !string.Equals(f, diffuse, StringComparison.OrdinalIgnoreCase) && !string.Equals(f, normal, StringComparison.OrdinalIgnoreCase))
                                      .OrderBy(f => Path.GetFileName(f).Length))
                Take(file);
        }
        // Only the kinds still empty: a Unity outfit's Texture/Opacity folder, never over the set's own files.
        foreach (var file in (used ?? Enumerable.Empty<string>()).Where(f => File.Exists(f) && !string.Equals(f, diffuse, StringComparison.OrdinalIgnoreCase)
                                                                             && !string.Equals(f, normal, StringComparison.OrdinalIgnoreCase)))
            Take(file);
        return new SetMaps(opacity, roughness, metallic, occlusion);
    }

    /// <summary>
    /// Puts the maps into a fitted gear material (character.shpk) the way the game reads them: the opacity into
    /// its normal's blue (Translucent when it is mostly see-through; a flat normal is made to hold it when there is none), and a mask
    /// made from the others. A mask the stash gave from another game with nothing to make one from is left out: it would
    /// not read right. One made for the game stays unless there is a roughness or metallic map to make a better one from.
    /// A hair gets only the opacity, laid into its normal's alpha (into the normal made from its diffuse when the
    /// slot is still empty, see <see cref="MaterialFit.Fit"/>); its mask stays as it is.
    /// </summary>
    public void ApplyTo(MaterialSetup material)
    {
        var normal = material.Textures.FirstOrDefault(t => t.Type == TextureType.Normal);
        if (material.ShaderType == ShaderType.Hair)
        {
            if (Opacity != null && normal is { UseVariants: false } && !TextureSources.IsTex(normal.SourcePath))
            {
                normal.UseAlphaOverlay = true;
                normal.AlphaSourcePath = Opacity;
            }
            return;
        }
        if (material.ShaderType != ShaderType.Character)
            return;

        if (Opacity != null && normal is { UseVariants: false } && !TextureSources.IsTex(normal.SourcePath))
        {
            normal.AlphaSourcePath = Opacity;
            if (normal.UseWhiteDummy || string.IsNullOrWhiteSpace(normal.SourcePath))
            {
                var diffuse = material.Textures.FirstOrDefault(t => t.Type == TextureType.Diffuse)?.SourcePath;
                normal.SourcePath            = File.Exists(diffuse) ? diffuse : Opacity;
                normal.UseDiffuseNormal      = true;
                normal.DiffuseNormalStrength = 0f;   // no bumps: only the opacity
                normal.UseWhiteDummy         = false;
            }
            else
                normal.UseAlphaOverlay = true;
            material.Translucent = material.Translucent || GameNormal.MostlySheer(Opacity);
        }

        var mask = material.Textures.FirstOrDefault(t => t.Type == TextureType.Mask);
        if (mask == null)
            return;
        bool made = TextureSources.IsTex(mask.SourcePath);
        if (ForMask && !(made && Roughness == null && Metallic == null))
        {
            mask.UseMadeMask         = true;
            mask.UseWhiteDummy       = false;
            mask.UseVariants         = false;
            mask.SourcePath          = Roughness ?? string.Empty;
            mask.MetallicSourcePath  = Metallic ?? string.Empty;
            mask.OcclusionSourcePath = Occlusion ?? string.Empty;
        }
        else if (!mask.UseWhiteDummy && !made)
        {
            mask.SourcePath    = string.Empty;
            mask.UseWhiteDummy = true;
        }
    }
}
