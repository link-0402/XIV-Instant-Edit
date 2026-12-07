using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Previews;

namespace InstantEdit.Ui.Material;

/// <summary>
/// Make dyeable: the Diffuse card's button and its popup. The diffuse is split into colour parts (off the draw thread, one
/// run at a time), shown in three previews, and the apply step turns the material into a dyeable Dawntrail one in one undo step.
/// </summary>
internal sealed partial class MaterialWindow
{
    private const string DyeablePopup = "Make dyeable##material-dyeable";
    private static readonly string[] DyeableViews = ["Parts", "Diffuse", "Shading"];

    /// <summary>What a slider rerun needs: the decoded diffuse, its UV domain (null: none), the old index's use, and the Diffuse view.</summary>
    private sealed record DyeableLoad(DecodedTexture Diffuse, int[]? Domain, IndexUsage? OldUsage, IDalamudTextureWrap Preview);

    private sealed record DyeableRun(DyeableAnalysis Analysis, float[] Factor, IDalamudTextureWrap Parts, IDalamudTextureWrap Shading) : IDisposable
    {
        public void Dispose()
        {
            Parts.Dispose();
            Shading.Dispose();
        }
    }

    private MaterialSession? dyeableFor;
    // The material the popup was opened on: any change to it (undo, redo) closes the popup.
    private MaterialDocument? dyeableDoc;
    // One per open, so Cancel stops the work of that open between its steps.
    private CancellationTokenSource? dyeableCancel;
    private bool openDyeable;
    private Task<(DyeableLoad? Load, string? Problem)>? dyeableLoading;
    private DyeableLoad? dyeableLoad;
    private Task<DyeableRun>? dyeableRunning;
    private float? dyeablePending;
    private DyeableRun? dyeableShown;
    private string? dyeableProblem;
    private float dyeableSlider = DyeableParts.DefaultSlider;
    private bool dyeableKeepShading = true;
    private int dyeableView;

    private bool DyeableBusy => dyeableLoading != null || dyeableRunning != null || dyeablePending != null;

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
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        var token = cancel.Token;
        dyeableCancel = cancel;
        dyeableFor = current;
        dyeableDoc = doc;
        dyeableSlider = DyeableParts.DefaultSlider;
        dyeableKeepShading = true;
        dyeableView = 0;
        openDyeable = true;
        dyeableLoading = Task.Run<(DyeableLoad?, string?)>(async () =>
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
            var preview = await UploadDyeablePreview(diffuse.Bgra, diffuse.Width, diffuse.Height, "Diffuse").ConfigureAwait(false);
            return (new DyeableLoad(diffuse, domain, oldUsage, preview), null);
        }, token);
    }

    private Task<IDalamudTextureWrap> UploadDyeablePreview(byte[] bgra, int width, int height, string name)
        => DyeablePreview.Upload(textures, bgra, width, height, name);

    /// <summary>Finds the parts for a slider position; while a run is on its way, the newest position waits for it.</summary>
    private void StartDyeableRun(float slider)
    {
        if (dyeableLoad is not { } load)
            return;
        if (dyeableRunning != null)
        {
            dyeablePending = slider;
            return;
        }
        if (dyeableCancel is not { } cancel)
            return;
        var token = cancel.Token;
        var tolerance = DyeableParts.Tolerance(slider);
        dyeableRunning = Task.Run(async () =>
        {
            var analysis = DyeableParts.Find(load.Diffuse, load.Domain, tolerance, token);
            token.ThrowIfCancellationRequested();
            var factor = DyeableTextures.ShadingFactor(load.Diffuse, analysis);
            token.ThrowIfCancellationRequested();
            var parts = await UploadDyeablePreview(DyeablePopupModel.PartsImage(analysis), analysis.Width, analysis.Height, "Parts").ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                var shading = await UploadDyeablePreview(DyeablePopupModel.ShadingImage(factor), analysis.Width, analysis.Height, "Shading").ConfigureAwait(false);
                return new DyeableRun(analysis, factor, parts, shading);
            }
            catch
            {
                parts.Dispose();
                throw;
            }
        }, token);
    }

    private void PollDyeable()
    {
        if (dyeableLoading is { IsCompleted: true } loaded)
        {
            dyeableLoading = null;
            if (loaded.IsCompletedSuccessfully && loaded.Result.Load is { } load)
            {
                dyeableLoad = load;
                StartDyeableRun(dyeableSlider);
            }
            else
                dyeableProblem = loaded.IsCompletedSuccessfully ? loaded.Result.Problem : Unwrap(loaded.Exception);
        }
        if (dyeableRunning is not { IsCompleted: true } ran)
            return;
        dyeableRunning = null;
        if (!ran.IsCompletedSuccessfully)
        {
            log.Warning(ran.Exception!, "Make dyeable could not find the parts.");
            dyeableProblem = Unwrap(ran.Exception);
        }
        else if (dyeablePending != null)
            ran.Result.Dispose();
        else
        {
            dyeableShown?.Dispose();
            dyeableShown = ran.Result;
        }
        if (dyeablePending is { } next)
        {
            dyeablePending = null;
            if (dyeableProblem == null)
                StartDyeableRun(next);
        }
    }

    /// <summary>Drops the popup's state and textures; work still on its way disposes its textures when it lands.</summary>
    private void ReleaseDyeable()
    {
        if (dyeableCancel is { } cancel)
        {
            cancel.Cancel();
            // Disposed once the work holding its token has ended.
            Task.WhenAll(new Task?[] { dyeableLoading, dyeableRunning }.OfType<Task>())
                .ContinueWith(_ => cancel.Dispose(), TaskScheduler.Default);
        }
        dyeableCancel = null;
        dyeableDoc = null;
        DisposeWhenDone(dyeableLoading, result => result.Load?.Preview.Dispose());
        DisposeWhenDone(dyeableRunning, result => result.Dispose());
        dyeableLoading = null;
        dyeableRunning = null;
        dyeablePending = null;
        dyeableShown?.Dispose();
        dyeableShown = null;
        dyeableLoad?.Preview.Dispose();
        dyeableLoad = null;
        dyeableProblem = null;
        dyeableFor = null;
        openDyeable = false;
    }

    private static void DisposeWhenDone<T>(Task<T>? task, Action<T> dispose)
        => task?.ContinueWith(done =>
        {
            if (done.IsCompletedSuccessfully)
                dispose(done.Result);
        }, TaskScheduler.Default);

    private void DrawDyeablePopup(MaterialSession current)
    {
        PollDyeable();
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
        var problem = dyeableProblem;
        if (problem != null || !ReferenceEquals(dyeableFor, current) || !ReferenceEquals(dyeableDoc, current.Current)
            || !DyeableConversion.CanConvert(current.Current))
        {
            if (problem != null)
                Say(FeedbackSeverity.Warning, problem);
            ReleaseDyeable();
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        var busy = DyeableBusy;
        var shown = dyeableShown;
        var box = new Vector2(Theme.Scaled(240));
        using (ImRaii.Group())
        {
            var wrap = busy ? null : dyeableView switch
            {
                0 => shown?.Parts,
                1 => dyeableLoad?.Preview,
                _ => shown?.Shading,
            };
            if (wrap != null)
                LocalWidgets.FittedImage(wrap, box);
            else
                DyeablePreview.DrawFindingParts(box);
            var buttonWidth = (box.X - ImGui.GetStyle().ItemSpacing.X * 2) / 3;
            for (var i = 0; i < DyeableViews.Length; i++)
            {
                if (i > 0)
                    ImGui.SameLine();
                var active = dyeableView == i;
                using var colour = ImRaii.PushColor(ImGuiCol.Button, Theme.Selection, active)
                    .Push(ImGuiCol.ButtonHovered, Theme.WithAlpha(Theme.Selection, .85f), active);
                if (ImGui.Button($"{DyeableViews[i]}##dyeable-view", new Vector2(buttonWidth, 0)))
                    dyeableView = i;
            }
        }
        ImGui.SameLine(0, Theme.Scaled(14));
        var width = Theme.Scaled(290);
        using (ImRaii.Group())
        {
            var left = ImGui.GetCursorPosX();
            if (shown != null)
                DyeablePreview.DrawParts(shown.Analysis, dyeableKeepShading, left, width);
            ImGui.Spacing();
            ImGui.TextColored(Theme.Label, "Grouping");
            ImGui.SetNextItemWidth(width);
            ImGui.SliderFloat("##dyeable-grouping", ref dyeableSlider, 0f, 1f, string.Empty, ImGuiSliderFlags.AlwaysClamp);
            if (ImGui.IsItemDeactivatedAfterEdit())
                StartDyeableRun(dyeableSlider);
            ImGui.TextColored(Theme.Muted, "Loose");
            ImGui.SameLine();
            ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), left + width - ImGui.CalcTextSize("Strict").X));
            ImGui.TextColored(Theme.Muted, "Strict");
            ImGui.Spacing();
            ImGui.Checkbox("Keep shading##dyeable-keep-shading", ref dyeableKeepShading);
            var doc = current.Current;
            var notes = DyeablePopupModel.Notes(doc.Table != null, dyeableLoad?.OldUsage, LegacyConversion.IsLegacyShader(doc.ShaderPackage), shown?.Analysis);
            if (notes.Count > 0)
            {
                ImGui.Spacing();
                using var wrapText = ImRaii.TextWrapPos(left + width);
                foreach (var note in notes)
                    ImGui.TextColored(note.Warning ? Theme.Warning : Theme.Hint, note.Text);
            }
        }

        ImGui.Spacing();
        var ready = !busy && working == null && shown is { Analysis.Parts.Count: > 0 };
        using (ImRaii.Disabled(!ready))
        {
            if (ImGui.Button("Make dyeable##dyeable-apply") && ready && dyeableLoad is { } load)
            {
                ApplyDyeable(current, shown!, dyeableKeepShading, load);
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##dyeable-cancel"))
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    /// <summary>
    /// Makes the material dyeable from the shown parts, on the material as it is now: the new table, a new index texture and
    /// (when one is written, <see cref="DyeablePopupModel.NewMask"/>) a new mask, as one undo step. Nothing reaches the disk
    /// before Save.
    /// </summary>
    private void ApplyDyeable(MaterialSession current, DyeableRun run, bool keepShading, DyeableLoad load)
    {
        var oldUsage = load.OldUsage;
        var doc = current.Current;
        var analysis = run.Analysis;
        var factor = run.Factor;
        var legacy = LegacyConversion.IsLegacyShader(doc.ShaderPackage);
        var kind = LegacyConversion.MaskKind(doc);
        var normal = doc.Slots.FirstOrDefault(slot => slot.SamplerId == NormalSampler && slot.Path.Length > 0)?.Path
                     ?? doc.Slots.First(slot => slot.Path.Length > 0).Path;
        var mask = doc.Slots.FirstOrDefault(slot => slot.SamplerId == MaskSampler && slot.Path.Length > 0)?.Path;
        var resolvedMask = mask != null && resolvedTextures.TryGetValue(mask, out var found) ? found : mask;
        var madeMask = mask != null && current.NewFiles.TryGetValue(mask, out var made) ? made : null;
        var source = current.Source;
        var parts = analysis.Parts.Count;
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
            maskBytes = DyeablePopupModel.NewMask(oldMask, legacy, kind, keepShading, factor, analysis.Width, analysis.Height);
            var old = DyeableConversion.SourceTable(doc);
            var domain = load.Domain ?? UvDomain.FromAlpha(load.Diffuse.Bgra, load.Diffuse.Width, load.Diffuse.Height);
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
