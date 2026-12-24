using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Previews;

namespace InstantEdit.Ui.Material;

/// <summary>
/// Make dyeable: the Diffuse card's button and its popup. The diffuse is split into colour parts, which can be changed by hand
/// (<see cref="DyeablePartsEditor"/>), and the apply step turns the material into a dyeable Dawntrail one in one undo step.
/// </summary>
internal sealed partial class MaterialWindow
{
    private const string DyeablePopup = "Make dyeable##material-dyeable";

    /// <summary>What the apply step needs beside the parts, set before the parts are first shown: the UV domain (null: none) and the old index's use.</summary>
    private sealed class DyeableLoad
    {
        public int[]? Domain;
        public IndexUsage? OldUsage;
    }

    private MaterialSession? dyeableFor;
    // The material the popup was opened on: any change to it (undo, redo) closes the popup.
    private MaterialDocument? dyeableDoc;
    private DyeablePartsEditor? dyeableEditor;
    private DyeableLoad dyeableLoad = new();
    private bool openDyeable;

    /// <summary>Opens the popup and starts reading the diffuse, the models' UVs and the old index.</summary>
    private void OpenDyeable(MaterialSession current)
    {
        ReleaseDyeable();
        var doc = current.Current;
        var diffusePath = doc.Slots.First(slot => slot.SamplerId == DiffuseSampler && slot.Path.Length > 0).Path;
        var indexPath = doc.Slots.FirstOrDefault(slot => slot.SamplerId == IndexSampler && slot.Path.Length > 0)?.Path;
        // characterlegacy without an Index slot picks its rows with the normal map's alpha.
        var normalPath = indexPath == null && LegacyConversion.IsLegacyShader(doc.ShaderPackage)
            ? doc.Slots.FirstOrDefault(slot => slot.SamplerId == NormalSampler && slot.Path.Length > 0)?.Path
            : null;
        var kind = doc.Table?.Kind ?? ColorTableKind.None;
        var source = current.Source;
        var targets = models;
        string? Resolved(string? path) => path != null && resolvedTextures.TryGetValue(path, out var found) ? found : path;
        var (diffuseFile, indexFile, normalFile) = (Resolved(diffusePath), Resolved(indexPath), Resolved(normalPath));
        byte[]? Made(string? path) => path != null && current.NewFiles.TryGetValue(path, out var made) ? made : null;
        var (madeDiffuse, madeIndex, madeNormal) = (Made(diffusePath), Made(indexPath), Made(normalPath));
        var load = dyeableLoad = new DyeableLoad();
        dyeableFor = current;
        dyeableDoc = doc;
        openDyeable = true;
        dyeableEditor ??= new DyeablePartsEditor(textures, log, "dyeable");
        dyeableEditor.Open(async token =>
        {
            var bytes = madeDiffuse ?? await ReadTextureAsync(OwnTextureFile(source, diffusePath, diffuseFile) ?? diffuseFile).ConfigureAwait(false);
            if (bytes == null)
                return (null, "Could not read the diffuse texture, so nothing changed.");
            DecodedTexture diffuse;
            try
            {
                diffuse = TextureDecoder.Decode(bytes, int.MaxValue);
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentException)
            {
                return (null, "Could not read the diffuse texture format, so nothing changed.");
            }
            token.ThrowIfCancellationRequested();

            var meshes = new List<(Vector2[] Uvs, int[] Indices)>();
            foreach (var model in targets)
            {
                try
                {
                    var modelBytes = model.IsModFile
                        ? await File.ReadAllBytesAsync(model.ActualPath, token).ConfigureAwait(false)
                        : (await data.GetFileAsync<Lumina.Data.FileResource>(model.GamePath, token).ConfigureAwait(false))?.Data;
                    if (modelBytes != null)
                        meshes.AddRange(UvDomain.MeshesFor(ModelMeshReader.Read(modelBytes), source.FileName));
                }
                // A model that can't be read is left out; the others still give UVs.
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException)
                {
                    log.Debug(e, "Could not read the model {Model} for Make dyeable.", model.ActualPath);
                }
            }
            token.ThrowIfCancellationRequested();
            var domain = meshes.Count == 0 ? null : UvDomain.Build(meshes, diffuse.Width, diffuse.Height);
            token.ThrowIfCancellationRequested();

            IndexUsage? oldUsage = null;
            var rowsPath = indexPath ?? normalPath;
            if (rowsPath != null && kind is ColorTableKind.Dawntrail or ColorTableKind.Legacy
                && (madeIndex ?? madeNormal ?? await ReadTextureAsync(OwnTextureFile(source, rowsPath, indexPath != null ? indexFile : normalFile) ?? (indexPath != null ? indexFile : normalFile)).ConfigureAwait(false)) is { } rowsBytes)
            {
                try
                {
                    var decoded = TextureDecoder.Decode(rowsBytes, int.MaxValue);
                    oldUsage = indexPath != null ? DyeablePopupModel.OldUsage(decoded, null, kind) : DyeablePopupModel.OldUsage(null, decoded, kind);
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentException)
                {
                    log.Debug(e, "Could not read the index texture or normal map for Make dyeable.");
                }
            }
            token.ThrowIfCancellationRequested();
            (load.Domain, load.OldUsage) = (domain, oldUsage);
            return (new DyeableInput(diffuse, domain), string.Empty);
        }, DyeableParts.DefaultSlider, keepShading: true, edits: null, life.Token);
    }

    /// <summary>Drops the popup's state and textures; work still on its way disposes its textures when it lands.</summary>
    private void ReleaseDyeable()
    {
        dyeableEditor?.Release();
        dyeableDoc = null;
        dyeableFor = null;
        openDyeable = false;
    }

    private void DrawDyeablePopup(MaterialSession current)
    {
        dyeableEditor?.Poll();
        if (openDyeable)
        {
            openDyeable = false;
            ImGui.OpenPopup(DyeablePopup);
        }
        if (!ImGui.BeginPopupModal(DyeablePopup, ImGuiWindowFlags.AlwaysAutoResize))
        {
            // Closed (a button last frame, or the window): its textures go now, after the frame that drew them.
            if (dyeableFor != null)
                ReleaseDyeable();
            return;
        }
        var problem = dyeableEditor?.Problem;
        if (dyeableEditor is not { } editor || problem != null || !ReferenceEquals(dyeableFor, current) || !ReferenceEquals(dyeableDoc, current.Current)
            || !DyeableConversion.CanConvert(current.Current))
        {
            if (problem != null)
                Say(FeedbackSeverity.Warning, problem);
            ReleaseDyeable();
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        editor.DrawPicture();
        ImGui.SameLine(0, Theme.Scaled(14));
        var width = Theme.Scaled(290);
        float right;
        using (ImRaii.Group())
        {
            right = ImGui.GetCursorPosX() + width;
            editor.DrawSide(width);
            var doc = current.Current;
            var notes = DyeablePopupModel.Notes(doc.Table != null, editor.View != null ? dyeableLoad.OldUsage : null, LegacyConversion.IsLegacyShader(doc.ShaderPackage), editor.View?.Analysis);
            if (notes.Count > 0)
            {
                ImGui.Spacing();
                using var wrapText = ImRaii.TextWrapPos(right);
                foreach (var note in notes)
                    ImGui.TextColored(note.Warning ? Theme.Warning : Theme.Hint, note.Text);
            }
        }

        ImGui.Spacing();
        var ready = !editor.Busy && working == null && editor.View != null;
        using (ImRaii.Disabled(!ready))
        {
            if (ImGui.Button("Make dyeable##dyeable-apply") && ready && editor.View is { } view)
            {
                ApplyDyeable(current, view.Split, editor.Edits, editor.KeepShading, dyeableLoad);
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##dyeable-cancel"))
            ImGui.CloseCurrentPopup();
        editor.DrawUndo(right);
        ImGui.EndPopup();
    }

    /// <summary>
    /// Makes the material dyeable from the shown parts (found again at full size), on the material as it is now: the new table, a new index texture and
    /// (when one is written, <see cref="DyeablePopupModel.NewMask"/>) a new mask, as one undo step. Nothing reaches the disk
    /// before Save.
    /// </summary>
    private void ApplyDyeable(MaterialSession current, DyeableSplit split, DyeableEdits? edits, bool keepShading, DyeableLoad load)
    {
        var oldUsage = load.OldUsage;
        var doc = current.Current;
        var legacy = LegacyConversion.IsLegacyShader(doc.ShaderPackage);
        var kind = LegacyConversion.MaskKind(doc);
        var normal = doc.Slots.FirstOrDefault(slot => slot.SamplerId == NormalSampler && slot.Path.Length > 0)?.Path
                     ?? doc.Slots.First(slot => slot.Path.Length > 0).Path;
        var mask = doc.Slots.FirstOrDefault(slot => slot.SamplerId == MaskSampler && slot.Path.Length > 0)?.Path;
        var resolvedMask = mask != null && resolvedTextures.TryGetValue(mask, out var found) ? found : mask;
        var madeMask = mask != null && current.NewFiles.TryGetValue(mask, out var made) ? made : null;
        var source = current.Source;
        var parts = 0;
        var indexPath = string.Empty;
        var maskPath = string.Empty;
        byte[]? indexBytes = null;
        byte[]? maskBytes = null;
        ColorTable? table = null;
        var failed = false;
        Run(async () =>
        {
            DecodedTexture? oldMask = null;
            if (mask != null && (legacy || keepShading))
            {
                var bytes = madeMask ?? await ReadTextureAsync(OwnTextureFile(source, mask, resolvedMask) ?? resolvedMask).ConfigureAwait(false);
                if (bytes == null)
                {
                    failed = true;
                    return "Could not read the mask texture, so nothing changed.";
                }
                try
                {
                    oldMask = TextureDecoder.Decode(bytes, int.MaxValue);
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentException)
                {
                    failed = true;
                    return "Could not read the mask texture format, so nothing changed.";
                }
            }
            var analysis = DyeableParts.Finish(split, edits, cancel: life.Token);
            parts = analysis.Parts.Count;
            var factor = DyeableTextures.ShadingFactor(split.Diffuse, analysis);
            maskBytes = DyeablePopupModel.NewMask(oldMask, legacy, kind, keepShading, factor, analysis.Width, analysis.Height);
            var old = DyeableConversion.SourceTable(doc);
            var domain = load.Domain ?? UvDomain.FromAlpha(split.Diffuse.Bgra, split.Diffuse.Width, split.Diffuse.Height);
            table = DyeableConversion.Table(old, oldUsage, analysis, keepShading, DyeableConversion.Template(old, DyeableConversion.DefaultTemplate), domain);
            indexBytes = DyeableTextures.IndexTexture(analysis);
            // the mask the material reads now may be shared, so the new one never takes its path
            bool Taken(string path) => string.Equals(path, mask, StringComparison.OrdinalIgnoreCase) || TextureTaken(current, source, path);
            indexPath = MaterialSession.FreeTexturePath(MaterialSession.IndexPathFor(normal), Taken);
            if (maskBytes != null)
                maskPath = MaterialSession.FreeTexturePath(mask ?? SuggestedPath(doc, MaskSampler), Taken);
            return null;
        }, warning =>
        {
            if (failed)
                return warning!;
            // An undo or redo while the job ran: the table and textures were built for the material as it was.
            if (!ReferenceEquals(current.Current, doc))
            {
                workWarned = true;
                return "The material changed in the meantime, so nothing was applied.";
            }
            current.AddNewFile(indexPath, indexBytes!);
            if (maskBytes != null)
                current.AddNewFile(maskPath, maskBytes);
            _ = current.Apply(d => DyeableConversion.Apply(d, table!, indexPath, maskBytes != null ? maskPath : null), "Make dyeable");
            return $"Made dyeable: {DyeablePopupModel.PartCount(parts)}. Use Undo to revert.";
        });
    }
}
