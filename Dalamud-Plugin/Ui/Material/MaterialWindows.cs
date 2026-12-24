using System.Numerics;
using System.Text.Json.Nodes;
using Dalamud.Interface.Windowing;
using InstantEdit.Models;
using InstantEdit.Services.History;
using InstantEdit.Services.Materials;
using InstantEdit.Studio;

namespace InstantEdit.Ui.Material;

/// <summary>
/// The Material windows, one per open material, each with its own temporary-mod preview. A material a
/// window already holds opens there; otherwise a window with nothing to lose (empty, or closed with
/// no unsaved changes) takes it, or a new one opens beside the last.
/// </summary>
internal sealed class MaterialWindows : IDisposable
{
    private const float Cascade = 32f;

    private readonly WindowSystem system;
    private readonly Func<int, MaterialPreviewService> newPreview;
    private readonly Func<int, MaterialPreviewService, MaterialWindow> newWindow;
    private readonly Dictionary<int, MaterialPreviewService> previews = [];
    private readonly List<MaterialWindow> windows = [];
    // Opening happens while the window system draws, so new windows join it on the next frame.
    private readonly List<MaterialWindow> joining = [];
    private MaterialWindow? last;
    // Makes a header button for each window, the ones opened later included; null until set.
    private Func<MaterialWindow, LinkUi.HeaderAction>? headerAction;
    private HistoryUndoFlow? history;

    /// <param name="picker">Picks a row from the character; disposed with the windows.</param>
    public MaterialWindows(WindowSystem system, IEnumerable<int> recordedSlots, Func<int, MaterialPreviewService> newPreview,
        Func<int, MaterialPreviewService, MaterialWindow> newWindow, LookPicker picker)
    {
        this.system = system;
        this.newPreview = newPreview;
        this.newWindow = newWindow;
        Picker = picker;
        // A crash may have left previews of other slots behind; their services take them down at start.
        foreach (var slot in recordedSlots.Prepend(0).Distinct())
            previews[slot] = newPreview(slot);
        // The first window joins the system with AddJoining, like every later one.
        Create();
    }

    /// <summary>Opens a row's material in the window that holds it, a free one, or a new one.</summary>
    public void Open(ResourceView row, ActorView actor, IModFileCopies? copies)
    {
        // A row that can't open says why in the last window; it gets no window of its own.
        if (MaterialWindow.EditBlock(row) != null)
        {
            var shown = last ?? windows[0];
            shown.Open(row, actor, copies);
            shown.BringToFront();
            return;
        }
        var target = windows.FirstOrDefault(window => window.Holds(row))
                     ?? windows.FirstOrDefault(window => window.Free && window.IsOpen)
                     ?? windows.FirstOrDefault(window => window.Free)
                     ?? Create();
        target.Open(row, actor, copies);
        target.BringToFront();
        last = target;
        Opens++;
        foreach (var window in windows)
            window.TourFocus = window == target;
    }

    /// <summary>Materials opened in a window so far, for the tours.</summary>
    public int Opens { get; private set; }

    /// <summary>The window the last material opened in, which the tours point into; null before any opened.</summary>
    public MaterialWindow? Last => Opens > 0 ? last : null;

    /// <summary>Adds a header button to every window, and to each window opened later.</summary>
    public void AddHeaderAction(Func<MaterialWindow, LinkUi.HeaderAction> make)
    {
        headerAction = make;
        foreach (var window in windows)
            window.HeaderActions.Add(make(window));
    }

    /// <summary>Undos started anywhere reach the windows whose file they put back; once.</summary>
    public void AttachHistory(HistoryUndoFlow flow)
    {
        if (history is not null)
            return;
        history = flow;
        flow.Finished += OnHistoryFinished;
    }

    // On the framework thread (the flow posts it there). The window that started the undo is still busy with it and reads its file itself.
    private void OnHistoryFinished(HistoryEntry entry, HistoryRunResult result)
    {
        if (result.Undone == 0)
            return;
        foreach (var window in windows)
            window.FilesRestored();
    }

    /// <summary>Picks a row from the character, from an open window's material where one shows it.</summary>
    public LookPicker Picker { get; }

    /// <summary>Whether an open window shows the row's material (and may write into it on the character).</summary>
    public bool Shows(ResourceView row) => windows.Any(window => window.IsOpen && window.Holds(row));

    /// <summary>The materials open windows show on the object, with their current documents; framework thread.</summary>
    public IReadOnlyList<OpenMaterial> OpenOn(int objectIndex)
        => windows.Select(window => window.Showing(objectIndex)).OfType<OpenMaterial>().ToList();

    /// <summary>Adds windows made while drawing and ends closed windows' jobs; call before the window system draws.</summary>
    public void AddJoining()
    {
        foreach (var window in joining)
            system.AddWindow(window);
        joining.Clear();
        foreach (var window in windows)
            window.PollClosed();
    }

    private MaterialWindow Create()
    {
        var slot = 0;
        while (windows.Any(window => window.Slot == slot))
            slot++;
        if (!previews.TryGetValue(slot, out var preview))
            previews[slot] = preview = newPreview(slot);
        var window = newWindow(slot, preview);
        if (headerAction is { } make)
            window.HeaderActions.Add(make(window));
        if (last?.LastPosition is { } from)
        {
            window.Position = from + new Vector2(Cascade);
            window.PositionCondition = Dalamud.Bindings.ImGui.ImGuiCond.FirstUseEver;
        }
        windows.Add(window);
        joining.Add(window);
        return window;
    }

    /// <summary>The last opened window's state for the XIV Bridge test tool <c>material</c>; framework thread.</summary>
    internal JsonObject TestState(uint? constant)
    {
        var state = (last ?? windows[0]).TestState(constant);
        state["windows"] = windows.Count;
        state["openWindows"] = windows.Count(window => window.IsOpen);
        return state;
    }

    public void Dispose()
    {
        if (history is not null)
            history.Finished -= OnHistoryFinished;
        foreach (var window in windows)
        {
            if (!joining.Contains(window))
                system.RemoveWindow(window);
            window.Dispose();
        }
        foreach (var preview in previews.Values)
            preview.Dispose();
        Picker.Dispose();
    }
}
