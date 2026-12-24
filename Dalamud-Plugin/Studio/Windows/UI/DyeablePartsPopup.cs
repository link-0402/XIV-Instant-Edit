using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using InstantEdit.Services.Materials;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Ui.Material;
using UiTheme = InstantEdit.Ui.Theme;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>
/// Edit parts: the parts of a builder diffuse on Dyeable (<see cref="DyeablePartsEditor"/>). Done stores the grouping, Keep shading
/// and the edits made by hand on the slot, which the build reads.
/// </summary>
internal sealed class DyeablePartsPopup
{
    private const string Id = "Edit parts##studio-dyeable-parts";

    private readonly ISetUpSession _session;
    private DyeablePartsEditor? _editor;
    private bool _open;

    public DyeablePartsPopup(ISetUpSession session) => _session = session;

    /// <summary>The slot the popup edits while it is open.</summary>
    public TextureSlot? Slot { get; private set; }

    /// <summary>Opens the popup on <paramref name="slot"/>, whose material is made dyeable from <paramref name="source"/>.</summary>
    public void Open(TextureSlot slot, DyeableBuildSource source)
    {
        Slot  = slot;
        _open = true;
        _editor ??= new DyeablePartsEditor(StudioServices.TextureProvider, StudioServices.Log, "studio-dyeable");
        _editor.Open(_ => Task.FromResult<(DyeableInput?, string)>(DyeableBuild.Read(source, out var error) is { } read
                ? (new DyeableInput(read.Diffuse, read.Domain, read.Masks), string.Empty)
                : (null, $"Could not find parts: {error}.")),
            slot.DyeableGrouping, slot.DyeableKeepShading, slot.DyeableEdits);
    }

    /// <summary>Drops the popup's state and textures.</summary>
    public void Release()
    {
        _editor?.Release();
        _open = false;
        Slot  = null;
    }

    /// <summary>Draws the popup while it is open; call it each frame where <see cref="Open"/> was called.</summary>
    public void Draw()
    {
        _editor?.Poll();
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
        if (_editor is not { Problem: null } editor || Slot is not { } slot)
        {
            if (_editor?.Problem is { } problem)
                _session.Notify(problem, Severity.Warning);
            Release();
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        var key = Confirm.Keys();
        editor.DrawPicture();
        ImGui.SameLine(0, UiTheme.Scaled(14));
        var width = UiTheme.Scaled(290);
        ImGui.BeginGroup();
        var right = ImGui.GetCursorPosX() + width;
        editor.DrawSide(width);
        if (editor.View is { } view)
        {
            ImGui.Spacing();
            ImGui.PushTextWrapPos(right);
            ImGui.TextColored(UiTheme.Hint, view.Analysis.WholeTexture
                ? "No model on this item uses this texture, so the whole texture is read."
                : "Uses the UVs of the models on this item.");
            ImGui.PopTextWrapPos();
        }
        ImGui.EndGroup();

        ImGui.Spacing();
        ImGui.BeginDisabled(editor.Splitting);
        var done = ImGui.Button("Done##studio-dyeable-done");
        ImGui.EndDisabled();
        if (done)
        {
            slot.DyeableGrouping    = editor.Grouping;
            slot.DyeableKeepShading = editor.KeepShading;
            slot.DyeableEdits       = editor.Edits;
            _session.MarkDirty();
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##studio-dyeable-cancel") || key == DialogKey.Cancel)
            ImGui.CloseCurrentPopup();
        editor.DrawUndo(right);
        ImGui.EndPopup();
    }
}
