using System.Numerics;

namespace InstantEdit.Services.Actors;

/// <summary>How a link's plugin call went.</summary>
internal enum LinkStatus : byte
{
    Applied,
    NotLoaded,
    Missing,
    Failed,
}

/// <summary>A link's plugin call: its status and, when it failed, the plugin's own error code.</summary>
internal readonly record struct LinkOutcome(LinkStatus Status, int Code = 0);

/// <summary>An object's Penumbra assignment: whether an individual one is set, and its collection when it is.</summary>
internal readonly record struct CollectionAssignment(bool IndividualSet, Guid Collection);

/// <summary>An actor the spawner made: its client slot, object index and address, checked each frame to see it still stands.</summary>
internal readonly record struct SpawnedActor(uint Slot, ushort ObjectIndex, nint Address);

/// <summary>The game calls a partner needs. Every member runs on the framework thread.</summary>
internal interface IPartnerActors
{
    /// <summary>Raised once per frame on the framework thread.</summary>
    event Action? Updated;

    /// <summary>Whether GPose is on.</summary>
    bool InGPose { get; }

    /// <summary>Your character's name, or null when there is none.</summary>
    string? PlayerName { get; }

    /// <summary>Makes an actor named <paramref name="name"/> from your GPose character and adds it to GPose: the actor, or null and why not.</summary>
    (SpawnedActor? Actor, string? Problem) Spawn(string name);

    /// <summary>Whether the actor's index still holds the object made for it.</summary>
    bool Exists(SpawnedActor actor);

    /// <summary>Whether the game can draw the actor now.</summary>
    bool ReadyToDraw(SpawnedActor actor);

    void Draw(SpawnedActor actor);

    /// <summary>Whether the actor has its draw object.</summary>
    bool IsDrawn(SpawnedActor actor);

    /// <summary>Takes the actor's draw offset off, so it is drawn on its game object's spot.</summary>
    void ClearDrawOffset(SpawnedActor actor);

    /// <summary>Whether the character at <paramref name="objectIndex"/> is shown; null when it isn't drawn.</summary>
    bool? Visible(ushort objectIndex);

    /// <summary>Shows or hides the character at <paramref name="objectIndex"/> and its weapons.</summary>
    void SetVisible(ushort objectIndex, bool visible);

    /// <summary>Shows again every character <see cref="SetVisible"/> hid that is still there as it was hidden.</summary>
    void ShowAll();

    /// <summary>Puts the actor where your GPose character is drawn, facing its way: why not, or null.</summary>
    string? MoveToYou(SpawnedActor actor);

    /// <summary>The actor's drawn spot and facing relative to your GPose character's, in your frame; null when either isn't drawn.</summary>
    (Vector3 Offset, float Yaw)? Placement(SpawnedActor actor);

    /// <summary>Puts the actor at <paramref name="offset"/> and <paramref name="yaw"/> relative to your GPose character: why not, or null.</summary>
    string? Place(SpawnedActor actor, Vector3 offset, float yaw);

    /// <summary>Gives the actor another name.</summary>
    void Rename(SpawnedActor actor, string name);

    /// <summary>Takes the actor out of GPose and deletes it.</summary>
    void Delete(SpawnedActor actor);

    /// <summary>Runs <paramref name="action"/> on the framework thread: now when already on it.</summary>
    void OnFramework(Action action);
}

/// <summary>Penumbra: the collections and an object's individual assignment.</summary>
internal interface IPartnerCollections
{
    bool Available { get; }

    IReadOnlyList<PartnerLink> List();

    /// <summary>The index of the object Penumbra takes this object's identity from: -1 for no parent; int.MinValue when the parent can't be read or Penumbra isn't loaded (the spawn is refused).</summary>
    int ParentOf(int objectIndex);

    /// <summary>The object's assignment (an empty Guid is Penumbra's None); null when the object can't be read.</summary>
    CollectionAssignment? Current(int objectIndex);

    /// <summary>Sets the object's individual assignment to <paramref name="collection"/>, or removes it when null.</summary>
    LinkOutcome Assign(int objectIndex, Guid? collection, bool allowCreate, bool allowDelete);
}

/// <summary>Glamourer: the designs, applied unlocked so they stay editable in Glamourer.</summary>
internal interface IPartnerLooks
{
    bool Available { get; }

    IReadOnlyList<PartnerLink> List();

    LinkOutcome Apply(int objectIndex, Guid design);

    /// <summary>Unlocks the object's state (if an older build locked it) and reverts it.</summary>
    void Release(int objectIndex);
}

/// <summary>Customize+: the profiles, put on an object as a temporary profile.</summary>
internal interface IPartnerProfiles
{
    bool Available { get; }

    IReadOnlyList<PartnerLink> List();

    /// <summary>Puts <paramref name="profile"/> on the object; the temporary profile's Guid, kept for <see cref="Remove"/>.</summary>
    (LinkOutcome Outcome, Guid? Temporary) Apply(ushort objectIndex, Guid profile);

    void Remove(Guid temporary);
}

/// <summary>
/// What a recording asks of a spawned partner: its preset's Customize+ profile off before it starts, so the bones record
/// unscaled, and back on from the preset's link once it ends. Framework thread.
/// </summary>
internal interface IRecordingProfiles
{
    /// <summary>Takes the profile off the partner at <paramref name="objectIndex"/>; false when that is no partner or it has none on.</summary>
    bool Lift(ushort objectIndex);

    /// <summary>Puts a lifted partner's profile back on; one that can't go back on is listed with the partner's problems.</summary>
    void PutBack(ushort objectIndex);
}
