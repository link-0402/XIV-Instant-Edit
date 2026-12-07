using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The free camera: flies the game's camera away from the character, in GPose or out of it (/ie cam). The game places its camera
/// around its target every frame, so a hook on the camera's update (enabled only while the free camera is on) moves it to the free
/// camera's spot right after. The game turns its own camera as ever (mouse drag, keys, with the game's own settings), its pitch limits
/// widened to the free camera's, and each frame's turn turns the free camera. Its zoom goes back each frame and its own view before its
/// next update, so the game never works from the free camera's view and never zooms into first person. The moving keys are read on the
/// framework update, before the game reads them, and taken from the game while it has the keyboard, so nothing bound to them fires;
/// Space doesn't fly but is taken too, unless the Timeline plays on it. While Ctrl or Alt is held it doesn't fly, and in GPose takes
/// none, so their shortcuts reach the game. Outside GPose the character stays put, by whatever key or button it is moved: hooks on the
/// game's checks of its controls answer "not pressed" for moving and jumping (<see cref="FreeCameraMotion.TakesControl"/>), while
/// skills, the weapon and targeting stay the game's. Both mouse buttons walk the character from the game's mouse hold update, not
/// a control: a hook there hides the right button while both are down, so the game turns the view as for a left drag
/// (<see cref="FreeCameraMotion.DragButtons"/>). The wheel over the game sets the speed, read from the game's input. Turning it
/// off, Escape outside GPose, or entering or leaving GPose gives the game its camera back as it was.
/// </summary>
internal sealed unsafe partial class FreeCamera : IDisposable
{
    public const string NotLoggedIn = "Log in to fly the camera.";
    public const string InFirstPerson = "Leave first-person view to fly the camera.";

    // Room the game's zoom keeps above its nearest while flying: more than one wheel notch, so the wheel never reaches first person.
    private const float ZoomRoom = 3f;

    private delegate void UpdateDelegate(CameraBase* camera);

    // The game's checks of whether a control is pressed, down, held or released; they return a one-byte bool.
    private delegate byte ControlDelegate(InputData* input, InputId id);

    // The input manager's mouse hold update, once a frame: it sets MouseButtonHoldStateRaw from the drag buttons, 3 with left and
    // right both down, which walks the character. Not in ClientStructs; its prologue, unique in game build 2026.11.03 (2026-11-24).
    private delegate void MouseHoldDelegate(InputManager* manager);
    private const string MouseHoldSignature =
        "40 53 56 48 83 EC 28 48 8B 35 ?? ?? ?? ?? 48 8B D9 48 85 F6 0F 84 ?? ?? ?? ?? 48 8B CE 48 89 7C 24 48 E8";

    // The keys taken from the game while flying. Space doesn't fly; it is taken so the character doesn't jump. Shift stays the game's,
    // so its own shortcuts with it still work.
    private static readonly VirtualKey[] MoveKeys =
        [VirtualKey.W, VirtualKey.A, VirtualKey.S, VirtualKey.D, VirtualKey.SPACE, VirtualKey.Q, VirtualKey.E];

    private readonly IGameInteropProvider interop;
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IKeyState keys;
    private readonly IPluginLog log;
    // One hook per camera update function met; the flown camera's is the one enabled.
    private readonly Dictionary<nint, Hook<UpdateDelegate>> hooks = [];
    private Hook<UpdateDelegate>? hook;
    // The hooks on the game's control checks, made the first time it flies outside GPose; null when they couldn't be made.
    private Hook<ControlDelegate>[]? controlHooks;
    // The hook on the mouse hold update, made with them; null when its signature wasn't found.
    private Hook<MouseHoldDelegate>? mouseHoldHook;
    private bool controlHooksTried;
    private FreeCameraPose pose;
    // The camera flown, whether in GPose, and its zoom mode, angles, pitch limits and zoom when the free camera came on: the zoom goes
    // back every frame, the limits at the end, and the angles and zoom at the end unless the game switched the mode meanwhile.
    private nint camera;
    private bool gposing;
    private CameraZoomMode zoomMode;
    private bool modeSwitched;
    private float distance;
    private float interpDistance;
    private float dirH;
    private float dirV;
    private float dirVMin;
    private float dirVMax;
    // The game's angles after its last update: the next update's change is that frame's turn.
    private float lastDirH;
    private float lastDirV;
    // The zoom the game's camera keeps while flying.
    private float held;
    // The game's own view from its last update, put back before its next one.
    private Vector3 gamePosition;
    private Vector3 gameLookAt;
    private Vector3 gameUp;
    private bool gameViewSaved;
    // Escape stopped the free camera and is still held.
    private bool escapeHeld;
    private bool disposed;

    public FreeCamera(IGameInteropProvider interop, IFramework framework, IClientState clientState, IKeyState keys, IPluginLog log)
    {
        this.interop = interop;
        this.framework = framework;
        this.clientState = clientState;
        this.keys = keys;
        this.log = log;
        framework.Update += Tick;
    }

    /// <summary>Whether the free camera flies the game's camera now.</summary>
    public bool On { get; private set; }

    /// <summary>Whether the Timeline takes Space now, so the free camera leaves it alone.</summary>
    public Func<bool>? SpacePlays { get; set; }

    /// <summary>How fast it flies, in metres a second; Shift goes faster.</summary>
    public float Speed { get; private set; } = FreeCameraMotion.DefaultSpeed;

    /// <summary>Why it can't come on now; null when it can.</summary>
    public string? Blocked
    {
        get
        {
            var active = Active();
            if (!clientState.IsLoggedIn || active == null)
                return NotLoggedIn;
            // Flying from first person would show the character without a head.
            return !clientState.IsGPosing && active->ZoomMode == CameraZoomMode.FirstPerson ? InFirstPerson : null;
        }
    }

    /// <summary>Turns the free camera on at the game camera's spot, or off. Game thread only.</summary>
    public void Toggle()
    {
        if (On)
            Off();
        else
            TurnOn();
    }

    private void TurnOn()
    {
        var active = Active();
        if (disposed || Blocked != null || active == null)
            return;
        var update = (nint)active->CameraBase.VirtualTable->Update;
        if (!hooks.TryGetValue(update, out var found))
        {
            try
            {
                Hook<UpdateDelegate>? created = null;
                created = interop.HookFromAddress<UpdateDelegate>(update, updated => Detour(created!, updated));
                hooks[update] = found = created;
            }
            catch (Exception e)
            {
                log.Warning(e, "Could not hook the camera's update; the free camera stays off.");
                return;
            }
        }
        hook = found;
        camera = (nint)active;
        gposing = clientState.IsGPosing;
        zoomMode = active->ZoomMode;
        modeSwitched = false;
        distance = active->Distance;
        interpDistance = active->InterpDistance;
        dirH = lastDirH = active->DirH;
        dirV = lastDirV = active->DirV;
        dirVMin = active->DirVMin;
        dirVMax = active->DirVMax;
        held = Math.Min(Math.Max(distance, active->MinDistance + ZoomRoom), Math.Max(active->MaxDistance, active->MinDistance));
        gameViewSaved = false;
        pose = FreeCameraMotion.From(active->CameraBase.SceneCamera.Position, active->CameraBase.SceneCamera.LookAtVector);
        On = true;
        hook.Enable();
        if (!gposing)
            EnableControlHooks();
    }

    // Keeps moving and jumping from the game while it flies outside GPose; without the hooks it flies as ever.
    private void EnableControlHooks()
    {
        if (!controlHooksTried)
        {
            controlHooksTried = true;
            var made = new List<Hook<ControlDelegate>>();
            try
            {
                // The game walks from the ...IgnoreGamepadModifier checks, whatever key the moving controls are bound to.
                foreach (var address in new[] { InputData.Addresses.IsInputIdPressed, InputData.Addresses.IsInputIdDown,
                             InputData.Addresses.IsInputIdHeld, InputData.Addresses.IsInputIdReleased,
                             InputData.Addresses.IsInputIdDownIgnoreGamepadModifier, InputData.Addresses.IsInputIdPressedIgnoreGamepadModifier })
                {
                    Hook<ControlDelegate>? created = null;
                    created = interop.HookFromAddress<ControlDelegate>((nint)address.Value, (input, id) => ControlDetour(created!, input, id));
                    made.Add(created);
                }
                controlHooks = [.. made];
            }
            catch (Exception e)
            {
                foreach (var created in made)
                    created.Dispose();
                log.Warning(e, "Could not hook the game's controls; the character still moves while the free camera flies.");
            }
            // On its own: a signature gone stale after a patch leaves the control hooks working.
            try
            {
                mouseHoldHook = interop.HookFromSignature<MouseHoldDelegate>(MouseHoldSignature, MouseHoldDetour);
            }
            catch (Exception e)
            {
                log.Warning(e, "Could not hook the game's mouse hold; both mouse buttons still walk while the free camera flies.");
            }
        }
        if (controlHooks != null)
            foreach (var created in controlHooks)
                created.Enable();
        mouseHoldHook?.Enable();
    }

    private byte ControlDetour(Hook<ControlDelegate> self, InputData* input, InputId id) =>
        On && !gposing && FreeCameraMotion.TakesControl((int)id) ? (byte)0 : self.Original(input, id);

    // The mouse hold update sees the drag buttons without right while both are down, and the game has them back right after.
    private void MouseHoldDetour(InputManager* manager)
    {
        var input = On && !gposing ? UIInputData.Instance() : null;
        if (input == null)
        {
            mouseHoldHook!.Original(manager);
            return;
        }
        var held = input->CurrentMouseDragButtons;
        input->CurrentMouseDragButtons = FreeCameraMotion.DragButtons(held);
        try
        {
            mouseHoldHook!.Original(manager);
        }
        finally
        {
            input->CurrentMouseDragButtons = held;
        }
    }

    /// <summary>Gives the game its camera back where it was; nothing when off.</summary>
    public void Off()
    {
        if (!On)
            return;
        On = false;
        hook?.Disable();
        hook = null;
        if (controlHooks != null)
            foreach (var created in controlHooks)
                created.Disable();
        mouseHoldHook?.Disable();
        // The game's own pitch limits come back on the camera flown while the game still has it, also when GPose ended under it.
        if (GameHas(camera))
        {
            ((Camera*)camera)->DirVMin = dirVMin;
            ((Camera*)camera)->DirVMax = dirVMax;
        }
        // Zoomed or turned behind the free camera: the game's camera goes back to where it was, in the same mode and camera.
        var active = Active();
        if (!modeSwitched && clientState.IsGPosing == gposing && active != null && (nint)active == camera)
        {
            active->Distance = distance;
            active->InterpDistance = interpDistance;
            active->DirH = dirH;
            active->DirV = dirV;
            if (gameViewSaved)
                SetView(active, gamePosition, gameLookAt, gameUp);
        }
        camera = 0;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        framework.Update -= Tick;
        Off();
        foreach (var created in hooks.Values)
            created.Dispose();
        hooks.Clear();
        foreach (var created in controlHooks ?? [])
            created.Dispose();
        controlHooks = null;
        mouseHoldHook?.Dispose();
        mouseHoldHook = null;
    }

    /// <summary>Whether <paramref name="flown"/> is still one of the game's cameras, active or not.</summary>
    private static bool GameHas(nint flown)
    {
        var manager = CameraManager.Instance();
        if (manager == null || flown == 0)
            return false;
        if ((nint)manager->GetActiveCamera() == flown)
            return true;
        foreach (var held in manager->Cameras)
            if ((nint)held.Value == flown)
                return true;
        return false;
    }

    private static Camera* Active()
    {
        var manager = CameraManager.Instance();
        return manager == null ? null : manager->GetActiveCamera();
    }

    private static void SetView(Camera* flown, Vector3 position, Vector3 lookAt, Vector3 up)
    {
        flown->CameraBase.SceneCamera.Position = position;
        flown->CameraBase.SceneCamera.LookAtVector = lookAt;
        flown->CameraBase.SceneCamera.Vector_1 = up;
    }

    // Wraps the game's own update of every camera of its kind: only the flown one, while it is the active one, moves.
    private void Detour(Hook<UpdateDelegate> self, CameraBase* updated)
    {
        if (!On || self != hook || (nint)updated != camera || (nint)Active() != camera)
        {
            self.Original(updated);
            return;
        }
        var flown = (Camera*)updated;
        // The game's update starts from its own view and zoom, not the free camera's.
        if (gameViewSaved)
            SetView(flown, gamePosition, gameLookAt, gameUp);
        flown->Distance = held;
        flown->InterpDistance = held;
        // The game turns as far as the free camera looks, so its turn and the free camera's never part at a limit.
        (flown->DirVMin, flown->DirVMax) = FreeCameraMotion.GameLimits(flown->DirV, pose.Pitch);
        self.Original(updated);
        ref var scene = ref flown->CameraBase.SceneCamera;
        gamePosition = scene.Position;
        gameLookAt = scene.LookAtVector;
        gameUp = scene.Vector_1;
        gameViewSaved = true;
        if (flown->ZoomMode != zoomMode)
        {
            // The game switched between first and third person, which flips its angles: not a turn.
            zoomMode = flown->ZoomMode;
            modeSwitched = true;
        }
        else
            pose = FreeCameraMotion.Turn(pose, flown->DirH - lastDirH, flown->DirV - lastDirV);
        lastDirH = flown->DirH;
        lastDirV = flown->DirV;
        flown->Distance = held;
        flown->InterpDistance = held;
        // Up from the free camera's own view too: the game's leans with its own pitch and would roll the view.
        SetView(flown, pose.Position, FreeCameraMotion.LookAt(pose), FreeCameraMotion.Up(pose));
    }

    // Runs before the game's own update, which reads the keys and then updates the camera.
    private void Tick(IFramework update)
    {
        // The Escape that stopped it stays away from the game until it is let go, or the game would open its menu on it.
        if (escapeHeld)
        {
            escapeHeld = ShortcutKeys.Down(VirtualKey.ESCAPE);
            if (escapeHeld)
                Take(VirtualKey.ESCAPE);
        }
        if (!On)
            return;
        if (clientState.IsGPosing != gposing || (nint)Active() != camera)
        {
            Off();
            return;
        }
        var io = ImGui.GetIO();
        // Escape stops it outside GPose, where it would otherwise open the game's menu; in GPose it leaves GPose as ever.
        if (!gposing && GameHasKeyboard(io) && keys[VirtualKey.ESCAPE])
        {
            Take(VirtualKey.ESCAPE);
            escapeHeld = true;
            Off();
            return;
        }
        // Dalamud gives ImGui the wheel only over its windows, so the wheel over the game is the game's own: the copy without the
        // wheel over the game's windows. One notch a frame at most, whatever its unit.
        var input = UIInputData.Instance();
        if (input != null && !io.WantCaptureMouse)
            Speed = FreeCameraMotion.Speed(Speed, Math.Sign(input->UIFilteredCursorInputs.MouseWheel));
        var seconds = (float)Math.Min(update.UpdateDelta.TotalSeconds, 0.1);
        pose = FreeCameraMotion.Step(pose, Input(io), Speed, seconds);
    }

    /// <summary>
    /// The moving keys held now, taken from the game with Space (unless the Timeline plays on it) so it doesn't act on them too; Shift
    /// stays the game's. None while a window or a text field has the keyboard, another program does, or Ctrl or Alt is held for a
    /// shortcut (outside GPose the keys stay taken then).
    /// </summary>
    private FreeCameraInput Input(ImGuiIOPtr io)
    {
        if (!GameHasKeyboard(io))
            return default;
        var shortcut = ShortcutKeys.Down(VirtualKey.CONTROL) || ShortcutKeys.Down(VirtualKey.MENU);
        if (shortcut && gposing)
            return default;
        var space = SpacePlays?.Invoke() != true;
        foreach (var key in MoveKeys)
            if (space || key != VirtualKey.SPACE)
                Take(key);
        // Outside GPose the game moves the character from these keys with Ctrl or Alt held too, so they stay taken; it doesn't fly.
        if (shortcut)
            return default;
        var up = (ShortcutKeys.Down(VirtualKey.E) ? 1 : 0) - (ShortcutKeys.Down(VirtualKey.Q) ? 1 : 0);
        return new FreeCameraInput(Axis(VirtualKey.W, VirtualKey.S), Axis(VirtualKey.D, VirtualKey.A), up, ShortcutKeys.Down(VirtualKey.SHIFT));
    }

    // The game's window has the keyboard: no window or text field of ours or the game's, and no other program.
    private static bool GameHasKeyboard(ImGuiIOPtr io) =>
        !io.WantCaptureKeyboard && !io.WantTextInput && GameInFront() && !ShortcutKeys.GameTyping();

    // Takes a key held down from the game, so it doesn't act on it this frame.
    private void Take(VirtualKey key)
    {
        if (keys.IsVirtualKeyValid(key) && keys[key])
            keys[key] = false;
    }

    private static float Axis(VirtualKey plus, VirtualKey minus) => (ShortcutKeys.Down(plus) ? 1 : 0) - (ShortcutKeys.Down(minus) ? 1 : 0);

    // The key state is the whole desktop's: only keys pressed into the game's window count.
    private static bool GameInFront()
    {
        var window = GetForegroundWindow();
        return window != 0 && GetWindowThreadProcessId(window, out var process) != 0 && process == (uint)Environment.ProcessId;
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint process);
}
