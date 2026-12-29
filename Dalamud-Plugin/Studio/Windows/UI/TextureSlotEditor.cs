using System;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Services.Materials;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>
/// Edits one texture slot — where its image comes from (a file, a folder of variants, or a
/// placeholder), BC7, and its name. <see cref="DrawCompact"/> is the one-line version in the
/// model tree; <see cref="DrawFull"/> is the inspector card. Both edit the same slot through
/// the same rules, so they never disagree.
/// </summary>
internal sealed class TextureSlotEditor
{
    private enum SourceMode { File, Variants, Dummy, Dyeable, Alpha, Diffuse, Maps }

    private static readonly string[] SourceModeLabels = { "File", "Variants", "Dummy", "Dyeable", "Add alpha", "From diffuse", "From maps" };

    /// <summary>A source's name on a slot: a hair mask's made source takes nothing from the diffuse but its size, so it is Generated there.</summary>
    private static string ModeLabel(TextureSlot tex, SourceMode mode)
        => mode == SourceMode.Diffuse && tex.Type == TextureType.Mask ? "Generated" : SourceModeLabels[(int)mode];

    private const string ImageFilter = "Image files{.png,.jpg,.jpeg,.tga,.dds,.tex}";

    /// <summary>How often a found part count is checked again, for a diffuse or model saved again.</summary>
    private static readonly TimeSpan RecountEvery = TimeSpan.FromSeconds(3);

    private readonly ISetUpSession _session;
    private readonly TextureThumbnailCache _thumbnails;
    private readonly DyeablePartsPopup _parts;
    private int _partsFrame;   // the frame Edit parts was last drawn
    private (TextureSlot? Slot, float Value) _strengthDrag;

    // The part count of the dyeable diffuse on show, found off the draw thread, by its source's analysis key.
    private string _countKey = string.Empty;
    private Task<(int Parts, int FromMasks, string Error)>? _counting;
    private (int Parts, int FromMasks, string Error)? _counted;
    private readonly Stopwatch _sinceCounted = new();

    // Find masks under way, for the slot it was asked on, with whether the session still holds that slot.
    private (TextureSlot Slot, Task<IReadOnlyList<string>> Work, Func<TextureSlot, bool> Holds)? _findingMasks;

    /// <summary>Whether Find masks is still looking: the masks it finds go to the slot it was asked on.</summary>
    public bool FindingMasks => _findingMasks is { Work.IsCompleted: false };

    public TextureSlotEditor(ISetUpSession session, TextureThumbnailCache thumbnails)
    {
        _session    = session;
        _thumbnails = thumbnails;
        _parts      = new DyeablePartsPopup(session);
    }

    /// <summary>
    /// Lets go of Edit parts' textures once its slot is not drawn any more (undone, no longer picked, the window closed): it does so
    /// itself only while drawn. Called each frame after the inspector, and when the window closes.
    /// </summary>
    public void ReleaseUnusedParts()
    {
        if (_parts.Slot != null && _partsFrame != ImGui.GetFrameCount())
            _parts.Release();
    }

    private static SourceMode ModeOf(TextureSlot tex)
        => tex.UseWhiteDummy ? SourceMode.Dummy : tex.UseVariants ? SourceMode.Variants
         : tex is { UseDyeable: true, Type: TextureType.Diffuse } ? SourceMode.Dyeable : tex.UseAlphaOverlay ? SourceMode.Alpha
         : tex.UseDiffuseNormal || tex.UseHairDiffuseMask ? SourceMode.Diffuse : tex.UseMadeMask ? SourceMode.Maps : SourceMode.File;

    /// <summary>
    /// Puts the slot on <paramref name="mode"/>; Dyeable on a slot of <paramref name="mat"/> also gives the material an Index slot,
    /// and Variants starts with the image the slot shows.
    /// </summary>
    private static void SetMode(TextureSlot tex, SourceMode mode, MaterialSetup? mat = null)
    {
        var before = ModeOf(tex);
        // From diffuse puts a diffuse in SourcePath: the slot's own file waits aside until it is left.
        bool fromDiffuse = tex.UseDiffuseNormal || tex.UseHairDiffuseMask;
        if (mode == SourceMode.Diffuse && !fromDiffuse)
            (tex.NormalSourcePath, tex.SourcePath) = (tex.SourcePath, string.Empty);
        else if (mode != SourceMode.Diffuse && fromDiffuse)
            (tex.SourcePath, tex.NormalSourcePath) = (tex.NormalSourcePath, string.Empty);
        if (mode == SourceMode.Dyeable)
            DyeableSetup.PickVariantSource(tex);
        else if (mode == SourceMode.Variants && before is not (SourceMode.Variants or SourceMode.Dummy or SourceMode.Maps))
            TextureSources.StartVariants(tex);

        tex.UseVariants        = mode == SourceMode.Variants;
        tex.UseWhiteDummy      = mode == SourceMode.Dummy;
        tex.UseAlphaOverlay    = mode == SourceMode.Alpha;
        tex.UseDiffuseNormal   = mode == SourceMode.Diffuse && tex.Type != TextureType.Mask;
        tex.UseHairDiffuseMask = mode == SourceMode.Diffuse && tex.Type == TextureType.Mask;
        tex.UseMadeMask        = mode == SourceMode.Maps;
        if (mode == SourceMode.Dyeable && mat != null)
            DyeableSetup.Enable(mat, tex);
        else if (mode != SourceMode.Dyeable)
            DyeableSetup.Disable(tex);
    }

    /// <summary>
    /// Add alpha is offered on the normal slot of a hair or gear material, From diffuse on the normal
    /// slot of a gear material or a hair and the mask slot of a hair, From maps on the mask slot of a gear
    /// material, Dyeable on the diffuse of a gear material where the writers build it (<paramref name="builds"/>,
    /// see <see cref="DyeableSetup.OfferOf"/>); each is kept on a slot that already uses it.
    /// </summary>
    private static bool Offers(MaterialSetup? mat, TextureSlot tex, SourceMode mode, bool builds) => mode switch
    {
        SourceMode.Dyeable => DyeableSetup.OfferOf(mat, tex, builds) != DyeableOffer.Hidden,
        SourceMode.Alpha   => tex.UseAlphaOverlay || tex.Type == TextureType.Normal
                              && (mat?.ShaderType == ShaderType.Hair || GameNormal.ReadsBlueAsOpacity(mat?.ShaderType)),
        SourceMode.Diffuse => tex.UseDiffuseNormal || tex.UseHairDiffuseMask
                              || tex.Type == TextureType.Normal && mat?.ShaderType is ShaderType.Character or ShaderType.Hair
                              || tex.Type == TextureType.Mask && mat?.ShaderType == ShaderType.Hair,
        SourceMode.Maps    => tex.UseMadeMask || tex.Type == TextureType.Mask && mat?.ShaderType == ShaderType.Character,
        _                  => true,
    };

    /// <summary>Switching to From diffuse starts from the material's own diffuse (its first variant), when it has one; else none is set.</summary>
    private static void StartFromDiffuse(MaterialSetup mat, TextureSlot tex)
    {
        var diffuse = mat.Textures.FirstOrDefault(t => t.Type == TextureType.Diffuse && !t.UseWhiteDummy);
        var image = diffuse == null ? null
                  : diffuse.UseVariants ? TextureSources.VariantImages(diffuse).FirstOrDefault()
                  : diffuse.SourcePath;
        if (!string.IsNullOrWhiteSpace(image) && System.IO.File.Exists(image))
            tex.SourcePath = image;
    }

    private static string ModeTooltip(TextureSlot tex, SourceMode mode)
    {
        var options = DummyTextureLibrary.OptionsFor(tex.Type);
        return mode switch
        {
            SourceMode.File     => "A png, jpeg, tga or dds image (converted to .tex), or a .tex file used as is.",
            SourceMode.Variants => "Several images, each becoming an option in one Penumbra option group.",
            SourceMode.Dyeable  => "Makes the index and colour rows from this diffuse, so the item takes dyes.",
            SourceMode.Alpha    => "A normal map with an opacity map added.",
            SourceMode.Diffuse when tex.Type == TextureType.Mask => "A hair mask with the diffuse, lightened, as its alpha.",
            SourceMode.Diffuse  => "A normal map made from a diffuse texture's shading, for ports without a usable normal.",
            SourceMode.Maps     => "A mask made from another game's maps: roughness in green, ambient occlusion in red and blue.",
            _ => options.Count > 1
                ? "A placeholder texture. No source image needed."
                : $"A placeholder texture ({DummyTextureLibrary.Resolve(tex.Type, tex.DummyPreset).Label}). No source image needed.",
        };
    }

    /// <summary>
    /// The drop rule for a slot: one image sets File mode, unless the slot already takes variants.
    /// Several images, or folders (their images), are added to the slot's variants. A drop on the Index slot that
    /// <paramref name="mat"/>'s dyeable diffuse makes ends Make dyeable, as picking another source on its card does.
    /// </summary>
    public FileDropRule DropRule(TextureSlot tex, MaterialSetup? mat = null) => new(FileDrop.RejectForTextureSlot, paths =>
    {
        if (mat != null)
            DyeableSetup.ReleaseIndex(mat, tex);

        if (paths.Files.Count == 1 && paths.Folders.Count == 0 && ModeOf(tex) != SourceMode.Variants)
        {
            tex.SourcePath = paths.Files[0];
            SetMode(tex, ModeOf(tex) is SourceMode.Dyeable or SourceMode.Alpha or SourceMode.Diffuse or SourceMode.Maps ? ModeOf(tex) : SourceMode.File);
            _session.MarkDirty();
            _session.Notify($"{TextureTypeInfo.DisplayName(tex.Type)} ← {paths.Describe()}", Severity.Info);
            return;
        }

        SetMode(tex, SourceMode.Variants);
        int added = AddVariants(tex, paths.Folders.Concat(paths.Files).ToList());
        _session.Notify($"{TextureTypeInfo.DisplayName(tex.Type)}: added {added} variant image(s) ({tex.VariantPaths.Count} total).", Severity.Info);
    });

    /// <summary>Adds images to a slot's variants; in a modpack or an open mod's items each gets its option, removed before or not.</summary>
    private int AddVariants(TextureSlot tex, List<string> paths)
    {
        if (_session is PortSession pack)
            return pack.AddVariants(tex, paths);
        int added = TextureSources.AddVariantImages(tex, paths);
        _session.MarkDirty();
        return added;
    }

    /// <summary>The variant files as listed, each with its option's name where that isn't the file's own.</summary>
    private List<string> VariantNames(TextureSlot tex)
        => _session is PortSession pack ? pack.VariantNames(tex, tex.VariantPaths) : PortSession.VariantNames(tex.VariantPaths, tex.VariantNames);

    /// <summary>The variant files, one row each with a remove and a replace button, then a button that adds more (and takes drops).</summary>
    private bool DrawVariantList(TextureSlot tex)
    {
        bool edited = false;
        var drop = DropRule(tex);

        // A set-up from before files could be picked still reads its folder until files are added.
        if (tex.VariantPaths.Count == 0 && !string.IsNullOrWhiteSpace(tex.SourcePath))
        {
            ImGui.TextColored(Theme.Muted, $"folder {System.IO.Path.GetFileName(tex.SourcePath.TrimEnd('\\', '/'))}");
            Lu.Tooltip($"{tex.SourcePath}\n\nImages in this folder are used as variants. Adding files switches to a custom file list.");
        }
        else if (tex.VariantPaths.Count == 0)
        {
            Lu.Hint("No files yet. Add or drop images or a folder.");
        }

        int remove = -1;
        var names = VariantNames(tex);
        for (int i = 0; i < tex.VariantPaths.Count; i++)
        {
            var path = tex.VariantPaths[i];
            ImGui.PushID(i);
            if (Lu.IconButton("Remove", FontAwesomeIcon.Trash, "Remove this file", danger: true))
                remove = i;
            ImGui.SameLine();
            bool leftOut = false;
            if (_session is PortSession pack)
            {
                if (Lu.IconButton("Replace", FontAwesomeIcon.FolderOpen, "Replace this file"))
                    LocalWidgets.PickFile(ImageFilter, picked => pack.ReplaceVariant(tex, path, picked), path);
                ImGui.SameLine();
                leftOut = pack.IsLeftOut(tex, path);
                if (leftOut)
                {
                    if (Lu.IconButton("Restore", FontAwesomeIcon.Undo, "Left out of the mod. Click to add its option again."))
                        pack.BringBack(tex, path);
                    ImGui.SameLine();
                }
            }
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(!System.IO.File.Exists(path) ? Theme.Bad : leftOut ? Theme.Faint : Theme.Muted, names[i]);
            Lu.Tooltip(path);
            ImGui.PopID();
        }
        if (remove >= 0)
        {
            tex.VariantPaths.RemoveAt(remove);
            edited = true;
        }

        var startFrom = tex.VariantPaths.Count > 0 ? tex.VariantPaths[^1] : tex.SourcePath;
        LocalWidgets.PickMultipleFiles("AddTextureVariants", "Add files", "Image files{.png,.jpg,.jpeg,.tga,.dds,.tex}", picked => AddVariants(tex, picked), startFrom);
        Lu.Tooltip("You can also drop images or a folder here.");
        if (FileDrop.Target(drop.Reject, out var dropped))
            drop.OnDrop(dropped);
        return edited;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Compact (tree row)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Mode combo, then the path (or the placeholder choice), then BC7, filling the width that is
    /// left minus <paramref name="reserveRight"/>. Returns true when something was edited.
    /// </summary>
    public bool DrawCompact(TextureSlot tex, float reserveRight)
    {
        if (tex.IsShared)
        {
            ImGui.AlignTextToFramePadding();
            Lu.Icon(FontAwesomeIcon.Link, Theme.Accent);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Muted, $"shared · {System.IO.Path.GetFileName(tex.SharedGamePath)}");
            Lu.Tooltip($"Shares {tex.SharedGamePath} with the source material without writing a separate file.");
            ImGui.SameLine();
            Lu.AlignRight(ImGui.CalcTextSize("Separate").X + ImGui.GetStyle().FramePadding.X * 2 + reserveRight);
            if (ImGui.Button("Separate##unshare"))
            {
                tex.SharedGamePath = string.Empty;   // its own file again, from the source fields it kept
                _session.MarkDirty();
                return true;
            }
            Lu.Tooltip("Write a separate copy of this texture for this model.");
            return false;
        }

        bool edited = false;
        var mode = ModeOf(tex);

        // Only Edit mode's resources draw this, where nothing is built dyeable.
        var offered = Enum.GetValues<SourceMode>().Where(m => Offers(null, tex, m, builds: false)).ToArray();
        int modeIdx = Array.IndexOf(offered, mode);
        ImGui.SetNextItemWidth(Theme.S(86));
        if (Lu.Combo("##mode", ref modeIdx, offered.Select(m => ModeLabel(tex, m)).ToArray()))
        {
            mode = offered[modeIdx];
            SetMode(tex, mode);
            edited = true;
        }
        Lu.Tooltip(ModeTooltip(tex, mode));

        float formatW = Theme.S(78);
        float rightW = formatW + ImGui.GetStyle().ItemSpacing.X + reserveRight;

        ImGui.SameLine();
        if (mode == SourceMode.Dummy)
        {
            edited |= DrawDummyChoice(tex, compact: true, rightW);
        }
        else if (mode == SourceMode.Variants)
        {
            // One button: how many files there are; clicking adds more, and it takes drops.
            var images = tex.VariantPaths.Count;
            var label = images > 0 ? $"{images} image(s) · add more"
                      : !string.IsNullOrWhiteSpace(tex.SourcePath) ? $"folder {System.IO.Path.GetFileName(tex.SourcePath.TrimEnd('\\', '/'))} · add more"
                      : "add images, or drop them here";
            var drop = DropRule(tex);
            if (ImGui.Button($"{label}##addvariants", new Vector2(Math.Max(Theme.S(60), ImGui.GetContentRegionAvail().X - rightW), 0)))
            {
                LocalWidgets.Dialogs.OpenFileDialog("Variant images", "Image files{.png,.jpg,.jpeg,.tga,.dds,.tex}", (ok, picked) =>
                {
                    if (!ok || picked.Count == 0) return;
                    AddVariants(tex, picked);
                }, 64, string.Empty, false);
            }
            Lu.Tooltip("Each image becomes an option in one option group. Click to add images, "
                      + "or drop images or a folder here. Select the texture to remove files.");
            if (FileDrop.Target(drop.Reject, out var dropped))
                drop.OnDrop(dropped);
        }
        else if (mode == SourceMode.Alpha)
        {
            edited |= DrawAlphaPicker(tex, "src", "alpha map — or drop one here", rightW);
        }
        else if (mode == SourceMode.Maps)
        {
            var maps = GameMask.Maps(tex);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, maps.Count == 0 ? "no maps yet" : $"made from {string.Join(", ", maps.Select(m => m.Role))}");
            Lu.Tooltip(maps.Count == 0 ? "Select the texture to pick its maps." : GameMask.Describe(tex));
            ImGui.SameLine();
            float fill = ImGui.GetContentRegionAvail().X - rightW;
            if (fill > 0) ImGui.Dummy(new Vector2(fill, 0));
        }
        else
        {
            string src = tex.SourcePath;
            if (LocalWidgets.PathPicker("src", ref src, "image file — or drop one here", PathKind.File, ImageFilter,
                    picked => { tex.SourcePath = picked; _session.MarkDirty(); }, reserveRight: rightW, drop: DropRule(tex)))
            {
                tex.SourcePath = src;
                edited = true;
            }
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(formatW);
        edited |= DrawCompression(tex);
        return edited;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Full (inspector)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The inspector card for a texture. <paramref name="gamePath"/> is shown as where it is written
    /// (null leaves that to the caller); without <paramref name="variants"/> a slot takes one image or
    /// a placeholder only. <paramref name="dyeable"/> gives what the material is made dyeable from; without it (Edit mode's
    /// own materials, whose writers make nothing dyeable) Dyeable is not offered. <paramref name="findMasks"/> looks for the
    /// stash's part masks of a dyeable diffuse off the draw thread, and <paramref name="holdsSlot"/> tells whether the session
    /// still holds a slot once they are found; without both there is no Find masks. Returns true when something was edited.
    /// </summary>
    public bool DrawFull(MaterialSetup mat, TextureSlot tex, bool showThumbnail, string? gamePath, bool variants = true,
        Func<DyeableBuildSource?>? dyeable = null, Func<DyeableBuildSource, Task<IReadOnlyList<string>>>? findMasks = null,
        Func<TextureSlot, bool>? holdsSlot = null)
    {
        bool edited = false;
        TakeFoundMasks();

        if (showThumbnail)
        {
            _thumbnails.Draw(tex, Theme.S(128), mat.ShaderType == ShaderType.Hair);
            ImGui.Spacing();
        }

        int typeIdx = (int)tex.Type;
        if (Lu.LabeledCombo("Role", "##Type", ref typeIdx, TextureTypeInfo.Labels, "What the material uses this texture for."))
        {
            var newType = TextureTypeInfo.FromIndex(typeIdx);
            if (newType != tex.Type)
                DyeableSetup.ReleaseIndex(mat, tex);
            // Follow the type with the postfix while it is still the default.
            if (tex.Postfix == MaterialNaming.DefaultPostfix(tex.Type))
                tex.Postfix = MaterialNaming.DefaultPostfix(newType);
            tex.Type = newType;
            // These make one role each; any other role takes a file, From diffuse giving back the slot's own.
            var made = ModeOf(tex);
            if (made == SourceMode.Alpha && newType != TextureType.Normal
                || made == SourceMode.Diffuse && newType != (tex.UseHairDiffuseMask ? TextureType.Mask : TextureType.Normal)
                || made == SourceMode.Maps && newType != TextureType.Mask
                || tex.UseDyeable && newType != TextureType.Diffuse)
                SetMode(tex, SourceMode.File);
            edited = true;
        }

        if (tex.IsShared)
        {
            Lu.LabeledValue("Shared with", tex.SharedGamePath, "The texture this material points to.");
            ImGui.Spacing();
            Lu.HintWrapped("Pasted with \"keep texture paths\", so it shares the original material's texture.");
            ImGui.Spacing();
            if (Lu.IconTextButton(FontAwesomeIcon.Unlink, "Give it its own texture",
                    "Write a separate copy of this texture for this model."))
            {
                tex.SharedGamePath = string.Empty;   // its own file again, from the source fields it kept
                _session.MarkDirty();
                return true;
            }
            return edited;
        }

        string postfix = tex.Postfix;
        if (Lu.LabeledInput("Postfix", "##Postfix", ref postfix, 64, "postfix",
                $"Appended to the material's name to form the texture name: \"{MaterialNaming.ComposeTextureName(mat.Name, tex.Postfix)}\"."))
        {
            tex.Postfix = postfix;
            edited = true;
        }

        Lu.Label("Source");
        var mode = ModeOf(tex);
        bool builds = dyeable != null;
        // The Index slot of a dyeable material is made from its diffuse: picking another source ends Make dyeable.
        bool madeIndex = builds && DyeableSetup.MakesIndex(mat, tex);
        if (madeIndex)
        {
            ImGui.RadioButton("From diffuse##fullmode-dyeable-index", true);
            ImGui.SameLine();
        }
        for (int m = 0; m < SourceModeLabels.Length; m++)
        {
            if (!variants && (SourceMode)m == SourceMode.Variants && mode != SourceMode.Variants || !Offers(mat, tex, (SourceMode)m, builds))
                continue;
            if (m > 0) ImGui.SameLine();
            if (ImGui.RadioButton($"{ModeLabel(tex, (SourceMode)m)}##fullmode", !madeIndex && (int)mode == m))
            {
                DyeableSetup.ReleaseIndex(mat, tex);
                madeIndex = false;
                mode = (SourceMode)m;
                SetMode(tex, mode, mat);
                if (mode == SourceMode.Diffuse)
                    StartFromDiffuse(mat, tex);
                edited = true;
            }
            Lu.Tooltip(ModeTooltip(tex, (SourceMode)m));
        }

        if (madeIndex)
        {
            var parts = dyeable!() is { } source ? PartsOf(source) : null;
            ImGui.TextColored(Theme.Muted, parts is { Error: "" } found
                ? $"Made from the dyeable diffuse · {DyeablePopupModel.PartCount(found.Parts)}"
                : "Made from the dyeable diffuse");
        }
        else if (mode == SourceMode.Dummy)
        {
            Lu.Label("Placeholder");
            edited |= DrawDummyChoice(tex, compact: false, 0);
        }
        else if (mode == SourceMode.Variants)
        {
            Lu.Label("Files", "Each image becomes an option in one option group, named after the file.");
            edited |= DrawVariantList(tex);
        }
        else if (mode == SourceMode.Maps)
        {
            Lu.Label("Roughness", "Goes into the mask's green channel. Gloss and smoothness maps are inverted.");
            edited |= DrawMapPicker(tex.SourcePath, p => tex.SourcePath = p, "mapsrough");
            Lu.Label("Metallic", "Without a roughness map, metal is glossier. Metalness comes from the colour table.");
            edited |= DrawMapPicker(tex.MetallicSourcePath, p => tex.MetallicSourcePath = p, "mapsmetal");
            Lu.Label("Occlusion", "Goes into the mask's red and blue channels. Without one, they are white.");
            edited |= DrawMapPicker(tex.OcclusionSourcePath, p => tex.OcclusionSourcePath = p, "mapsao");
        }
        else
        {
            Lu.Label(mode switch { SourceMode.Alpha => "Base normal", SourceMode.Diffuse => "Diffuse", _ => "File" },
                mode switch
                {
                    SourceMode.Alpha when mat.ShaderType != ShaderType.Hair => "The normal map to add the opacity to.",
                    SourceMode.Alpha   => "The normal map the hair starts from.",
                    SourceMode.Diffuse when tex.Type == TextureType.Mask => "The diffuse whose size the mask is made at.",
                    SourceMode.Diffuse => "The diffuse whose shading becomes the bumps.",
                    _                  => null,
                });
            string src = tex.SourcePath;
            if (LocalWidgets.PathPicker("fullsrc", ref src, "png / jpeg / tga / dds / .tex file", PathKind.File, ImageFilter,
                    picked => { tex.SourcePath = picked; _session.MarkDirty(); }, drop: DropRule(tex)))
            {
                tex.SourcePath = src;
                edited = true;
            }

            if (mode == SourceMode.Alpha)
            {
                Lu.Label("Alpha", mat.ShaderType == ShaderType.Hair
                    ? "Black where there is no hair, white where there is. Written to the normal's alpha channel."
                    : "Black where see-through, white where solid. Written to the normal's blue channel.");
                edited |= DrawAlphaPicker(tex, "fullalpha", "png / jpeg / tga / dds / .tex file", 0);
            }
            else if (mode == SourceMode.File && tex.Type == TextureType.Normal && !TextureSources.IsTex(tex.SourcePath))   // a .tex is used as it is
            {
                edited |= DrawGreenDirection(tex);
                if (GameNormal.ReadsBlueAsOpacity(mat.ShaderType) && NormalGreen.Applies(tex) && System.IO.File.Exists(tex.SourcePath))
                {
                    Lu.Label("Blue", "Normals from other games are written fully opaque. Normals made for the game are kept.");
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextColored(Theme.Muted, GameNormal.PeekCarriesOpacity(tex.SourcePath) switch
                    {
                        true  => "kept (has opacity)",
                        false => "made solid",
                        null  => "checking",
                    });
                }
            }
            else if (mode == SourceMode.Diffuse && tex.UseDiffuseNormal)
            {
                if (mat.ShaderType == ShaderType.Hair)
                {
                    Lu.Label("Base normal", "Provides the normal's red, green and blue. Without it, the bumps are made from the diffuse.");
                    edited |= DrawMapPicker(tex.NormalSourcePath, p => tex.NormalSourcePath = p, "hairbasenormal");
                    Lu.Label("Alpha", "Black where there is no hair, white where there is. Without one, uses the diffuse's alpha.");
                    edited |= DrawAlphaPicker(tex, "fullalpha", "the diffuse's alpha", 0);
                }
                else
                {
                    Lu.Label("Alpha", "Black where see-through, white where solid. Without one, uses the diffuse's alpha.");
                    edited |= DrawAlphaPicker(tex, "fullalpha", "the diffuse's alpha", 0);
                }
                // A hair's base normal is taken as it is: no bumps to set the depth of.
                if (mat.ShaderType != ShaderType.Hair || string.IsNullOrWhiteSpace(tex.NormalSourcePath))
                {
                    Lu.Label("Strength", "How deep the bumps are. 0 is flat, 1 suits most Sims clothing.");
                    // Applied on release, so the normal is not remade on every step of a drag.
                    float strength = _strengthDrag.Slot == tex ? _strengthDrag.Value : tex.DiffuseNormalStrength;
                    ImGui.SetNextItemWidth(Theme.S(140));
                    ImGui.SliderFloat("##diffusestrength", ref strength, 0f, 3f, "%.2f");
                    _strengthDrag = ImGui.IsItemActive() ? (tex, strength) : (null, 0f);
                    if (ImGui.IsItemDeactivatedAfterEdit())
                    {
                        tex.DiffuseNormalStrength = MathF.Round(Math.Clamp(strength, 0f, 3f), 2);
                        edited = true;
                    }
                }
            }
            else if (mode == SourceMode.Diffuse && tex.UseHairDiffuseMask)
            {
                Lu.Label("Base mask", "Provides the mask's red, green and blue channels. Without it, they are made from the diffuse. New hair materials use the one set in Settings.");
                edited |= DrawMapPicker(tex.NormalSourcePath, p => tex.NormalSourcePath = p, "hairbasemask");
            }
            else if (mode == SourceMode.Dyeable)
            {
                edited |= DrawDyeableParts(tex, dyeable?.Invoke(), findMasks, holdsSlot);
            }
        }
        if (ReferenceEquals(_parts.Slot, tex))
        {
            _parts.Draw();
            _partsFrame = ImGui.GetFrameCount();
        }

        // The dyeable diffuse is not written, and the index made from it is uncompressed.
        if (madeIndex)
        {
            Lu.Label("Format", "Compression format used for this texture in the mod.");
            ImGui.TextColored(Theme.Muted, "None, one level");
        }
        else if (mode != SourceMode.Dyeable)
        {
            Lu.Label("Format", "Compression format used for this texture in the mod.");
            ImGui.SetNextItemWidth(Theme.S(140));
            edited |= DrawCompression(tex);
        }

        if (gamePath != null && mode != SourceMode.Dyeable)
        {
            ImGui.Spacing();
            Lu.LabeledValue("Game path", gamePath, "Where this texture is written in the mod.");
        }

        return edited;
    }

    /// <summary>
    /// A Dyeable diffuse's settings: which of its variants it is made from, the parts line with its Edit parts button, its part
    /// masks with their dyes, and what becomes of the diffuse. Returns true when something was edited.
    /// </summary>
    private bool DrawDyeableParts(TextureSlot tex, DyeableBuildSource? source, Func<DyeableBuildSource, Task<IReadOnlyList<string>>>? findMasks,
        Func<TextureSlot, bool>? holdsSlot)
    {
        bool edited = false;
        // The variants stay on the slot for going back to Variants; one of them is the diffuse, unless a file of its own was browsed.
        int at = DyeableSetup.VariantIndexOf(tex);
        if (tex.VariantPaths.Count > 1 && at >= 0)
        {
            Lu.Label("Made from");
            ImGui.SetNextItemWidth(Theme.S(220));
            if (Lu.Combo("##dyeable-made-from", ref at, VariantNames(tex).ToArray()) && at >= 0 && at < tex.VariantPaths.Count)
            {
                tex.SourcePath = tex.VariantPaths[at];
                edited = true;
            }
        }

        if (source != null)
        {
            Lu.Label("Parts");
            var parts = PartsOf(source);
            if (parts is { Error: not "" } failed)
                ImGui.TextColored(Theme.Warn, failed.Error);
            else
                ImGui.TextColored(Theme.Muted, parts is { } found
                    ? DyeablePopupModel.PartsLine(found.Parts, found.FromMasks, tex.DyeableKeepShading, tex.DyeableEdits != null)
                    : "Finding parts");
            ImGui.SameLine();
            if (ImGui.Button("Edit parts##dyeable-edit-parts"))
                _parts.Open(tex, source);
        }

        Lu.Label("Part masks");
        edited |= DrawPartMasks(tex, source, findMasks, holdsSlot);
        Lu.HintWrapped("Not written. Its colours go into the index and the colour rows.");
        return edited;
    }

    /// <summary>
    /// A row per part mask with its dye and Remove (a missing file shows "not found"), then Find masks while there are none
    /// and Add mask. Returns true when something was edited.
    /// </summary>
    private bool DrawPartMasks(TextureSlot tex, DyeableBuildSource? source, Func<DyeableBuildSource, Task<IReadOnlyList<string>>>? findMasks,
        Func<TextureSlot, bool>? holdsSlot)
    {
        bool edited = false;
        var rows = DyeablePopupModel.MaskRows(tex.DyeableMasks.Select(m => m.Path), System.IO.File.Exists);
        float nameWidth = rows.Count == 0 ? 0 : rows.Max(r => ImGui.CalcTextSize(r.Name).X);
        int remove = -1;
        for (int i = 0; i < rows.Count; i++)
        {
            var mask = tex.DyeableMasks[i];
            ImGui.PushID($"dyeable-mask-{i}");
            ImGui.AlignTextToFramePadding();
            if (rows[i].Found)
            {
                ImGui.TextColored(Theme.Text, rows[i].Name);
                Lu.Tooltip(mask.Path);
                ImGui.SameLine(0, 0);
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + nameWidth - ImGui.CalcTextSize(rows[i].Name).X + Theme.Gap);
                int pick = (int)mask.Dye;
                ImGui.SetNextItemWidth(Theme.S(90));
                if (Lu.Combo("##dye", ref pick, DyeablePopupModel.PickLabels) && pick >= 0 && pick < DyeablePopupModel.PickLabels.Length)
                {
                    mask.Dye = (DyeablePick)pick;
                    edited = true;
                }
            }
            else
            {
                ImGui.TextColored(Theme.Warn, rows[i].Name);
                Lu.Tooltip(mask.Path);
                ImGui.SameLine(0, Theme.Gap);
                ImGui.TextColored(Theme.Warn, "not found");
            }
            ImGui.SameLine();
            if (Lu.IconButton("Remove", FontAwesomeIcon.Trash, "Remove this mask", danger: true))
                remove = i;
            ImGui.PopID();
        }
        if (remove >= 0)
        {
            tex.DyeableMasks.RemoveAt(remove);
            edited = true;
        }

        if (tex.DyeableMasks.Count == 0 && findMasks != null && holdsSlot != null && source != null)
        {
            bool finding = _findingMasks != null;
            using (Lu.Disabled(finding))
            {
                if (ImGui.Button("Find masks##dyeable-find-masks"))
                    _findingMasks = (tex, findMasks(source), holdsSlot);
            }
            Lu.Tooltip("Looks for this material's masks in the stash.");
            ImGui.SameLine();
        }
        var startFrom = tex.DyeableMasks.Count > 0 ? tex.DyeableMasks[^1].Path : tex.SourcePath;
        LocalWidgets.PickMultipleFiles("AddDyeableMask", "Add mask", ImageFilter, picked =>
        {
            if (DyeableSetup.AddMasks(tex, picked) > 0)
                _session.MarkDirty();
        }, startFrom);
        Lu.Tooltip("White areas become parts of their own.");
        return edited;
    }

    /// <summary>
    /// Puts the masks a finished Find masks found on its slot, if the session still holds it, still Dyeable and still without
    /// masks, and says what came of it. A slot removed or set to another source meanwhile drops them unsaid.
    /// </summary>
    private void TakeFoundMasks()
    {
        if (_findingMasks is not { } finding || !finding.Work.IsCompleted)
            return;
        var (slot, work, holds) = finding;
        _findingMasks = null;
        if (!holds(slot) || slot is not { UseDyeable: true, Type: TextureType.Diffuse } || slot.UseVariants)
            return;
        if (!work.IsCompletedSuccessfully)
        {
            StudioServices.Log.Warning(work.Exception!, "[Studio] Find masks could not look for masks.");
            _session.Notify("Could not look for masks.", Severity.Warning);
            return;
        }
        if (slot.DyeableMasks.Count > 0)
            return;   // added by hand meanwhile
        int added = DyeableSetup.AddMasks(slot, work.Result);
        if (added == 0)
        {
            _session.Notify("No masks found.", Severity.Info);
            return;
        }
        _session.MarkDirty();
        _session.Notify($"Found {DyeablePopupModel.MaskCount(added)}.", Severity.Info);
    }

    /// <summary>
    /// The part count of a dyeable diffuse and how many parts come from masks, or why there is none; null while it is first found.
    /// <see cref="DyeableBuild.Analyze"/> runs off the draw thread, again every few seconds once found, which its cache answers
    /// until a file is saved again.
    /// </summary>
    private (int Parts, int FromMasks, string Error)? PartsOf(DyeableBuildSource source)
    {
        var key = source.AnalysisKey();
        if (key != _countKey)
        {
            _countKey = key;
            _counting = null;   // a count still running for another source lands unused
            _counted  = null;
        }
        if (_counting is { IsCompleted: true } done)
        {
            _counting = null;
            _counted  = done.IsCompletedSuccessfully ? done.Result : (0, 0, done.Exception?.InnerException?.Message ?? "could not find the parts");
            _sinceCounted.Restart();
        }
        // A count that failed is not tried again until the source changes: it would read the whole diffuse each time.
        if (_counting == null && (_counted == null || _counted is { Error: "" } && _sinceCounted.Elapsed > RecountEvery))
            _counting = Task.Run(() => DyeableBuild.Analyze(source, out var error) is { } found
                ? (found.Analysis.Parts.Count, found.Analysis.Parts.Count(p => p.Mask != null), string.Empty)
                : (0, 0, error));
        return _counted;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Shared pieces
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// What the texture is written as. Auto, the default, compresses it unless the check Optimize
    /// textures uses finds that would change how it looks. Otherwise the choice costs conversion time
    /// rather than anything else: BC7 is what the game uses for its own modern textures and holds up
    /// best, but compressing a large image with it takes the better part of a minute; BC3 is the older
    /// format the game also reads and is around twenty times quicker; None skips compression entirely
    /// and ships four times the bytes, which the game then carries in memory.
    /// </summary>
    private static bool DrawCompression(TextureSlot tex)
    {
        bool edited = false;
        int index = TextureCompressionInfo.IndexOf(tex.Compression);

        if (Lu.Combo("##format", ref index, TextureCompressionInfo.Labels))
        {
            tex.Compression = TextureCompressionInfo.Order[index];
            edited = true;
        }

        Lu.Tooltip("How this texture is compressed in the mod.\n\nAuto: compressed unless that visibly changes it.\nBC7: best quality, slow.\nBC3: "
            + "much faster, slightly softer.\nBC5: red and green only, for index textures.\nNone: uncompressed, four times the memory.");
        return edited;
    }

    private static readonly string[] GreenLabels = { "Auto", "OpenGL (keep)", "DirectX (flip)" };

    /// <summary>Which way a normal file's green points: what Auto found, and the choice to set it by hand.</summary>
    private static bool DrawGreenDirection(TextureSlot tex)
    {
        Lu.Label("Green", "Flips normals that point green down (DirectX). Auto detects it from the image or file name.");
        int index = (int)tex.GreenDirection;
        bool edited = false;
        ImGui.SetNextItemWidth(Theme.S(140));
        if (Lu.Combo("##green", ref index, GreenLabels))
        {
            tex.GreenDirection = (NormalGreenMode)index;
            edited = true;
        }

        if (NormalGreen.Applies(tex) && System.IO.File.Exists(tex.SourcePath))
        {
            var reading = tex.GreenDirection == NormalGreenMode.Auto ? NormalGreen.Peek(tex.SourcePath) : null;
            NormalGreen.Flips(tex, reading, out var why);
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, why);
        }
        return edited;
    }

    /// <summary>One map of a From maps slot; one dropped image sets it, and it can be cleared.</summary>
    private bool DrawMapPicker(string current, Action<string> set, string id)
    {
        var drop = new FileDropRule(FileDrop.RejectForTextureSlot, paths =>
        {
            if (paths.Files.Count != 1 || paths.Folders.Count > 0)
            {
                _session.Notify("Drop one image for this map.", Severity.Warning);
                return;
            }
            set(paths.Files[0]);
            _session.MarkDirty();
        });

        string path = current;
        if (LocalWidgets.PathPicker(id, ref path, "none", PathKind.File, ImageFilter,
                picked => { set(picked); _session.MarkDirty(); }, drop: drop))
        {
            set(path);
            return true;
        }
        return false;
    }

    /// <summary>The alpha map of an Add alpha slot; one dropped image sets it.</summary>
    private bool DrawAlphaPicker(TextureSlot tex, string id, string hint, float reserveRight)
    {
        var drop = new FileDropRule(FileDrop.RejectForTextureSlot, paths =>
        {
            if (paths.Files.Count != 1 || paths.Folders.Count > 0)
            {
                _session.Notify("Drop one image for the alpha map.", Severity.Warning);
                return;
            }
            tex.AlphaSourcePath = paths.Files[0];
            _session.MarkDirty();
        });

        string alpha = tex.AlphaSourcePath;
        if (LocalWidgets.PathPicker(id, ref alpha, hint, PathKind.File, ImageFilter,
                picked => { tex.AlphaSourcePath = picked; _session.MarkDirty(); }, reserveRight: reserveRight, drop: drop))
        {
            tex.AlphaSourcePath = alpha;
            return true;
        }
        return false;
    }

    /// <summary>Which placeholder fills the slot.</summary>
    private static bool DrawDummyChoice(TextureSlot tex, bool compact, float reserveRight)
    {
        bool edited = false;
        var options = DummyTextureLibrary.OptionsFor(tex.Type);
        var resolved = DummyTextureLibrary.Resolve(tex.Type, tex.DummyPreset);

        if (options.Count > 1)
        {
            var labels = options.Select(o => o.Label).ToArray();
            int idx = Math.Max(0, options.ToList().FindIndex(o => o.Key == resolved.Key));
            ImGui.SetNextItemWidth(Theme.S(compact ? 130 : 150));
            if (Lu.Combo("##DummyPreset", ref idx, labels))
            {
                tex.DummyPreset = options[idx].Key;
                resolved = options[idx];
                edited = true;
            }
            Lu.Tooltip("Which placeholder texture fills this slot.");
        }
        else
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, resolved.Label);
        }

        // Keep the BC7 checkbox at the same place as on file rows.
        if (compact)
        {
            ImGui.SameLine();
            float fill = ImGui.GetContentRegionAvail().X - reserveRight;
            if (fill > 0) ImGui.Dummy(new Vector2(fill, 0));
        }
        return edited;
    }

    /// <summary>A small square preview for a tree row (the thumbnail setting permitting); <paramref name="hair"/> for a hair material's slot.</summary>
    public void DrawThumb(TextureSlot tex, bool show, bool hair = false)
    {
        if (!show)
        {
            Lu.Icon(FontAwesomeIcon.Image, Theme.Faint);
            return;
        }
        _thumbnails.Draw(tex, ImGui.GetFrameHeight(), hair);
    }
}
