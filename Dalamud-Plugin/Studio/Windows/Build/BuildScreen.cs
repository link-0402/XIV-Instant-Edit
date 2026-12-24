using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// The frame every mod window shares, new or existing: three regions under a toolbar, above a status bar:
///   left   – the mod and what is in it;
///   middle – a view switcher and the active view;
///   right  – the inspector for whatever the view has selected.
/// Both dividers are draggable, and their widths are shared by every mod window. What goes in each region
/// comes from the page: <see cref="DraftPage"/> for a new mod, <see cref="Studio.LivePage"/> for one that exists.
/// </summary>
internal sealed class BuildScreen
{
    private readonly StudioHost _host;
    private readonly IScreenPage _page;
    private bool _penumbraAvailable;

    public BuildScreen(StudioHost host, IScreenPage page)
    {
        _host = host;
        _page = page;
    }

    public void Draw()
    {
        if (!_page.BeginFrame())
            return;
        _penumbraAvailable = _host.PenumbraIpc.IsAvailable;

        DrawToolbar();

        float statusH = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y;
        float bodyH   = ImGui.GetContentRegionAvail().Y - statusH;
        DrawBody(bodyH);
        DrawStatusBar();

        _page.DrawPopups();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Toolbar
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawToolbar()
    {
        using (LinkUi.Fonts.Title())
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(_page.Title);
        }
        if (ImGui.IsItemClicked())
            _page.OnTitleClicked();
        if (_page.TitleHelp is { } help)
            Lu.Tooltip(help);
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Faint, _page.Subtitle);

        Lu.AlignRight(_page.ToolbarButtonsWidth);
        _page.DrawToolbarButtons();

        ImGui.Spacing();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Body: contents | view | inspector
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawBody(float height)
    {
        var cfg   = _host.Configuration;
        float total = ImGui.GetContentRegionAvail().X;
        float split = Theme.SplitterWidth;
        float minW  = Theme.S(Theme.MinPaneWidth);

        // A node view asks for the room of three columns: the inspector is shown narrower by what is
        // missing, and its saved width stays as it is.
        float wanted = _page.WantedCanvasWidth;
        var (leftW, _, inspectorW) = NodeFit.Widths(total, Theme.S(cfg.BrowserWidth), Theme.S(cfg.InspectorWidth), wanted, minW, split);

        if (ImGui.BeginChild("##Left", new Vector2(leftW, height), true))
            _page.DrawLeft();
        ImGui.EndChild();
        TourMark(TourTargetIds.BuildLeft);

        // While a divider is dragged its width is written through every frame (the next frame
        // reads it back from the config) and saved once the drag ends. Only while dragging:
        // otherwise shrinking the window would clamp and permanently overwrite the widths.
        ImGui.SameLine(0, 0);
        bool released = Lu.Splitter("##SplitLeft", ref leftW, minW, total - inspectorW - minW - split * 2, height, vertical: true);
        ImGui.SameLine(0, 0);
        if (ImGui.IsItemActive() || released)
            cfg.BrowserWidth = leftW / Theme.S(1);
        if (released)
            cfg.Save();

        float middleW = total - leftW - inspectorW - split * 2;
        ImGui.BeginGroup();
        DrawViewStrip(middleW);
        if (ImGui.BeginChild("##Canvas", new Vector2(middleW, height - ImGui.GetFrameHeightWithSpacing()), true))
            _page.DrawCanvas();
        ImGui.EndChild();
        ImGui.EndGroup();
        // With the views above it, which the tour names.
        TourMark(TourTargetIds.BuildCanvas);

        ImGui.SameLine(0, 0);
        // Saved only when the divider really moved: a click on it while the inspector is shown
        // narrower must not save the narrow width. It stops where three columns would no longer fit.
        float shownW = inspectorW;
        released = Lu.Splitter("##SplitRight", ref inspectorW, minW, NodeFit.MaxInspector(total, leftW, wanted, minW, split), height, vertical: true, invert: true);
        ImGui.SameLine(0, 0);
        if (ImGui.IsItemActive() || released)
            cfg.InspectorWidth = NodeFit.SavedInspector(Theme.S(cfg.InspectorWidth), shownW, inspectorW) / Theme.S(1);
        if (released)
            cfg.Save();

        if (ImGui.BeginChild("##Inspector", new Vector2(inspectorW, height), true))
            _page.DrawInspector();
        ImGui.EndChild();
        TourMark(TourTargetIds.BuildInspector);
    }

    /// <summary>The view switcher above the centre, as a segmented strip so a view can carry an issue count.</summary>
    private void DrawViewStrip(float width)
    {
        var views = _page.Views;
        float spacing = ImGui.GetStyle().ItemSpacing.X * 0.5f;
        float tabW = (width - spacing * (views.Count - 1)) / views.Count;

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(spacing, ImGui.GetStyle().ItemSpacing.Y));
        for (int i = 0; i < views.Count; i++)
        {
            var view = views[i];
            bool active = _page.ActiveView == view.Id;
            if (i > 0) ImGui.SameLine();

            ImGui.PushStyleColor(ImGuiCol.Button,        active ? Theme.Accent with { W = 0.45f } : Theme.Band);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Theme.Accent with { W = active ? 0.55f : 0.25f });
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  Theme.Accent with { W = 0.65f });
            ImGui.PushStyleColor(ImGuiCol.Text,          active ? new Vector4(1, 1, 1, 1) : Theme.Muted);
            bool clicked = Dalamud.Interface.Components.ImGuiComponents.IconButtonWithText(view.Icon, $"{view.Label}##view{i}", new Vector2(tabW, 0));
            ImGui.PopStyleColor(4);
            Lu.Tooltip(view.Help);
            if (clicked)
                _page.SelectView(view.Id);

            // Gear dragged from the browser can be dropped on any of the strip's buttons.
            if (SubjectDrop.Target() is { } dropped)
                _page.OnSubjectDropped(dropped);

            _page.DrawViewBadge(view.Id);
        }
        ImGui.PopStyleVar();
    }

    /// <summary>Marks the item just drawn for the tours, in the draft's window only: the tour lives there.</summary>
    private void TourMark(string id)
    {
        if (_page is DraftPage)
            TourTargets.Mark(id);
    }

    /// <summary>A small count bubble in the top-right corner of the button just drawn: its errors, else its warnings.</summary>
    internal static void DrawCountBadge(int errors, int warnings)
    {
        if (errors + warnings == 0)
            return;

        var color = errors > 0 ? Theme.Bad : Theme.Warn;
        var text  = (errors > 0 ? errors : warnings).ToString();
        var max   = ImGui.GetItemRectMax();
        var min   = ImGui.GetItemRectMin();
        var size  = ImGui.CalcTextSize(text);
        float r   = MathF.Max(size.X, size.Y) * 0.5f + Theme.S(3);
        var center = new Vector2(max.X - r - Theme.S(4), (min.Y + max.Y) * 0.5f);

        var draw = ImGui.GetWindowDrawList();
        draw.AddCircleFilled(center, r, ImGui.GetColorU32(color));
        draw.AddText(center - size * 0.5f, ImGui.GetColorU32(new Vector4(0.08f, 0.08f, 0.1f, 1f)), text);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Status bar
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawStatusBar()
    {
        ImGui.Separator();

        // Penumbra
        Lu.Icon(FontAwesomeIcon.Circle, _penumbraAvailable ? Theme.Good : Theme.Bad);
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(_penumbraAvailable ? Theme.Muted : Theme.Bad, _penumbraAvailable ? "Penumbra" : "Penumbra unavailable");
        Lu.Tooltip(_penumbraAvailable
            ? $"Connected. {(_host.GameData.IsItemCacheReady ? $"{_host.GameData.CacheCount} items cached." : "")}"
            : _page.PenumbraOffHint);

        // Issues
        ImGui.SameLine(0, Theme.S(18));
        // Counted as the list shows them: one problem on many models is one line.
        int errors   = PortValidator.Count(_page.Issues, Severity.Error);
        int warnings = PortValidator.Count(_page.Issues, Severity.Warning);

        var issueColor = errors > 0 ? Theme.Bad : warnings > 0 ? Theme.Warn : _page.NotReady ? Theme.Muted : Theme.Good;
        var issueIcon  = errors > 0 ? FontAwesomeIcon.TimesCircle : warnings > 0 ? FontAwesomeIcon.ExclamationTriangle
                       : _page.NotReady ? FontAwesomeIcon.InfoCircle : FontAwesomeIcon.CheckCircle;

        ImGui.PushStyleColor(ImGuiCol.Text, issueColor);
        ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
        bool open = Dalamud.Interface.Components.ImGuiComponents.IconButtonWithText(issueIcon, _page.IssueSummary(errors, warnings));
        ImGui.PopStyleColor(2);
        Lu.Tooltip("Show all problems");
        if (open)
            ImGui.OpenPopup(Panels.IssueList.PopupId);

        _page.DrawStatusIndicators();

        // Last action result, cut to the room left before the right end.
        if (_page.StatusLine is { } line)
        {
            ImGui.SameLine(0, Theme.S(18));
            float room = ImGui.GetContentRegionMax().X - _page.StatusRightWidth - ImGui.GetCursorPosX() - Theme.S(18);
            if (room > Theme.S(40))
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(line.Color, ResourceStyle.Fit(line.Text, room));
                Lu.Tooltip(line.Text);
            }
        }

        _page.DrawStatusRight();
    }
}