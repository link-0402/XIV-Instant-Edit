using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace InstantEdit.Services.Actors;

/// <summary>
/// Makes partner actors with the game's own calls: a client battle character copied from your GPose character, named,
/// put on its spot and added to GPose. Addresses are kept as identity keys only; each call looks the object up again and
/// touches it only while its client slot still holds that address. Every member runs on the framework thread.
/// </summary>
internal sealed unsafe class ActorSpawner : IPartnerActors, IDisposable
{
    // GPose copies the player into this slot.
    public const ushort GPoseCharacter = 201;
    private const uint NoSlot = 0xFFFFFFFF;
    private static readonly TimeSpan FrameworkWait = TimeSpan.FromSeconds(2);

    private readonly IFramework _framework;
    private readonly IClientState _clientState;
    private readonly IObjectTable _objects;
    private readonly IPluginLog _log;

    private static readonly DrawDataContainer.WeaponSlot[] WeaponSlots =
        [DrawDataContainer.WeaponSlot.MainHand, DrawDataContainer.WeaponSlot.OffHand, DrawDataContainer.WeaponSlot.System];
    // The characters SetVisible hid, by actor index: the character and draw object it hid, which another actor at the index or a
    // redraw (a new, shown draw object) no longer matches, and the weapons it hid.
    private readonly Dictionary<ushort, (nint Character, nint Drawn, List<nint> Weapons)> _hidden = [];

    public ActorSpawner(IFramework framework, IClientState clientState, IObjectTable objects, IPluginLog log)
    {
        _framework = framework;
        _clientState = clientState;
        _objects = objects;
        _log = log;
        _framework.Update += OnUpdate;
    }

    public event Action? Updated;

    public bool InGPose => _clientState.IsGPosing;

    public string? PlayerName => _objects.LocalPlayer?.Name.TextValue;

    public (SpawnedActor? Actor, string? Problem) Spawn(string name)
    {
        var source = _objects[GPoseCharacter]?.Address ?? 0;
        if (source == 0 || ((GameObject*)source)->DrawObject == null)
            return (null, "Your GPose character isn't loaded yet");

        SpawnedActor actor;
        try
        {
            var manager = ClientObjectManager.Instance();
            if (manager == null)
                return (null, "Could not create partner");
            var slot = manager->CreateBattleCharacter();
            if (slot == NoSlot)
                return (null, "No free actor slots");
            var made = manager->GetObjectByIndex((ushort)slot);
            if (made == null)
                return (null, "Could not create partner");
            actor = new SpawnedActor(slot, made->GameObject.ObjectIndex, (nint)made);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Partner spawn failed: create");
            return (null, "Could not create partner");
        }

        var step = "copy";
        try
        {
            var character = (Character*)actor.Address;
            // The copy onto itself makes Penumbra record the actor as its own parent, so it gets its own identity.
            character->CharacterSetup.CopyFromCharacter((Character*)source, CharacterSetupContainer.CopyFlags.WeaponHiding);
            character->CharacterSetup.CopyFromCharacter(character, CharacterSetupContainer.CopyFlags.None);

            step = "name";
            character->GameObject.SetName(name);

            // The game object's spot, not the draw object's: that one carries your heels offset.
            step = "place";
            var from = (GameObject*)source;
            character->GameObject.Position = from->Position;
            character->GameObject.DefaultPosition = from->Position;
            character->GameObject.Rotation = from->Rotation;
            character->GameObject.DefaultRotation = from->Rotation;

            step = "GPose";
            var events = EventFramework.Instance();
            if (events == null)
                throw new InvalidOperationException("No event framework.");
            events->EventSceneModule.EventGPoseController.AddCharacterToGPose(character);
            return (actor, null);
        }
        catch (Exception e)
        {
            _log.Warning(e, $"Partner spawn failed: {step}");
            Delete(actor);
            return (null, $"Could not spawn partner ({step})");
        }
    }

    /// <summary>Whether the actor's client slot still holds it; the object table may not list an actor made this frame yet.</summary>
    public bool Exists(SpawnedActor actor)
    {
        try { return Held(actor) != null; }
        catch (Exception e)
        {
            _log.Warning(e, "Partner check failed");
            return false;
        }
    }

    public bool ReadyToDraw(SpawnedActor actor)
    {
        var character = Held(actor);
        return character != null && character->GameObject.IsReadyToDraw();
    }

    public void Draw(SpawnedActor actor)
    {
        var character = Held(actor);
        if (character != null)
            character->GameObject.EnableDraw();
    }

    public bool IsDrawn(SpawnedActor actor)
    {
        var character = Held(actor);
        return character != null && character->GameObject.DrawObject != null;
    }

    /// <summary>
    /// Simple Heels copies your GPose character's base draw offset onto a copy of it in the game's frame after the spawn. A
    /// playback that takes your heels off for a sitting clip holds that base below 0, so the partner stood that far under the
    /// floor (0.1172 in game, 2026-11-18). Written directly, as <see cref="Place"/> does: through SetDrawOffset Simple Heels
    /// would keep it as the partner's base.
    /// </summary>
    public void ClearDrawOffset(SpawnedActor actor)
    {
        var character = Held(actor);
        if (character == null || character->GameObject.DrawObject == null)
            return;
        character->GameObject.DrawOffset = default;
        character->GameObject.DrawObject->Object.Position = character->GameObject.Position;
    }

    /// <summary>
    /// Copies your drawn spot and facing onto the actor, its game object and draw object both. The drawn spot, not the
    /// game object's: a sit draws you lower and further back than your object stands. Its height without your draw offset's, as
    /// <see cref="Place"/> takes it (<see cref="PartnerPlacement.Grounded"/>): your heels don't lift the actor off the floor.
    /// </summary>
    public string? MoveToYou(SpawnedActor actor)
    {
        var source = _objects[GPoseCharacter]?.Address ?? 0;
        var you = source == 0 ? null : ((GameObject*)source)->DrawObject;
        if (you == null)
            return "Your GPose character isn't loaded yet";
        var character = Held(actor);
        if (character == null || character->GameObject.DrawObject == null)
            return "Not loaded yet";
        // The defaults too: in GPose the game soon puts an actor back on its default spot. No draw offset: a redraw adds a
        // seated one again, and Live clears it.
        var drawn = character->GameObject.DrawObject;
        character->GameObject.DrawOffset = default;
        var spot = PartnerPlacement.Grounded(you->Object.Position, ((GameObject*)source)->DrawOffset);
        var facing = ((GameObject*)source)->Rotation;
        character->GameObject.Position = spot;
        character->GameObject.DefaultPosition = spot;
        character->GameObject.Rotation = facing;
        character->GameObject.DefaultRotation = facing;
        drawn->Object.Position = spot;
        drawn->Object.Rotation = you->Object.Rotation;
        return null;
    }

    public (Vector3 Offset, float Yaw)? Placement(SpawnedActor actor)
    {
        var source = _objects[GPoseCharacter]?.Address ?? 0;
        var you = source == 0 ? null : ((GameObject*)source)->DrawObject;
        var character = Held(actor);
        if (you == null || character == null || character->GameObject.DrawObject == null)
            return null;
        var yourYaw = ((GameObject*)source)->Rotation;
        var delta = PartnerPlacement.Grounded(character->GameObject.DrawObject->Object.Position, character->GameObject.DrawOffset) -
                    PartnerPlacement.Grounded(you->Object.Position, ((GameObject*)source)->DrawOffset);
        return (PartnerPlacement.ToLocal(delta, yourYaw), character->GameObject.Rotation - yourYaw);
    }

    /// <summary>
    /// Sets the same fields as <see cref="MoveToYou"/>, at an offset from your drawn spot and facing, both without their
    /// draw offset's height (<see cref="PartnerPlacement.Grounded"/>).
    /// </summary>
    public string? Place(SpawnedActor actor, Vector3 offset, float yaw)
    {
        var source = _objects[GPoseCharacter]?.Address ?? 0;
        var you = source == 0 ? null : ((GameObject*)source)->DrawObject;
        if (you == null)
            return "Your GPose character isn't loaded yet";
        var character = Held(actor);
        if (character == null || character->GameObject.DrawObject == null)
            return "Not loaded yet";
        var yourYaw = ((GameObject*)source)->Rotation;
        var spot = PartnerPlacement.Grounded(you->Object.Position, ((GameObject*)source)->DrawOffset) + PartnerPlacement.ToWorld(offset, yourYaw);
        var facing = yourYaw + yaw;
        var drawn = character->GameObject.DrawObject;
        character->GameObject.DrawOffset = default;
        character->GameObject.Position = spot;
        character->GameObject.DefaultPosition = spot;
        character->GameObject.Rotation = facing;
        character->GameObject.DefaultRotation = facing;
        drawn->Object.Position = spot;
        drawn->Object.Rotation = PartnerPlacement.Turn(facing);
        return null;
    }

    /// <summary>Takes the actor out of GPose and deletes it while its slot still holds it; never throws.</summary>
    public void Delete(SpawnedActor actor)
    {
        try
        {
            var character = Held(actor);
            if (character == null)
                return;
            var events = EventFramework.Instance();
            if (events != null)
                events->EventSceneModule.EventGPoseController.RemoveCharacterFromGPose(character);
            ClientObjectManager.Instance()->DeleteObjectByIndex((ushort)actor.Slot, 0);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Partner delete failed");
        }
    }

    public void OnFramework(Action action)
    {
        if (_framework.IsInFrameworkUpdateThread)
            action();
        else
            _framework.RunOnFrameworkThread(action).Wait(FrameworkWait);
    }

    /// <summary>The actor, or null when its client slot no longer holds the recorded address.</summary>
    public bool? Visible(ushort objectIndex)
    {
        var character = CharacterAt(objectIndex);
        return character == null || character->GameObject.DrawObject == null ? null : character->GameObject.DrawObject->IsVisible;
    }

    /// <summary>
    /// Flips the draw object's visible flag, which the game leaves alone until the actor is redrawn (in game, 2026-11-18).
    /// Showing turns back on only the weapons hiding turned off, so one the game hides itself stays hidden. What was hidden is
    /// kept for the character and draw object it was hidden on: another actor at the index, or a redraw, starts over.
    /// </summary>
    public void SetVisible(ushort objectIndex, bool visible)
    {
        var character = CharacterAt(objectIndex);
        if (character == null || character->GameObject.DrawObject == null)
            return;
        if (_hidden.TryGetValue(objectIndex, out var was) && !Hid(character, was))
            _hidden.Remove(objectIndex);
        character->GameObject.DrawObject->IsVisible = visible;
        if (!visible)
        {
            var hidden = _hidden.TryGetValue(objectIndex, out var kept) ? kept.Weapons : [];
            foreach (var slot in WeaponSlots)
            {
                var weapon = character->DrawData.Weapon(slot).DrawData.DrawObject;
                if (weapon != null && weapon->IsVisible)
                {
                    weapon->IsVisible = false;
                    hidden.Add((nint)weapon);
                }
            }
            _hidden[objectIndex] = ((nint)character, (nint)character->GameObject.DrawObject, hidden);
        }
        else if (_hidden.Remove(objectIndex, out var shown))
            ShowWeapons(character, shown.Weapons);
    }

    /// <summary>
    /// Shows again every character <see cref="SetVisible"/> hid that is still there on the draw object it was hidden on, with the
    /// weapons it hid, and forgets them all: the Timeline window closed or the plugin unloads.
    /// </summary>
    public void ShowAll()
    {
        foreach (var (index, hidden) in _hidden)
        {
            try
            {
                var character = CharacterAt(index);
                if (character == null || !Hid(character, hidden))
                    continue;
                character->GameObject.DrawObject->IsVisible = true;
                ShowWeapons(character, hidden.Weapons);
            }
            catch (Exception e)
            {
                _log.Warning(e, "Could not show an actor again");
            }
        }
        _hidden.Clear();
    }

    // Whether `character` is still the one `hidden` hid, on the same draw object.
    private static bool Hid(Character* character, (nint Character, nint Drawn, List<nint> Weapons) hidden) =>
        (nint)character == hidden.Character && character->GameObject.DrawObject != null && (nint)character->GameObject.DrawObject == hidden.Drawn;

    // Turns back on the weapons of `character` among `hidden`.
    private static void ShowWeapons(Character* character, List<nint> hidden)
    {
        foreach (var slot in WeaponSlots)
        {
            var weapon = character->DrawData.Weapon(slot).DrawData.DrawObject;
            if (weapon != null && hidden.Contains((nint)weapon))
                weapon->IsVisible = true;
        }
    }

    private Character* CharacterAt(ushort objectIndex)
    {
        var address = _objects[objectIndex]?.Address ?? 0;
        return address != 0 && ((GameObject*)address)->IsCharacter() ? (Character*)address : null;
    }

    private static Character* Held(SpawnedActor actor)
    {
        var manager = ClientObjectManager.Instance();
        if (manager == null)
            return null;
        var character = manager->GetObjectByIndex((ushort)actor.Slot);
        return (nint)character == actor.Address && character != null ? (Character*)character : null;
    }

    private void OnUpdate(IFramework framework)
    {
        try { Updated?.Invoke(); }
        catch (Exception e) { _log.Warning(e, "Partner update failed"); }
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        // Nothing stays hidden once the plugin is gone.
        if (_hidden.Count == 0)
            return;
        try { OnFramework(ShowAll); }
        catch (Exception e) { _log.Warning(e, "Could not show the hidden actors again"); }
    }
}
