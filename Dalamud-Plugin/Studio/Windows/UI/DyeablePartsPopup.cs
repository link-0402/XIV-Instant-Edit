using System;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using InstantEdit.Services.Materials;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Ui;
using InstantEdit.Ui.Material;
using UiTheme = InstantEdit.Ui.Theme;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>
/// Edit parts: Make dyeable's popup for a builder diffuse on Dyeable. The parts are found off the draw thread
/// (<see cref="DyeableBuild.Analyze"/>, one run at a time) and shown in three previews; Done stores the grouping and
/// Keep shading on the slot, which the build reads.
/// </summary>
internal sealed class DyeablePartsPopup
{
    private const string Id = "Edit parts##studio-dyeable-parts";
    private static readonly string[] Views = ["Parts", "Diffuse", "Shading"];

    private sealed record Run(DyeableResult Result, IDalamudTextureWrap Parts, IDalamudTextureWrap Shading) : IDisposable
    {
        public void Dispose()
        {
            Parts.Dispose();
            Shading.Dispose();
        }
    }

    private readonly ISetUpSession _session;
    private DyeableBuildSource? _source;
    private bool _open;
    private Task<IDalamudTextureWrap>? _loading;
    private IDalamudTextureWrap? _diffuse;
    private Task<(Run? Run, string Error)>? _running;
    private float? _pending;
    private Run? _shown;
    private string? _problem;
    private float _grouping;
    private bool _keepShading;
    private int _view;

    public DyeablePartsPopup(ISetUpSession session) => _session = session;

    /// <summary>The slot the popup edits while it is open.</summary>
    public TextureSlot? Slot { get; private set; }

    private bool Busy => _running != null || _pending != null;

    /// <summary>Opens the popup on <paramref name="slot"/>, whose material is made dyeable from <paramref name="source"/>.</summary>
    public void Open(TextureSlot slot, DyeableBuildSource source)
    {
        Release();
        Slot         = slot;
        _source      = source;
        _grouping    = slot.DyeableGrouping;
        _keepShading = slot.DyeableKeepShading;
        _view        = 0;
        _open        = true;
        var path = source.DiffusePath;
        _loading = Task.Run(async () =>
        {
            var diffuse = DyeableBuild.Decode(path);
            return await DyeablePreview.Upload(StudioServices.TextureProvider, diffuse.Bgra, diffuse.Width, diffuse.Height, "Diffuse").ConfigureAwait(false);
        });
        StartRun(_grouping);
    }

    /// <summary>Finds the parts for a grouping; while a run is on its way, the newest grouping waits for it.</summary>
    private void StartRun(float grouping)
    {
        if (_source is not { } source)
            return;
        if (_running != null)
        {
            _pending = grouping;
            return;
        }
        var asked = source with { Grouping = grouping };
        _running = Task.Run<(Run?, string)>(async () =>
        {
            if (DyeableBuild.Analyze(asked, out var error) is not { } result)
                return (null, error);
            var analysis = result.Analysis;
            var textures = StudioServices.TextureProvider;
            var parts = await DyeablePreview.Upload(textures, DyeablePopupModel.PartsImage(analysis), analysis.Width, analysis.Height, "Parts").ConfigureAwait(false);
            try
            {
                var shading = await DyeablePreview.Upload(textures, DyeablePopupModel.ShadingImage(result.Shading), analysis.Width, analysis.Height, "Shading").ConfigureAwait(false);
                return (new Run(result, parts, shading), string.Empty);
            }
            catch
            {
                parts.Dispose();
                throw;
            }
        });
    }

    private void Poll()
    {
        if (_loading is { IsCompleted: true } loaded)
        {
            _loading = null;
            if (loaded.IsCompletedSuccessfully)
                _diffuse = loaded.Result;
            else
                StudioServices.Log.Warning(loaded.Exception!, "[Studio] Edit parts could not show the diffuse.");
        }
        if (_running is not { IsCompleted: true } ran)
            return;
        _running = null;
        if (!ran.IsCompletedSuccessfully)
        {
            StudioServices.Log.Warning(ran.Exception!, "[Studio] Edit parts could not find the parts.");
            _problem = $"Could not find parts: {ran.Exception?.InnerException?.Message ?? "unknown error"}";
        }
        else if (ran.Result.Run is not { } run)
            _problem = $"Could not find parts: {ran.Result.Error}.";
        else if (_pending != null)
            run.Dispose();
        else
        {
            _shown?.Dispose();
            _shown = run;
        }
        if (_pending is { } next)
        {
            _pending = null;
            if (_problem == null)
                StartRun(next);
        }
    }

    /// <summary>Drops the popup's state and textures; work still on its way disposes its textures when it lands.</summary>
    private void Release()
    {
        DisposeWhenDone(_loading, wrap => wrap.Dispose());
        DisposeWhenDone(_running, result => result.Run?.Dispose());
        _loading = null;
        _running = null;
        _pending = null;
        _shown?.Dispose();
        _shown = null;
        _diffuse?.Dispose();
        _diffuse = null;
        _problem = null;
        _source  = null;
        _open    = false;
        Slot     = null;
    }

    private static void DisposeWhenDone<T>(Task<T>? task, Action<T> dispose)
        => task?.ContinueWith(done =>
        {
            if (done.IsCompletedSuccessfully)
                dispose(done.Result);
        }, TaskScheduler.Default);

    /// <summary>Draws the popup while it is open; call it each frame where <see cref="Open"/> was called.</summary>
    public void Draw()
    {
        Poll();
        if (_open)
        {
            _open = false;
            ImGui.OpenPopup(Id);
        }
        if (!ImGui.BeginPopupModal(Id, ImGuiWindowFlags.AlwaysAutoResize))
        {
            // Closed (a button last frame): its textures go now, after the frame that drew them.
            if (Slot != null)
                Release();
            return;
        }
        if (_problem != null || Slot is not { } slot)
        {
            if (_problem != null)
                _session.Notify(_problem, Severity.Warning);
            Release();
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        var box = new Vector2(UiTheme.Scaled(240));
        ImGui.BeginGroup();
        var wrap = Busy ? null : _view switch
        {
            0 => _shown?.Parts,
            1 => _diffuse,
            _ => _shown?.Shading,
        };
        if (wrap != null)
            LocalWidgets.FittedImage(wrap, box);
        else
            DyeablePreview.DrawFindingParts(box);
        var buttonWidth = (box.X - ImGui.GetStyle().ItemSpacing.X * 2) / 3;
        for (var i = 0; i < Views.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine();
            var active = _view == i;
            if (active)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, UiTheme.Selection);
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, UiTheme.WithAlpha(UiTheme.Selection, .85f));
            }
            if (ImGui.Button($"{Views[i]}##studio-dyeable-view", new Vector2(buttonWidth, 0)))
                _view = i;
            if (active)
                ImGui.PopStyleColor(2);
        }
        ImGui.EndGroup();

        ImGui.SameLine(0, UiTheme.Scaled(14));
        var width = UiTheme.Scaled(290);
        ImGui.BeginGroup();
        var left = ImGui.GetCursorPosX();
        if (_shown != null)
            DyeablePreview.DrawParts(_shown.Result.Analysis, _keepShading, left, width);
        ImGui.Spacing();
        ImGui.TextColored(UiTheme.Label, "Grouping");
        ImGui.SetNextItemWidth(width);
        ImGui.SliderFloat("##studio-dyeable-grouping", ref _grouping, 0f, 1f, string.Empty, ImGuiSliderFlags.AlwaysClamp);
        if (ImGui.IsItemDeactivatedAfterEdit())
            StartRun(_grouping);
        ImGui.TextColored(UiTheme.Muted, "Loose");
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), left + width - ImGui.CalcTextSize("Strict").X));
        ImGui.TextColored(UiTheme.Muted, "Strict");
        ImGui.Spacing();
        ImGui.Checkbox("Keep shading##studio-dyeable-keep-shading", ref _keepShading);
        if (_shown != null)
        {
            ImGui.Spacing();
            ImGui.PushTextWrapPos(left + width);
            ImGui.TextColored(UiTheme.Hint, _shown.Result.Analysis.WholeTexture
                ? "No model on this item uses this texture, so the whole texture is read."
                : "Uses the UVs of the models on this item.");
            ImGui.PopTextWrapPos();
        }
        ImGui.EndGroup();

        ImGui.Spacing();
        if (ImGui.Button("Done##studio-dyeable-done"))
        {
            slot.DyeableGrouping    = _grouping;
            slot.DyeableKeepShading = _keepShading;
            _session.MarkDirty();
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##studio-dyeable-cancel"))
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }
}
