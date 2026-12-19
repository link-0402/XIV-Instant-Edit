using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using InstantEdit.Services.Animations;

namespace InstantEdit.Services.Physics;

/// <summary>
/// The local player as the physics builder needs it: its label (You), race, body skeleton with rest poses, the
/// bones of its other skeletons and the body skeleton file the game loaded. <paramref name="PhysicsFiles"/>
/// are the physics files of its body, face, hair, headgear and top skeletons by <see cref="PhysicsSlot"/>
/// (a mod's file by its path on disk, the game's by its game path, empty for none), and
/// <paramref name="PartialBones"/> the bone names of the skeleton each belongs to. The object index is
/// your own character's, for its collection and redraws (in GPose Penumbra redraws your posed copy in
/// its place); everything else is read from the character drawn for you, at <paramref name="ShownObjectIndex"/>.
/// </summary>
internal sealed record PhysicsCharacter(
    int ObjectIndex,
    string Name,
    ushort Race,
    PhysicsSkeleton Skeleton,
    string SkeletonFile,
    IReadOnlyList<string> PhysicsFiles,
    IReadOnlyList<IReadOnlySet<string>> PartialBones,
    int ShownObjectIndex);

/// <summary> A body model the character draws: its model slot, its loaded file, and the parts and shapes it turns on. </summary>
internal sealed record PhysicsDrawnModel(int Slot, string File, uint Attributes, uint Shapes);

/// <summary> What the drawn appearance says about the body's scale: clan (1 to 16), sex, body type and bust size (0 to 100). </summary>
internal readonly record struct PhysicsCustomize(int Clan, bool Female, int BodyType, int BustSize);

/// <summary>
/// The local player's body as the game drew it last frame: the models of its body, hands, legs, feet
/// and accessory slots, and every body bone's place in model space after physics, pose plugins, Customize+ and
/// the bust slider, which all change the pose before the next frame starts. The object index and
/// address are the drawn character's: in GPose, your posed copy. <paramref name="Heads"/> are the models
/// past the gear slots (hair, face, tail or ears), where a measure finds the face by its game path.
/// </summary>
internal sealed record PhysicsBodyCapture(int ObjectIndex, nint Address, PhysicsCharacter Character, IReadOnlyList<PhysicsDrawnModel> Models,
    IReadOnlyDictionary<string, PhysicsFrame> Pose, PhysicsCustomize Customize, IReadOnlyList<PhysicsDrawnModel> Heads);

/// <summary> Reads the local player's skeleton and loaded physics; must run on the framework thread. </summary>
internal static unsafe class PhysicsLiveReader
{
    private const int MaximumPartials = 16;

    /// <summary> The most model slots read past the gear slots, against a draw object with a wild count. </summary>
    private const int MaximumSlots = 32;

    /// <summary> GPose copies the player into this slot, and other posed characters follow it. </summary>
    public const int FirstPosed = 201;

    /// <summary> How many GPose slots Penumbra looks through for a posed copy. </summary>
    private const int PosedSlots = 42;

    /// <summary>
    /// The model slots that can draw the body: body, hands, legs and feet, and the accessories (ears, neck, wrists and rings),
    /// where a body mod may put a part such as a member.
    /// </summary>
    private static readonly int[] ModelSlots = [1, 2, 3, 4, 5, 6, 7, 8, 9];

    /// <summary>
    /// The local player's drawn body and live pose, or why they can't be read. In GPose <paramref name="actor"/>, a GPose
    /// character such as a partner, is read in its place: its skeleton and drawn models (the character facts stay yours).
    /// </summary>
    public static (PhysicsBodyCapture? Capture, string? Problem) ReadBody(IObjectTable objects, bool posing, ushort? actor = null)
    {
        var (character, problem) = ReadLocalPlayer(objects, posing);
        if (character is null || objects.LocalPlayer is not ICharacter local)
            return (null, problem ?? "Your character isn't loaded.");
        var player = posing && actor is >= 200 and var index && objects[index] is ICharacter { Address: not 0 } posed
            ? posed
            : Shown(objects, local, posing);
        var drawObject = ((Character*)player.Address)->GetCharacterBase();
        if (drawObject == null)
            return (null, "Your character isn't visible.");
        // A posed partner is read without ReadLocalPlayer's checks: its skeleton may be mid-redraw.
        var skeleton = drawObject->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount is 0 or > MaximumPartials)
            return (null, "The character's skeleton isn't loaded.");
        var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (pose == null || pose->Skeleton == null)
            return (null, "Your character's pose isn't loaded.");
        var havok = pose->Skeleton;
        var count = havok->Bones.Length;
        // Synced, the model pose holds what physics, pose plugins and Customize+ wrote.
        var model = pose->GetSyncedPoseModelSpace();
        if (count < 1 || havok->Bones.Data == null || model == null || model->Length != count || model->Data == null)
            return (null, "Your character's pose isn't loaded.");
        var frames = new Dictionary<string, PhysicsFrame>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var name = havok->Bones[i].Name.String;
            if (string.IsNullOrEmpty(name))
                continue;
            var bone = AnimationSkeleton.Transform(model->Data[i]);
            frames.TryAdd(name, new PhysicsFrame(bone.Position, bone.Rotation, bone.Scale));
        }

        var models = new List<PhysicsDrawnModel>();
        if (drawObject->Models != null)
            foreach (var slot in ModelSlots)
            {
                if (slot >= drawObject->SlotCount)
                    continue;
                var drawn = drawObject->Models[slot];
                // Gear that hides a slot, like a robe over the legs, keeps its model loaded but undrawn.
                if (drawn == null || drawn->ModelResourceHandle == null || ModelVisibility.IsHiddenGear(drawObject, slot))
                    continue;
                var file = drawn->ModelResourceHandle->FileName.Utf8();
                if (file.Length > 0)
                    models.Add(new PhysicsDrawnModel(slot, Painter.PainterVisibility.NormalizePath(file), drawn->EnabledAttributeIndexMask,
                        drawn->EnabledShapeKeyIndexMask));
            }
        // The slots past the gear: hair, face, tail or ears. Which one is the face only its game path says.
        var heads = new List<PhysicsDrawnModel>();
        if (drawObject->Models != null)
            for (var slot = ModelVisibility.GearSlots; slot < Math.Min(drawObject->SlotCount, MaximumSlots); slot++)
            {
                var drawn = drawObject->Models[slot];
                if (drawn == null || drawn->ModelResourceHandle == null)
                    continue;
                var file = drawn->ModelResourceHandle->FileName.Utf8();
                if (file.Length > 0)
                    heads.Add(new PhysicsDrawnModel(slot, Painter.PainterVisibility.NormalizePath(file), drawn->EnabledAttributeIndexMask,
                        drawn->EnabledShapeKeyIndexMask));
            }
        // The drawn model's appearance: Glamourer changes the bust size there and leaves the character's own as it was.
        ref var customize = ref drawObject->GetModelType() == CharacterBase.ModelType.Human
            ? ref ((Human*)drawObject)->Customize
            : ref ((Character*)player.Address)->DrawData.CustomizeData;
        var look = new PhysicsCustomize(customize.Tribe, customize.Sex == 1, customize.BodyType, customize.BustSize);
        return (new PhysicsBodyCapture(player.ObjectIndex, player.Address, character, models, frames, look, heads), null);
    }

    /// <summary>
    /// The character drawn for you: in GPose the posed copy of your character, the first GPose actor
    /// with your name as Penumbra finds it to redraw in your place, else your character.
    /// </summary>
    public static ICharacter Shown(IObjectTable objects, ICharacter player, bool posing)
    {
        if (!posing)
            return player;
        var index = PosedSlot(slot => objects[FirstPosed + slot] is { } actor ? actor.Name.TextValue : null, player.Name.TextValue);
        return index is { } found && objects[found] is ICharacter { Address: not 0 } posed ? posed : player;
    }

    /// <summary>
    /// The object index of the first GPose actor called <paramref name="name"/>, or null. The list ends
    /// at the first empty slot, as Penumbra reads it.
    /// </summary>
    internal static int? PosedSlot(Func<int, string?> nameAt, string name)
    {
        for (var slot = 0; slot < PosedSlots; slot++)
        {
            var actor = nameAt(slot);
            if (actor is null)
                return null;
            if (string.Equals(actor, name, StringComparison.Ordinal))
                return FirstPosed + slot;
        }
        return null;
    }

    /// <summary> The local player, read from the character drawn for it, or why it can't be read. </summary>
    public static (PhysicsCharacter? Character, string? Problem) ReadLocalPlayer(IObjectTable objects, bool posing)
    {
        if (objects.LocalPlayer is not ICharacter local || local.Address == 0)
            return (null, "Your character isn't loaded.");
        var player = Shown(objects, local, posing);
        var drawObject = ((Character*)player.Address)->GetCharacterBase();
        if (drawObject == null || drawObject->GetModelType() != CharacterBase.ModelType.Human)
            return (null, "Your character isn't using a human body right now.");
        var race = ((Human*)drawObject)->RaceSexId;
        if (GameFiles.GameRaces.Find(race) is null)
            return (null, $"Race c{race:D4} isn't supported.");
        var skeleton = drawObject->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount is 0 or > MaximumPartials)
            return (null, "Your character's skeleton isn't loaded.");

        SkeletonDescriptionResult body = default;
        // The other skeletons' bones, so the builder can draw their swing cones and measure chains on them; the first skeleton naming a bone wins.
        var others = new List<PhysicsBone>();
        // Partial skeleton p is the one physics slot p's file is for.
        var partialBones = new IReadOnlySet<string>[PhysicsSlots.Count];
        Array.Fill(partialBones, new HashSet<string>(StringComparer.Ordinal));
        for (var p = 0; p < skeleton->PartialSkeletonCount; p++)
        {
            var partial = &skeleton->PartialSkeletons[p];
            var pose = partial->GetHavokPose(0);
            hkaSkeleton* havok = pose != null ? pose->Skeleton : null;
            if (havok == null && partial->SkeletonResourceHandle != null)
                havok = partial->SkeletonResourceHandle->HavokSkeleton;
            if (havok == null)
            {
                if (p == 0)
                    return (null, "Your character's body skeleton isn't loaded.");
                continue;
            }
            try
            {
                var description = AnimationSkeleton.Describe(havok);
                var bones = PhysicsSkeleton.Bones(description);
                if (p < PhysicsSlots.Count)
                    partialBones[p] = bones.Select(bone => bone.Name).ToHashSet(StringComparer.Ordinal);
                if (p == 0)
                    body = new SkeletonDescriptionResult(description,
                        partial->SkeletonResourceHandle != null ? partial->SkeletonResourceHandle->FileName.Utf8() : string.Empty);
                else
                    others.AddRange(bones);
            }
            catch (InvalidDataException e)
            {
                if (p == 0)
                    return (null, $"Couldn't read your character's body skeleton: {e.Message}");
            }
        }

        // The module's five physics files: the body's, then the face, hair, headgear and top skeletons'.
        // A mod's file by its path on disk, the game's by its game path.
        var physics = new string[PhysicsSlots.Count];
        Array.Fill(physics, string.Empty);
        var module = drawObject->BonePhysicsModule;
        if (module != null)
            for (var slot = 0; slot < PhysicsSlots.Count; slot++)
                if (module->BonePhysicsResourceHandles[slot].Value is var handle && handle != null)
                    physics[slot] = handle->FileName.Utf8();
        return (new PhysicsCharacter(local.ObjectIndex, Actors.ActorLabels.You, race, PhysicsSkeleton.From(body.Description!, others: others),
            body.File, physics, partialBones, player.ObjectIndex), null);
    }

    private readonly record struct SkeletonDescriptionResult(Models.SkeletonDescription? Description, string File);
}
