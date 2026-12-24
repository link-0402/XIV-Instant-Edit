using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using InstantEdit.Services.Actors;
using NativeGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using ObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;

namespace InstantEdit.Services;

/// <summary> What the game has loaded for the actors On Screen lists. </summary>
/// <param name="Signature">Changes with any model, material, texture, skeleton or physics file they use; 0 without a character.</param>
/// <param name="Ready">False while one of them is between draw objects or still loading models.</param>
internal readonly record struct LoadedState(ulong Signature, bool Ready);

/// <summary>
/// Reads which resources the game has loaded on the player, what the player owns and GPose's actors. No event covers
/// every way they change (gear changed in game, files that finish loading late, a summoned minion, a zone change), so
/// On Screen compares this with what it read when it made its list. It only follows pointers, so it can run a few times
/// a second. Main thread only.
/// </summary>
internal static unsafe class LoadedResources
{
    public static LoadedState Read(bool gposing)
    {
        var manager = GameObjectManager.Instance();
        if (manager == null)
            return default;
        var objects = manager->Objects.IndexSorted;
        var player = objects[0].Value;
        if (player == null)
            return new LoadedState(0, true);

        var hash = new Hash();
        var ready = true;
        // Penumbra lists the same actors: you, your minion, what you own among the networked objects, and GPose's.
        Add(player, ref hash, ref ready);
        if (objects[1].Value != null)
            Add(objects[1].Value, ref hash, ref ready);
        for (var i = 2; i < YourCopy.First; i += 2)
            if (objects[i].Value is var owned && owned != null && owned->OwnerId == player->EntityId)
                Add(owned, ref hash, ref ready);
        if (gposing)
            for (var i = YourCopy.First; i < YourCopy.First + YourCopy.Slots; i++)
                if (objects[i].Value != null)
                    Add(objects[i].Value, ref hash, ref ready);
        return new LoadedState(hash.Value, ready);
    }

    private static void Add(NativeGameObject* actor, ref Hash hash, ref bool ready)
    {
        hash.Add((nint)actor);
        hash.Add(actor->ObjectIndex);
        var drawObject = actor->DrawObject;
        if (drawObject == null)
        {
            ready = false;
            return;
        }
        if (drawObject->Object.GetObjectType() != ObjectType.CharacterBase)
            return;
        var character = (CharacterBase*)drawObject;
        Add(character, ref hash, ref ready);
        foreach (var child in drawObject->Object.ChildObjects)
            if (child->GetObjectType() == ObjectType.CharacterBase && ((CharacterBase*)child)->GetModelType() == CharacterBase.ModelType.Weapon)
                Add((CharacterBase*)child, ref hash, ref ready);
    }

    private static void Add(CharacterBase* character, ref Hash hash, ref bool ready)
    {
        hash.Add((nint)character);
        // Set while a slot's model or its files are still on their way.
        ready &= character->HasModelInSlotLoaded == 0 && character->HasModelFilesInSlotLoaded == 0;
        var human = character->GetModelType() == CharacterBase.ModelType.Human;
        for (var slot = 0; slot < character->SlotCount; slot++)
        {
            if (character->IMCArray != null)
                hash.Add((ResourceHandle*)character->IMCArray[slot]);
            var model = character->Models == null ? null : character->Models[slot];
            if (model == null || model->ModelResourceHandle == null)
            {
                hash.Add(0);
                continue;
            }
            hash.Add((ResourceHandle*)model->ModelResourceHandle);
            // On Screen leaves out gear that other gear hides.
            if (human && slot < ModelVisibility.GearSlots)
                hash.Add(ModelVisibility.IsDrawn(model) ? 1 : 2);
            for (var i = 0; model->Materials != null && i < model->MaterialCount; i++)
                if (model->Materials[i] != null)
                    Add(model->Materials[i]->MaterialResourceHandle, ref hash);
        }

        var skeleton = character->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletons == null)
            return;
        var physics = character->BonePhysicsModule;
        for (var i = 0; i < skeleton->PartialSkeletonCount; i++)
        {
            hash.Add((ResourceHandle*)skeleton->PartialSkeletons[i].SkeletonResourceHandle);
            // A redraw loads the physics files about half a second after the rest.
            if (physics != null && i < physics->BonePhysicsResourceHandles.Length)
                hash.Add((ResourceHandle*)physics->BonePhysicsResourceHandles[i].Value);
        }
    }

    private static void Add(MaterialResourceHandle* material, ref Hash hash)
    {
        hash.Add((ResourceHandle*)material);
        if (material == null || material->Textures == null)
            return;
        for (var i = 0; i < material->TextureCount; i++)
            hash.Add((ResourceHandle*)material->Textures[i].TextureResourceHandle);
    }

    private struct Hash
    {
        public ulong Value;

        public void Add(long value)
            => Value = (BitOperations.RotateLeft(Value, 5) ^ (ulong)value) * 0x9E3779B97F4A7C15 + 1;

        // Its id (the path's CRC) too: the game reuses the memory of unloaded files.
        public void Add(ResourceHandle* handle)
        {
            Add((nint)handle);
            if (handle != null)
                Add((long)handle->Id);
        }
    }
}

/// <summary>
/// Decides when On Screen's list has to be made again: once what the game has loaded differs from what the list was
/// made of, or a mod setting changed, and things have settled. Never waits longer than <see cref="MaxWaitMs"/>, so
/// steady changes can't hold the list back.
/// </summary>
internal sealed class SnapshotFreshness
{
    /// <summary> How often the loaded resources are compared. </summary>
    public const long SampleMs = 250;

    /// <summary> How long they must stay the same before the list is made. </summary>
    public const long SettleMs = 250;

    /// <summary> The longest a needed refresh waits for things to settle. </summary>
    public const long MaxWaitMs = 2000;

    private ulong _seen;
    private long _changedAt, _staleSince = -1;
    private bool _asked;

    /// <summary> Whether to refresh now. </summary>
    /// <param name="captured">The signature the list was made of; null when it has none.</param>
    /// <param name="asked">Something the signature doesn't show changed since the last sample.</param>
    public bool Due(long now, LoadedState live, ulong? captured, bool asked)
    {
        if (asked)
        {
            _asked = true;
            _changedAt = now;
        }
        if (live.Signature == captured && !_asked)
        {
            _staleSince = -1;
            return false;
        }
        if (_staleSince < 0 || live.Signature != _seen)
        {
            _changedAt = now;
            if (_staleSince < 0)
                _staleSince = now;
        }
        _seen = live.Signature;
        if (!(live.Ready && now - _changedAt >= SettleMs) && now - _staleSince < MaxWaitMs)
            return false;
        _staleSince = -1;
        _asked = false;
        return true;
    }
}
