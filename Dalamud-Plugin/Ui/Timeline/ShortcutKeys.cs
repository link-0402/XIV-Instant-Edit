using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The Timeline's shortcut keys. Real key presses don't always reach ImGui: in GPose the game's key
/// state had C and Q down while ImGui never saw them, and Q lowered the camera instead. So a key also
/// counts when the game's key state has it, and a key taken from there is cleared so the game doesn't
/// act on it as well. Clearing it while drawing is too late, though: the game has already acted on it
/// that frame (each arrow repeat still turned the GPose camera). So while a Timeline window has the
/// keyboard (<see cref="Claim"/>), the shortcut keys are taken from the game's state at the start of the
/// next game frame, before the camera reads them, and kept for the draw.
/// </summary>
internal sealed partial class ShortcutKeys : IDisposable
{
    private readonly IKeyState keys;
    private readonly IFramework framework;
    // Keys a shortcut has asked about: the ones taken from the game while a window has the keyboard,
    // each only while Ctrl is down (true), up (false) or either way (null), as its shortcut needs.
    private readonly Dictionary<VirtualKey, bool?> watched = [];
    // Keys taken from the game's state at the start of this game frame, for this frame's draw.
    private readonly HashSet<VirtualKey> taken = [];
    // Keys that were pressed and are still held down: their key repeats aren't new presses.
    private readonly HashSet<VirtualKey> held = [];
    // Keys TakeFromGame took that are still held down.
    private readonly HashSet<VirtualKey> gameHeld = [];
    private int frame = -1;
    private bool claimed;
    // The only keys taken next frame while no window has the keyboard (<see cref="ClaimOnly"/>); null when none are.
    private HashSet<VirtualKey>? claimedOnly;

    public ShortcutKeys(IKeyState keys, IFramework framework)
    {
        this.keys = keys;
        this.framework = framework;
        framework.Update += Take;
    }

    public bool Ctrl => ImGui.GetIO().KeyCtrl || Down(VirtualKey.CONTROL);
    public bool Shift => ImGui.GetIO().KeyShift || Down(VirtualKey.SHIFT);
    public bool Alt => ImGui.GetIO().KeyAlt || Down(VirtualKey.MENU);

    public void Dispose() => framework.Update -= Take;

    /// <summary>
    /// A window has the keyboard this frame; the next game frame takes the shortcut keys from the game.
    /// Key handlers call it each frame, where they tell ImGui they want the keyboard.
    /// </summary>
    public void Claim() => claimed = true;

    /// <summary>
    /// No window has the keyboard, but these keys are shortcuts this frame (on the posed character): the next game frame takes
    /// only them from the game, and none while Ctrl or Alt is down. Every other key, Escape and the camera's included, stays the game's.
    /// Several callers in one frame add up.
    /// </summary>
    public void ClaimOnly(IReadOnlyCollection<VirtualKey> only) => (claimedOnly ??= []).UnionWith(only);

    /// <summary> Whether <paramref name="binding"/> went down this frame, with exactly its modifiers held. </summary>
    public bool Pressed(KeyBinding binding) =>
        Ctrl == binding.Ctrl && Shift == binding.Shift && Alt == binding.Alt &&
        Pressed(Dalamud.Interface.Utility.ImGuiHelpers.VirtualKeyToImGuiKey(binding.Key), binding.Key, ctrl: binding.Ctrl);

    /// <summary>
    /// The undo and redo keys of the windows outside the Timeline: true for Ctrl+Z, false for Ctrl+Y and Ctrl+Shift+Z, null while neither
    /// was pressed, text is typed, a control is held or a popup is open.
    /// </summary>
    public bool? UndoRedo()
    {
        if (ImGui.GetIO().WantTextInput || ImGui.IsAnyItemActive() || ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            return null;
        if (Ctrl && Pressed(ImGuiKey.Z, VirtualKey.Z, ctrl: true))
            return !Shift;
        return Ctrl && Pressed(ImGuiKey.Y, VirtualKey.Y, ctrl: true) ? false : null;
    }

    /// <summary> A key held down now that a binding can use (no mouse button, modifier or Escape); null for none. </summary>
    internal static VirtualKey? BindableDown() =>
        Enum.GetValues<VirtualKey>().Where(key => key is not (VirtualKey.NO_KEY or VirtualKey.LBUTTON or VirtualKey.RBUTTON or VirtualKey.CANCEL
                or VirtualKey.MBUTTON or VirtualKey.XBUTTON1 or VirtualKey.XBUTTON2 or VirtualKey.SHIFT or VirtualKey.CONTROL or VirtualKey.MENU
                or VirtualKey.ESCAPE or VirtualKey.LWIN or VirtualKey.RWIN or VirtualKey.LSHIFT or VirtualKey.RSHIFT or VirtualKey.LCONTROL
                or VirtualKey.RCONTROL or VirtualKey.LMENU or VirtualKey.RMENU))
            .Cast<VirtualKey?>().FirstOrDefault(key => Down(key!.Value));

    /// <summary>
    /// On the framework update while nothing draws (the UI hidden): takes the key from the game's state so the game doesn't act on it, and
    /// whether it went down now; the game's repeats of it held aren't new presses.
    /// </summary>
    public bool TakeFromGame(VirtualKey virtualKey)
    {
        if (!Down(virtualKey))
            gameHeld.Remove(virtualKey);
        if (!keys.IsVirtualKeyValid(virtualKey) || !keys[virtualKey])
            return false;
        keys[virtualKey] = false;
        return gameHeld.Add(virtualKey);
    }

    /// <summary> Takes a key from the game while a window has the keyboard, though no shortcut uses it. </summary>
    public void Hold(VirtualKey virtualKey) => watched.TryAdd(virtualKey, null);

    /// <summary> Forgets released keys, once a frame; the Timeline calls it every frame it draws. </summary>
    public void Refresh()
    {
        var now = ImGui.GetFrameCount();
        if (now == frame)
            return;
        frame = now;
        held.RemoveWhere(key => !Down(key));
    }

    /// <summary>
    /// Whether the key went down this frame (with <paramref name="repeat"/>, also its key repeats).
    /// <paramref name="ctrl"/> is whether its shortcut needs Ctrl down or up; null takes it either way.
    /// </summary>
    public bool Pressed(ImGuiKey key, VirtualKey virtualKey, bool repeat = false, bool? ctrl = null)
    {
        Refresh();
        // A caller that names the Ctrl it needs wins over one that doesn't.
        if (!watched.TryGetValue(virtualKey, out var need) || need == null)
            watched[virtualKey] = ctrl;
        if (ImGui.IsKeyPressed(key, repeat))
        {
            // The game's own repeats of this held key aren't new presses.
            held.Add(virtualKey);
            return true;
        }
        if (!taken.Remove(virtualKey))
        {
            // Keys typed into the game's chat are the game's, not shortcuts.
            if (!keys.IsVirtualKeyValid(virtualKey) || !keys[virtualKey] || GameTyping())
                return false;
            keys[virtualKey] = false;
        }
        // The game sets the key again on each key repeat, so clearing it never hides a new press.
        return held.Add(virtualKey) || repeat;
    }

    // Runs before the game's own update, which is where the GPose camera reads the keys.
    private void Take(IFramework _)
    {
        taken.Clear();
        var only = claimedOnly;
        claimedOnly = null;
        if (!claimed)
        {
            if (only != null && !GameTyping() && !Down(VirtualKey.CONTROL) && !Down(VirtualKey.MENU))
                foreach (var key in only)
                {
                    if (!keys.IsVirtualKeyValid(key) || !keys[key])
                        continue;
                    keys[key] = false;
                    taken.Add(key);
                }
            return;
        }
        claimed = false;
        if (GameTyping())
            return;
        var ctrl = Down(VirtualKey.CONTROL);
        foreach (var (key, need) in watched)
        {
            // A key whose shortcut won't fire with this Ctrl is the game's (a plain C or Z in GPose).
            if (need is { } wanted && wanted != ctrl || !keys.IsVirtualKeyValid(key) || !keys[key])
                continue;
            keys[key] = false;
            taken.Add(key);
        }
    }

    /// <summary> Whether the key is held down now, wherever the keyboard is. </summary>
    internal static bool Down(VirtualKey key) => (GetAsyncKeyState((int)key) & 0x8000) != 0;

    /// <summary> In GPose, no window is focused and no game text field has the keyboard. Game thread only. </summary>
    internal static bool GameHasKeyboardInGPose() =>
        GameMain.IsInGPose() && !ImGui.IsWindowFocused(ImGuiFocusedFlags.AnyWindow) && !GameTyping();

    /// <summary> As <see cref="GameHasKeyboardInGPose"/>, or the window being drawn has the focus (the bones overlay after a drag). </summary>
    internal static bool GameOrThisHasKeyboardInGPose() =>
        GameMain.IsInGPose() && (!ImGui.IsWindowFocused(ImGuiFocusedFlags.AnyWindow) || ImGui.IsWindowFocused()) && !GameTyping();

    /// <summary> A game text field (chat, a search box) has the keyboard. Game thread only. </summary>
    internal static unsafe bool GameTyping()
    {
        var module = RaptureAtkModule.Instance();
        return module != null && module->AtkModule.IsTextInputActive();
    }

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int key);
}
