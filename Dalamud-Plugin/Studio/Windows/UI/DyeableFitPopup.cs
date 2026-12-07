using Dalamud.Bindings.ImGui;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>
/// Fit to model's question before anything is made dyeable: one row per material with a diffuse and no index
/// (<see cref="PortSession.PendingDyeableFit"/>), with its Dyeable and Normal from diffuse choices. Fit puts the fit in
/// with them; the other button, Escape and the window's X keep the diffuses for a model dropped or picked, and
/// cancel Fit to model.
/// </summary>
internal sealed class DyeableFitPopup
{
    private const string Id = "Fit to model##studio-dyeable-fit";

    private readonly PortSession _session;
    private readonly TextureThumbnailCache _thumbnails;
    // The fit the popup was opened for, and whether it has been on screen.
    private PendingFit? _shown;
    private bool _began;

    public DyeableFitPopup(PortSession session, TextureThumbnailCache thumbnails)
    {
        _session    = session;
        _thumbnails = thumbnails;
    }

    /// <summary>Draws the popup while a fit waits; call it each frame at the window root.</summary>
    public void Draw()
    {
        if (_session.PendingDyeableFit is { } waiting && !ReferenceEquals(waiting, _shown))
        {
            _shown = waiting;
            _began = false;
            ImGui.OpenPopup(Id);
        }

        Lu.CenterNextPopup();
        var open = true;
        if (!ImGui.BeginPopupModal(Id, ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            // Closed by the window's X while its fit still waits: the same as the second button.
            if (_shown is { } closed && _began && ReferenceEquals(_session.PendingDyeableFit, closed))
                Dismiss(closed);
            _shown = null;
            _began = false;
            return;
        }
        _began = true;
        try
        {
            if (_session.PendingDyeableFit is not { } fit || !ReferenceEquals(fit, _shown))
            {
                ImGui.CloseCurrentPopup();   // dropped meanwhile: its item changed
                return;
            }
            if (ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                Dismiss(fit);
                ImGui.CloseCurrentPopup();
                return;
            }
            DrawContent(fit);
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    private void Dismiss(PendingFit fit)
    {
        if (fit.FromDrop)
            _session.KeepDiffuses();
        else
            _session.CancelDyeableFit();
    }

    private void DrawContent(PendingFit fit)
    {
        var result = fit.Done.Outcome!.Fit!;
        Lu.Hint("These materials have a diffuse and no index.");
        ImGui.Spacing();

        var side = Theme.TileThumbSize;
        if (ImGui.BeginTable("##studio-dyeable-fit-rows", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.PadOuterX))
        {
            ImGui.TableSetupColumn("Material");
            ImGui.TableSetupColumn("Dyeable");
            ImGui.TableSetupColumn("Normal from diffuse");
            ImGui.TableHeadersRow();
            foreach (var candidate in result.Candidates)
            {
                var at = fit.Choices.FindIndex(c => c.Material == candidate.Material);
                if (at < 0 || candidate.Material < 0 || candidate.Material >= result.Materials.Count)
                    continue;
                var choice = fit.Choices[at];
                ImGui.PushID(candidate.Material);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                _thumbnails.DrawFile(candidate.Diffuse, side);
                ImGui.SameLine();
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (side - ImGui.GetTextLineHeight()) / 2);
                ImGui.TextUnformatted(result.Materials[candidate.Material].Name);

                // A diffuse of colour variants keeps its variants.
                ImGui.TableNextColumn();
                if (!candidate.HasVariants)
                {
                    bool dyeable = choice.Dyeable;
                    if (ImGui.Checkbox("##dyeable", ref dyeable))
                        fit.Choices[at] = choice = choice with { Dyeable = dyeable };
                }

                ImGui.TableNextColumn();
                if (candidate.HasNormal)
                {
                    ImGui.TextColored(Theme.Muted, "has a normal");
                }
                else
                {
                    bool normal = choice.Normal;
                    if (ImGui.Checkbox("##normal", ref normal))
                        fit.Choices[at] = choice with { Normal = normal };
                }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }

        ImGui.Spacing();
        Lu.Hint("Unticked materials keep their diffuse.");
        ImGui.Spacing();
        var buttonWidth = Theme.S(110);
        if (ImGui.Button("Fit", new System.Numerics.Vector2(buttonWidth, 0)))
        {
            _session.ConfirmDyeableFit();
            ImGui.CloseCurrentPopup();
            return;
        }
        ImGui.SameLine();
        if (ImGui.Button(fit.FromDrop ? "Keep diffuses" : "Cancel", new System.Numerics.Vector2(buttonWidth, 0)))
        {
            Dismiss(fit);
            ImGui.CloseCurrentPopup();
        }
    }
}
