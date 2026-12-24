using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Materials.Presets;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.TextureCompression;
using DroppedPaths = InstantEdit.Studio.Windows.UI.DroppedPaths;
using FileDrop = InstantEdit.Studio.Windows.UI.FileDrop;

namespace InstantEdit.Ui.Material;

/// <summary>The Textures section: one card per slot with its thumbnail and path, and adding or removing slots.</summary>
internal sealed partial class MaterialWindow
{
    private const uint NormalSampler = 0x0C5EC1F1;
    private const uint MaskSampler = 0x8A4E82B6;
    private const uint IndexSampler = 0x565F8FD8;
    private const uint DiffuseSampler = 0x115306BE;

    private readonly Dictionary<int, string> pathEdits = [];
    private Task<Dictionary<string, string?>>? resolving;
    /// <summary>Asked again while a resolve ran (a save wrote the files, say): its answer may be from before, so it runs once more.</summary>
    private bool resolveAgain;
    private IReadOnlyList<string> resolveWanted = [];
    private Dictionary<string, string?> resolvedTextures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Asks Penumbra which file each texture path loads for the character, for the thumbnails.</summary>
    private void ResolveTextures(MaterialDocument doc)
    {
        var paths = doc.TexturePaths.Where(path => path.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        resolveWanted = paths;
        if (resolving != null)
        {
            resolveAgain = true;
            return;
        }
        resolveAgain = false;
        if (collection is not { } id)
        {
            resolvedTextures = paths.ToDictionary(path => path, path => (string?)path, StringComparer.OrdinalIgnoreCase);
            RefreshUsage(doc);
            return;
        }
        resolving = Task.Run(async () =>
        {
            var files = await penumbra.ResolveCollectionPathsAsync(id, paths).ConfigureAwait(false);
            return paths.Select((path, i) => (path, files[i])).ToDictionary(pair => pair.path, pair => pair.Item2, StringComparer.OrdinalIgnoreCase);
        });
    }

    private void PollTextures()
    {
        if (resolving is not { IsCompleted: true } done)
            return;
        resolving = null;
        if (done.IsCompletedSuccessfully)
        {
            resolvedTextures = done.Result;
            ShowNewFiles();
        }
        else
            log.Debug(done.Exception!, "Could not resolve the material's textures.");
        if (session == null)
            resolveAgain = false;
        else if (resolveAgain || resolveWanted.Any(path => !resolvedTextures.ContainsKey(path)))
            ResolveTextures(session.Current);
        else
            RefreshUsage(session.Current);
    }

    /// <summary>
    /// Points the textures a preset added (not saved yet, so the collection doesn't have them) at the
    /// preview's copies, once a preview has written them.
    /// </summary>
    private void ShowNewFiles()
    {
        if (session == null)
            return;
        foreach (var (gamePath, _) in session.NewFilesFor(session.Current))
            if (preview.FileFor(gamePath) is { } file && File.Exists(file))
                resolvedTextures[gamePath] = file;
    }

    private void DrawTextures(MaterialSession current, MaterialDocument doc)
    {
        Lu.SectionHeader("Textures");
        var facts = ShaderPackages.Get(doc.ShaderPackage);
        for (var i = 0; i < doc.Slots.Count; i++)
            DrawSlot(current, doc, facts, i);
        if (facts == null || working != null || !doc.Editable)
            return;   // a material whose shader section is read-only keeps its sampler table: only paths can change
        var missing = facts.Samplers.Where(sampler => doc.Slots.All(slot => slot.SamplerId != sampler.Id)).ToList();
        if (missing.Count == 0)
            return;
        ImGui.SetNextItemWidth(-1);
        using var combo = ImRaii.Combo("##material-add-slot", "Add texture slot");
        if (!combo.Success)
            return;
        foreach (var sampler in missing)
        {
            var read = facts.Samples(sampler.Id, doc.Keys);
            if (ImGui.Selectable($"{ShaderLabels.Sampler(sampler.Id)}{(read ? string.Empty : " (not read with these keys)")}##{sampler.Id:X8}"))
            {
                var path = SuggestedPath(doc, sampler.Id);
                var source = current.Source;
                var context = new PresetContext(doc, facts, usage, selectedPair, mask, source.GamePath) { PathTaken = p => TextureTaken(current, source, p) };
                var notes = new List<string>();
                var textures = new List<PresetTexture>();
                var added = PresetChecks.WithNewSlot(context, doc, sampler.Id, path, notes, textures);
                foreach (var texture in textures)
                    current.AddNewFile(texture.GamePath, texture.Bytes);
                _ = current.Apply(_ => added, "Add texture slot");
                Say(FeedbackSeverity.Info, notes.Count > 0 ? string.Join(" ", notes)
                    : $"Added {ShaderLabels.Sampler(sampler.Id)} slot at {path}. Change the path if the texture is elsewhere.");
            }
        }
    }

    private void DrawSlot(MaterialSession current, MaterialDocument doc, ShaderPackageFacts? facts, int index)
    {
        var slot = doc.Slots[index];
        using var id = ImRaii.PushId($"slot-{index}");
        ImGui.Separator();
        using (ImRaii.Group())
            DrawSlotCard(current, doc, facts, index, slot);
        if (FileDrop.Target(TextureDropBlock, out var dropped))
            DropTexture(current, doc, index, dropped.Files[0]);
    }

    private void DrawSlotCard(MaterialSession current, MaterialDocument doc, ShaderPackageFacts? facts, int index, MaterialSlot slot)
    {
        var thumb = Theme.Scaled(56);
        DrawThumbnail(slot.Path, thumb);
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Group())
        {
            ImGui.TextColored(SlotColour(slot.SamplerId), ShaderLabels.Sampler(slot.SamplerId));
            if (facts != null && !facts.Samples(slot.SamplerId, doc.Keys))
            {
                ImGui.SameLine(0, Theme.Gap);
                ImGui.TextColored(Theme.Warning, facts.DeclaresSampler(slot.SamplerId) ? "Not read with these keys" : "Not read by this shader");
            }
            ImGui.SameLine();
            ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - ImGui.GetFrameHeight()));
            using (ImRaii.Disabled(working != null || !doc.Editable))
            {
                if (Lu.GhostIconButton("##remove-slot", FontAwesomeIcon.Trash, "Remove this texture slot"))
                {
                    _ = current.Apply(d => d.WithoutSlot(index), "Remove texture slot");
                    pathEdits.Clear();
                    return;
                }
            }

            var text = pathEdits.TryGetValue(index, out var editing) ? editing : slot.Path;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputText("##path", ref text, 512))
                pathEdits[index] = text;
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                pathEdits.Remove(index);
                var path = PathRules.NormalizeGamePath(text.Trim());
                if (!ModPaths.IsSafeGameResourcePath(path, ".tex"))
                    Say(FeedbackSeverity.Warning, "Enter a game path ending in .tex, such as chara/equipment/e0001/texture/v01_c0101e0001_top_norm.tex.");
                else if (!string.Equals(path, slot.Path, StringComparison.Ordinal))
                    _ = current.Apply(d => d.WithSlot(index, slot with { Path = path }), "Texture path");
            }
            else if (!ImGui.IsItemActive())
                pathEdits.Remove(index);
            Tip(resolvedTextures.TryGetValue(slot.Path, out var file) && file != null && Path.IsPathRooted(file)
                ? $"Game path for this texture. Currently loaded from:\n{file}"
                : "Game path for this texture. No mod replaces it on this character.");
            if (slot.SamplerId == DiffuseSampler && DyeableConversion.CanConvert(doc))
            {
                using (ImRaii.Disabled(working != null))
                {
                    if (ImGui.Button("Make dyeable"))
                        OpenDyeable(current);
                }
            }
        }
    }

    /// <summary>Why the dragged files can't go on a texture slot, or null when they can.</summary>
    private string? TextureDropBlock(DroppedPaths paths)
    {
        if (paths.Files.Count != 1 || paths.Folders.Count != 0)
            return "Drop a single image file.";
        if (!FileDrop.IsImage(paths.Files[0]))
            return $"{Path.GetFileName(paths.Files[0])} is not a PNG, JPEG, TGA, DDS or .tex image.";
        return working != null ? "Wait for the current change to finish." : null;
    }

    /// <summary>
    /// Makes a texture of the dropped image and points the slot at it, at a new path beside its old one, as one
    /// undo step. The texture is shown on the character and saved with the material, like a preset's textures.
    /// </summary>
    private void DropTexture(MaterialSession current, MaterialDocument doc, int index, string file)
    {
        var slot = doc.Slots[index];
        var source = current.Source;
        var name = Path.GetFileName(file);
        var near = slot.Path.Length > 0 ? slot.Path : SuggestedPath(doc, slot.SamplerId);
        byte[]? made = null;
        var path = near;
        var use = new TextureUse
        {
            Role = CompressionCapture.RoleOf(slot.SamplerId), ShaderPackage = doc.ShaderPackage,
            AlphaThreshold = doc.Constant(TextureUse.AlphaThresholdConstant)?.Values.FirstOrDefault() ?? 0f,
            Translucent = (doc.ShaderFlags & TextureUse.TranslucencyFlag) != 0,
        };
        Run(() =>
        {
            made = DroppedTexture(file, use);
            path = MaterialSession.DroppedTexturePath(near, taken => TextureTaken(current, source, taken));
            return Task.FromResult<string?>(null);
        }, ignored =>
        {
            // The slot may have changed while the image was read.
            if (current.Current.Slots.ElementAtOrDefault(index) is not { } now || now != slot)
                return $"The {ShaderLabels.Sampler(slot.SamplerId)} slot changed, so {name} wasn't used.";
            current.AddNewFile(path, made!);
            _ = current.Apply(d => d.WithSlot(index, now with { Path = path }), "Drop texture");
            pathEdits.Remove(index);
            return $"{ShaderLabels.Sampler(slot.SamplerId)} now uses {name}.";
        });
    }

    /// <summary>The dropped image as a texture file: png, jpeg and dds are converted, tga made uncompressed, a .tex taken as it is.</summary>
    private static byte[] DroppedTexture(string file, TextureUse use)
    {
        var name = Path.GetFileName(file);
        var info = new FileInfo(file);
        if (!info.Exists)
            throw new IOException($"{name} no longer exists.");
        if (info.Length is <= 0 or > TextureFiles.MaxBytes)
            throw new IOException($"{name} is empty or too large.");
        byte[] tex;
        switch (Path.GetExtension(file).ToLowerInvariant())
        {
            case ".tex":
                tex = TextureFiles.NormalizeMipOffsets(File.ReadAllBytes(file));
                break;
            case ".tga":
                var image = InstantEdit.Services.Painter.TgaImage.Read(File.ReadAllBytes(file));
                var bgra = (byte[])image.Pixels.Clone();
                for (var i = 0; i < bgra.Length; i += 4)
                    (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);
                tex = TextureFiles.BgraTexWithMips(bgra, image.Width, image.Height, [use]);
                break;
            default:
                if (!InstantEdit.Studio.Services.TextureConverter.Convert(file, InstantEdit.Studio.Models.TextureCompression.None, out tex, out var error))
                    throw new InvalidDataException($"{name} couldn't be read. {error}");
                break;
        }
        var header = TextureFiles.ReadTex(tex);
        TextureFiles.ValidateSaveSize(header.Width, header.Height);
        return tex;
    }

    private void DrawThumbnail(string path, float size)
    {
        var box = new Vector2(size);
        if (path.Length == 0 || !resolvedTextures.TryGetValue(path, out var file) || file == null)
        {
            var position = ImGui.GetCursorScreenPos();
            ImGui.GetWindowDrawList().AddRect(position, position + box, ImGui.GetColorU32(Theme.WithAlpha(Theme.Muted, .25f)), Theme.Scaled(3));
            ImGui.Dummy(box);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(resolving != null ? "Looking for the texture" : "The texture was not found.");
            return;
        }
        var entry = previews.GetTexture(previews.KeyFor(file, !Path.IsPathRooted(file)));
        LocalWidgets.PreviewImage(entry, box);
        if (ImGui.IsItemHovered() && Lu.HoverDelay("material-thumb:" + file))
        {
            using var tooltip = ImRaii.Tooltip();
            LocalWidgets.PreviewImage(entry, new Vector2(Theme.Scaled(256)));
            LocalWidgets.PreviewCaption(entry);
        }
    }

    private static Vector4 SlotColour(uint sampler) => sampler switch
    {
        NormalSampler => Theme.NormalTexture,
        MaskSampler => Theme.MaskTexture,
        IndexSampler => Theme.IndexTexture,
        DiffuseSampler => Theme.BaseTexture,
        _ => Theme.OtherTexture,
    };

    /// <summary>A path for a new slot beside the normal map: …_norm.tex becomes …_id.tex, …_mask.tex and so on.</summary>
    private static string SuggestedPath(MaterialDocument doc, uint sampler)
    {
        var normal = doc.Slots.FirstOrDefault(slot => slot.SamplerId == NormalSampler && slot.Path.Length > 0)?.Path
                     ?? doc.Slots.FirstOrDefault(slot => slot.Path.Length > 0)?.Path
                     ?? "chara/common/texture/new_norm.tex";
        var index = MaterialSession.IndexPathFor(normal);
        var stem = index[..^"_id.tex".Length];
        return sampler switch
        {
            IndexSampler => index,
            MaskSampler => stem + "_mask.tex",
            DiffuseSampler => stem + "_base.tex",
            NormalSampler => stem + "_norm.tex",
            0xFEA0F3D2 => stem + "_fx.tex",
            0xA7E197F6 => stem + "_flow.tex",
            _ => stem + $"_{ShaderLabels.Sampler(sampler).ToLowerInvariant().Replace(' ', '_')}.tex",
        };
    }
}
