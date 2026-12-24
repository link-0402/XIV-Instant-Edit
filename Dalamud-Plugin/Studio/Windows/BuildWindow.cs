using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows.Build;
using InstantEdit.Studio.Windows.Studio;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows;

/// <summary>
/// A mod window: the shared frame (<see cref="BuildScreen"/>) with a new mod being set up in it
/// (<see cref="DraftPage"/>, kept in the settings while the window is closed) or a mod that exists
/// (<see cref="LivePage"/>, every change written into the mod as it is made; see <see cref="ModSync"/>).
/// There is one draft window; each open mod has a window of its own.
/// </summary>
internal sealed class BuildWindow : LinkUi.ToolWindow, IDisposable
{
    private const string DraftTitle = "Build a mod";

    private readonly StudioHost _host;
    private readonly IScreenPage _page;
    private readonly BuildScreen _screen;
    private readonly ModEditor? _editor;
    private readonly string _windowId;
    private bool _placing;
    private bool _fitHoldsEscape;

    /// <summary>Whether the window shows a mod that exists (not the draft).</summary>
    public bool ShowsMod => _editor != null;

    /// <summary>The open mod's editor. The draft window has none.</summary>
    public ModEditor Editor => _editor ?? throw new InvalidOperationException("The draft window shows no mod.");

    /// <summary>
    /// A mod window's id: the folder it was opened from, so ImGui remembers its size per mod. It stays
    /// when Penumbra renames the folder; <see cref="StudioHost"/> numbers a later window opened at the
    /// old folder so the two never share one.
    /// </summary>
    internal string WindowId => _windowId;

    /// <summary>
    /// Where the window was last drawn, so the mod a clean build makes can open in its place. The size is
    /// unscaled, as <see cref="Window.Size"/> takes it.
    /// </summary>
    public Vector2 LastPosition { get; private set; }
    public Vector2 LastSize { get; private set; } = new(1280, 760);

    /// <summary>The window of the modpack being built.</summary>
    public static BuildWindow ForDraft(StudioHost host, TextureThumbnailCache thumbnails)
        => new(host, null, "build", null, _ => new DraftPage(host, thumbnails));

    /// <summary>The window of an open mod, first shown at <paramref name="position"/>.</summary>
    public static BuildWindow ForMod(StudioHost host, ModEditor editor, TextureThumbnailCache thumbnails, Vector2 position, string windowId)
        => new(host, editor, windowId, position, window => new LivePage(host, editor, thumbnails, windowId, () => window.IsOpen = false));

    private BuildWindow(StudioHost host, ModEditor? editor, string windowId, Vector2? position, Func<BuildWindow, IScreenPage> page)
        : base(Title(editor, windowId), ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        _host     = host;
        _editor   = editor;
        _windowId = windowId;

        Size            = new Vector2(1280, 760);
        SizeCondition   = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(900, 500) };
        if (position is { } at)
        {
            Position          = at;
            PositionCondition = ImGuiCond.FirstUseEver;
        }

        IsOpen  = editor != null;   // an open mod shows at once; the draft when asked for
        _page   = page(this);
        _screen = new BuildScreen(host, _page);
    }

    /// <summary>The window's title with its ImGui id: the draft's own, or the mod's name and its folder.</summary>
    private static string Title(ModEditor? editor, string windowId)
        => editor == null ? $"{DraftTitle}###ie-build" : $"{editor.Name}###ie-mod:{windowId}";

    public void Dispose() => _page.Release();

    public override void OnClose()
    {
        _page.Flush();   // the builder's edits go into the replacements first, then the editor saves them
        _editor?.Flush();
        DyeableBuild.Clear();   // the dyeable analyses are found again when needed
    }

    /// <summary>
    /// Puts the window at <paramref name="position"/> with <paramref name="size"/> (unscaled) the next time
    /// it is drawn, once: the new mod's window taking the builder's place after a clean build.
    /// </summary>
    public void PlaceOnce(Vector2 position, Vector2 size)
    {
        Position          = position;
        PositionCondition = ImGuiCond.Always;
        Size              = size;
        SizeCondition     = ImGuiCond.Always;
        _placing          = true;
    }

    protected override void OnPostDraw()
    {
        if (!_placing)
            return;
        _placing          = false;
        PositionCondition = ImGuiCond.FirstUseEver;
        SizeCondition     = ImGuiCond.FirstUseEver;
    }

    protected override void OnPreDraw()
        => WindowName = Title(_editor, _windowId);

    protected override void DrawContent()
    {
        if (_editor is { Session.Project: null })
            return;
        // Nothing here may change a mod whose folder is on its way out.
        if (_editor is { } deleting && _host.Jobs.Deletes(deleting.Project.FolderPath))
        {
            ImGui.TextUnformatted("Deleting the mod.");
            return;
        }

        // The whole window, not the content below the header.
        var window   = ImGuiP.GetCurrentWindow().RootWindow;
        LastPosition = window.Pos;
        if (!IsCollapsed)  // a folded window's size is only its header
            LastSize = window.Size / ImGuiHelpers.GlobalScale;
        Theme.TileScale = Math.Clamp(_host.Configuration.TileScale, 0.75f, 1.6f);
        FileDrop.BeginExternalSource();
        _screen.Draw();
        // Escape answers a dialog or the Fit to model popup and drops a wire held on a node view; it must not also close the window,
        // also once the popup has closed on that press: the close key stays off until Escape is let go.
        if (_page is DraftPage { Session.PendingDyeableFit: not null } || Nodes.NodeCanvas.WireHeldFrame == ImGui.GetFrameCount()
            || Confirm.KeysFrame == ImGui.GetFrameCount())
            _fitHoldsEscape = true;
        else if (!ImGui.IsKeyDown(ImGuiKey.Escape))
            _fitHoldsEscape = false;
        RespectCloseHotkey = !_fitHoldsEscape;
    }
}
