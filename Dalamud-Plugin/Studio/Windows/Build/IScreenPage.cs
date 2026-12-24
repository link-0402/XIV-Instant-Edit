using System.Collections.Generic;
using System.Numerics;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>One button in the view strip above the centre.</summary>
internal readonly record struct ScreenView(int Id, string Label, FontAwesomeIcon Icon, string Help);

/// <summary>
/// What a mod window shows inside the shared frame (<see cref="BuildScreen"/>): a new mod being set up
/// (<see cref="DraftPage"/>) or a mod that exists (<see cref="Studio.LivePage"/>). The frame lays out the
/// toolbar, the three panes, the view strip and the status bar, so both look the same; the page fills them.
/// </summary>
internal interface IScreenPage
{
    /// <summary>Per-frame work before anything is drawn. False draws nothing this frame.</summary>
    bool BeginFrame();

    string Title { get; }
    string Subtitle { get; }
    /// <summary>Tooltip on the title, or null for none.</summary>
    string? TitleHelp { get; }
    void OnTitleClicked();
    /// <summary>Width of <see cref="DrawToolbarButtons"/>.</summary>
    float ToolbarButtonsWidth { get; }
    void DrawToolbarButtons();

    IReadOnlyList<ScreenView> Views { get; }
    int ActiveView { get; }
    void SelectView(int id);
    /// <summary>The issue badge over the view button just drawn, if that view has one.</summary>
    void DrawViewBadge(int id);
    /// <summary>Gear dragged from the browser and dropped on the view strip.</summary>
    void OnSubjectDropped(PortSubject subject);

    void DrawLeft();
    void DrawCanvas();
    void DrawInspector();

    /// <summary>The centre width the active view asks for, in pixels: a node view's three columns. 0 takes what the panes leave.</summary>
    float WantedCanvasWidth => 0;

    /// <summary>Tooltip on the Penumbra dot while Penumbra is not available.</summary>
    string PenumbraOffHint { get; }
    IReadOnlyList<PortIssue> Issues { get; }
    string IssueSummary(int errors, int warnings);
    /// <summary>With no problems, <see cref="IssueSummary"/> still says something is missing: shown without the green tick.</summary>
    bool NotReady => false;
    /// <summary>Small indicators after the issues button; may draw nothing.</summary>
    void DrawStatusIndicators();
    /// <summary>The last action's result, cut to the room left before <see cref="StatusRightWidth"/>.</summary>
    (string Text, Vector4 Color)? StatusLine { get; }
    float StatusRightWidth { get; }
    /// <summary>The right end of the status bar; it aligns itself to the right.</summary>
    void DrawStatusRight();

    void DrawPopups();

    /// <summary>Saves the page's pending edits now (the window is closing).</summary>
    void Flush();

    /// <summary>Lets go of what the page listens to: its window is gone for good.</summary>
    void Release() { }
}