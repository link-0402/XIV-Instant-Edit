using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.Havok.Animation.Playback.Control.Default;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;
using Lumina.Excel.Sheets;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>
/// The actor a Timeline workspace's playback acts on. <paramref name="GPose"/> is the one it plays on and that
/// <see cref="AnimationPlayback.ActorIndex"/> names, null outside GPose; <paramref name="Reads"/> is the one the bone
/// reads (facing, bone names, worn models) and the follow read outside a session use: your workspace's falls back to
/// your own character outside GPose, a partner's to nothing.
/// </summary>
internal sealed record PlaybackActor(Func<ICharacter?> GPose, Func<IGameObject?> Reads);

/// <summary>
/// Plays, pauses, speeds up and scrubs a timeline on the GPose actor (the GPose target, else the
/// posed copy of the player), following Brio: AnimLock mode, BaseOverride and
/// ActionTimelineSequencer.PlayTimeline. Writes happen only in GPose, whose actors are client-only;
/// outside it the class only reads (<see cref="CurrentTime"/>). Scrubbing writes LocalTime on the
/// live Havok controls holding the clip, found by binding fingerprint rather than control index; it
/// moves the pose only, so TMB events (sounds, VFX, expressions) fire only during real playback.
/// No hooks or signatures: everything goes through ClientStructs members, apart from GPose's held
/// expression records (<see cref="GPoseExpressionRecords"/>), which are paused while a preview plays
/// on the posed player and put back when it stops. Every call must come from the framework thread
/// (ImGui draw included), and pointers are looked up again on every call.
/// </summary>
internal sealed unsafe class AnimationPlayback : IDisposable
{
    // GPose characters (the posed copies and actors posing tools add) start here.
    public const int FirstGPoseIndex = 200;
    // ActionTimeline row normal/idle, played after a stop when nothing overrode the base before (Brio does the same).
    private const ushort IdleTimeline = 3;
    // ActionTimeline row facial/pose/base (Straight Face), played after an expression preview: a kept face stays otherwise.
    private const ushort NeutralFaceTimeline = 604;
    private const int MaximumPartials = 16;
    private const int MaximumControls = 256;
    // ActionTimelineSequencer slots: base, upper body and facial.
    private static readonly uint[] SpeedSlots = [0, 1, 2];
    private const uint FaceSlot = 2;
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(2);
    // How close to its duration a clip's time counts as its end (well under one 30 fps frame).
    private const float EndTolerance = .001f;
    // How far the draw offset may drift from the held one before it is set again (a tenth of a millimetre).
    private const float OffsetTolerance = .0001f;

    private readonly IFramework _framework;
    private readonly IDataManager _data;
    private readonly IObjectTable _objects;
    private readonly IClientState _clientState;
    private readonly ITargetManager _targets;
    private readonly IPluginLog _log;
    private readonly RuntimeCaptureCache _bindings = new();
    // Control addresses found during one call; never kept across frames.
    private readonly List<nint> _matches = [];
    private Session? _session;
    private OwedBasePlay? _owedBase;
    private bool _disposed;

    /// <summary>
    /// The actor's own base a stop has yet to play (<see cref="AnimationPreviewRules.OwedBase"/>): its mode and base override are back already.
    /// The address is an identity key only.
    /// </summary>
    private sealed record OwedBasePlay(ushort ObjectIndex, ulong GameObjectId, nint Address, ushort BaseOverride)
    {
        public int Waited { get; set; }
    }

    /// <summary>
    /// The actor a playback runs on and what it looked like before. The address is an identity
    /// key only; the actor is looked up again on every call.
    /// </summary>
    private sealed class Session
    {
        public required ushort ObjectIndex { get; init; }
        public required ulong GameObjectId { get; init; }
        public required nint Address { get; init; }
        public required string Name { get; init; }
        public required CharacterModes Mode { get; init; }
        public required byte ModeParam { get; init; }
        public required ushort BaseOverride { get; init; }
        public required float[] Speeds { get; init; }
        /// <summary> The draw offset the actor had, heels included. </summary>
        public required Vector3 DrawOffset { get; set; }
        /// <summary> The part of <see cref="DrawOffset"/> the game set (<see cref="GameOffset(Character*)"/>), without Simple Heels'. </summary>
        public required Vector3 GameOffset { get; set; }
        /// <summary> How the actor sat or lay then, as <see cref="AnimationPreviewRules.SeatedMode"/> numbers it; 0 standing. </summary>
        public required byte SeatedMode { get; init; }
        /// <summary> The draw offset held while a sitting or lying clip plays (<see cref="HoldOffset"/>); null for other clips. </summary>
        public Vector3? HeldOffset { get; set; }
        /// <summary> The base draw offset this playback set to hold it, which a stop takes off again; null while none is set. </summary>
        public Vector3? OffsetBase { get; set; }
        public ushort Timeline { get; set; }
        /// <summary> A body timeline played (AnimLock, and BaseOverride for a base one), which a stop puts back. </summary>
        public bool BodyPlayed { get; set; }
        /// <summary> The upper body or additive timeline playing over the base and its slot, which a stop or the next body play ends. </summary>
        public (uint Slot, ushort Timeline)? Overlay { get; set; }
        /// <summary> An expression played on the face, which a stop returns to neutral. </summary>
        public bool FacePlayed { get; set; }
        /// <summary> The last play was an expression's, on the face slot, rather than a body timeline. </summary>
        public bool PlayingFace { get; set; }
        /// <summary> GPose's held expressions this playback paused, by emote field offset, which a stop puts back. </summary>
        public Dictionary<int, ushort> HeldExpressions { get; } = [];
        public string? Fingerprint { get; set; }
        public bool Paused { get; set; }
        public float Speed { get; set; } = 1;
        /// <summary> Slot speeds were changed and are held until the playback stops. </summary>
        public bool SpeedSet { get; set; }
        /// <summary> The time held while paused, so the game can't drift it. </summary>
        public float? Hold { get; set; }
        /// <summary>
        /// A seek written while the playing clip's control wasn't started yet, with when (<see cref="System.Diagnostics.Stopwatch"/>
        /// timestamp): the game's start at 0 would undo it, so <see cref="SeekOnStart"/> writes it again once the control runs.
        /// </summary>
        public (float Seconds, long At)? StartSeek { get; set; }
        /// <summary>
        /// A play that starts its clip at 0 (<see cref="StartAtZero"/>): when (<see cref="System.Diagnostics.Stopwatch"/> timestamp), and the
        /// clip's controls from before it. Null once its own control was checked, or a seek or a pause since set another time.
        /// </summary>
        public (long At, nint[] Before)? FromZero { get; set; }
        /// <summary> When the last play started (<see cref="System.Diagnostics.Stopwatch"/> timestamp): only sounds begun since are the clip's. </summary>
        public long PlayedAt { get; set; }
        /// <summary> When the last pause that holds sounds came (<see cref="System.Diagnostics.Stopwatch"/> timestamp); 0 for one that doesn't. </summary>
        public long PausedAt { get; set; }
        /// <summary> The clip's sounds a pause holds at speed 0 (<see cref="PreviewSounds"/>), which Play plays on and a stop ends. </summary>
        public List<(nint Sound, nint File)> HeldSounds { get; } = [];
        /// <summary>
        /// The body timeline a redraw took off the actor (0 when it held none), to play again once the body is back; null
        /// outside a redraw (<see cref="AnimationPreviewRules.Redraw"/>).
        /// </summary>
        public ushort? Released { get; set; }
        /// <summary>
        /// A redraw took the clip off the actor and nothing played it again since: set as the body goes, cleared by the next play (or by the
        /// release's end when the game plays the actor's own base again itself). Nothing plays meanwhile, so for a play the Timeline replays
        /// itself (<see cref="OwnedReplay"/>) only the user's seek moves the held time.
        /// </summary>
        public bool Away { get; set; }
        /// <summary>
        /// The last play was the Timeline's own (a preview, Live), whose rules play it again after a redraw, from the frame it was on:
        /// <see cref="Resume(Character*, Session)"/> then only ends the release, and puts back a body clip that face played over. Every play sets
        /// it from its own argument.
        /// </summary>
        public bool OwnedReplay { get; set; }
    }

    /// <param name="actor">The actor this playback acts on and reads, for a Timeline workspace; null for the GPose target or your posed character.</param>
    /// <param name="bodyCheck">
    /// Why a body timeline can't play on the GPose character at an index now, such as a file that moves bones its skeleton lacks
    /// (<see cref="AnimationEditService.PlayProblemNow"/>); null when it can. Framework thread.
    /// </param>
    public AnimationPlayback(IFramework framework, IDataManager data, IObjectTable objects, IClientState clientState, ITargetManager targets, IPluginLog log,
        PlaybackActor? actor = null, Func<ushort, ushort, string?>? bodyCheck = null)
    {
        _framework = framework;
        _data = data;
        _objects = objects;
        _clientState = clientState;
        _targets = targets;
        _log = log;
        _actor = actor;
        _bodyCheck = bodyCheck;
        _framework.Update += OnUpdate;
    }

    private readonly PlaybackActor? _actor;
    private readonly Func<ushort, ushort, string?>? _bodyCheck;

    public bool Active => _session != null;
    public bool Paused => _session?.Paused == true;
    public float Speed => _session?.Speed ?? 1;
    public ushort Timeline => _session?.Timeline ?? 0;

    /// <summary>
    /// The base override a redraw took off the actor, which the service plays again once the body is back: null outside a redraw
    /// (a session that played no body timeline, such as a face alone, is never released), 0 when the actor's base override was its
    /// own then, so nothing is replayed (a clip over the base played over the actor's own, or a clip that is its own base override).
    /// Null too for a play the Timeline owns (<see cref="Session.OwnedReplay"/>): its rules play it again, not this playback (which still
    /// puts back a body clip the Timeline's own face played over, <see cref="PlayUnder"/>).
    /// A plain read of the session: unlike the calls, it never ends one whose GPose or actor is gone.
    /// </summary>
    public ushort? ReleasedTimeline => _session is { OwnedReplay: false } session ? session.Released : null;

    /// <summary>
    /// The Timeline lets go of what plays while it plays on (a stop that keeps it, Live ending with its clip playing on): after a
    /// redraw this playback plays it again itself, as for a play it never owned. Changes nothing else.
    /// </summary>
    public void GiveReplayBack()
    {
        RequireFrameworkThread();
        if (_session is { } session)
            session.OwnedReplay = false;
    }

    /// <summary>
    /// The last play was the Timeline's own (a preview, Live: <see cref="Session.OwnedReplay"/>); false once the Timeline let go of it
    /// (<see cref="GiveReplayBack"/>), for every other play (the loader's, Reload's, the Physics window's, this playback's replay after a
    /// redraw) and without a session. A plain read of the session, as <see cref="ReleasedTimeline"/>.
    /// </summary>
    public bool OwnedReplay => _session?.OwnedReplay == true;

    /// <summary> The clip time in seconds a paused clip is held at; null when none. A plain read of the session, as <see cref="ReleasedTimeline"/>. </summary>
    public float? HeldTime => _session?.Hold;

    public string ActorName => _session?.Name ?? string.Empty;
    public string Status { get; private set; } = string.Empty;
    public string Error { get; private set; } = string.Empty;

    /// <summary> Whether <see cref="Play"/> can run now, and why not. </summary>
    public bool Available(out string reason)
    {
        RequireFrameworkThread();
        reason = Problem(GPoseActor()) ?? string.Empty;
        return reason.Length == 0;
    }

    /// <summary>
    /// The object index <see cref="Play"/> would act on now: the GPose target when it is a
    /// character, else the posed player. Null outside GPose. A preview mod goes on its collection.
    /// </summary>
    public ushort? ActorIndex()
    {
        RequireFrameworkThread();
        return GPoseActor() is { } actor ? actor.ObjectIndex : null;
    }

    /// <summary>Whether the GPose character at <paramref name="index"/> is drawn with its skeleton, so a clip can play on it.</summary>
    public bool Drawn(ushort index)
    {
        RequireFrameworkThread();
        return GPoseCharacter(index) is { } actor && Problem(actor) == null;
    }

    /// <summary>
    /// Whether the GPose character at <paramref name="index"/> is drawn and visible. A redraw gives it its skeleton a few frames
    /// before it shows, and a timeline started before that plays without any of its sounds (seen in game 2026-10-10: a play on
    /// Penumbra's redraw event asked for none, not even an effect's music; one 0.25 s later asked for all).
    /// </summary>
    public bool Shown(ushort index)
    {
        RequireFrameworkThread();
        if (GPoseCharacter(index) is not { } actor || Problem(actor) != null)
            return false;
        var drawObject = ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address)->DrawObject;
        return drawObject != null && drawObject->IsVisible;
    }

    /// <summary>
    /// How the character bones are edited on is turned in the world: the GPose actor, else your own
    /// character. The Bones window's rotation ball shows its rings that way; null when neither is drawn.
    /// </summary>
    public Quaternion? ActorRotation()
    {
        RequireFrameworkThread();
        var actor = ReadActor();
        if (actor is not { Address: not 0 })
            return null;
        var drawObject = ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address)->DrawObject;
        return drawObject != null ? Quaternion.Normalize(drawObject->Object.Rotation) : Quaternion.CreateFromAxisAngle(Vector3.UnitY, actor.Rotation);
    }

    /// <summary>
    /// The body skeleton's bone names by index on the character bones are edited for: the GPose actor, else your own
    /// character. An animation's tracks name bones by index, so a bone at another index there plays on another bone.
    /// Read again only when the skeleton changes; null when neither is drawn. With <paramref name="having"/>, the names of the
    /// character's skeleton that has that bone instead: a face's tracks index the face skeleton (pass one of its own bones), and
    /// null when none has it.
    /// </summary>
    public string[]? ActorBoneNames(string? having = null)
    {
        RequireFrameworkThread();
        var actor = ReadActor();
        if (actor is not { Address: not 0 } || actor is not ICharacter)
            return null;
        var drawn = ((Character*)actor.Address)->GetCharacterBase();
        if (drawn == null || drawn->Skeleton == null || drawn->Skeleton->PartialSkeletonCount < 1 || drawn->Skeleton->PartialSkeletons == null)
            return null;
        var partials = having == null ? 1 : drawn->Skeleton->PartialSkeletonCount;
        // The names read last stand while their skeleton is still one of the character's.
        if (_boneNames is { } known && known.Having == having)
            for (var p = 0; p < partials; p++)
            {
                var pose = drawn->Skeleton->PartialSkeletons[p].GetHavokPose(0);
                if (pose != null && pose->Skeleton != null && known.Skeleton == (nint)pose->Skeleton && known.Bones == (nint)pose->Skeleton->Bones.Data &&
                    known.Names.Length == pose->Skeleton->Bones.Length)
                    return known.Names;
            }
        for (var p = 0; p < partials; p++)
        {
            var pose = drawn->Skeleton->PartialSkeletons[p].GetHavokPose(0);
            if (pose == null || pose->Skeleton == null || pose->Skeleton->Bones.Data == null)
                continue;
            var havok = pose->Skeleton;
            var names = new string[havok->Bones.Length];
            for (var i = 0; i < names.Length; i++)
                names[i] = havok->Bones[i].Name.String ?? string.Empty;
            if (having != null && Array.IndexOf(names, having) < 0)
                continue;
            _boneNames = ((nint)havok, (nint)havok->Bones.Data, having, names);
            return names;
        }
        return null;
    }

    /// <summary>
    /// The drawn size of the workspace's GPose actor: its skeleton's scale, uniform, with its height and its race's own factor in it,
    /// so only the ratio of two actors' sizes means anything. Null outside GPose or while the actor isn't drawn.
    /// </summary>
    public float? ActorScale()
    {
        RequireFrameworkThread();
        if (GPoseActor() is not { } actor)
            return null;
        var drawn = ((Character*)actor.Address)->GetCharacterBase();
        if (drawn == null || drawn->Skeleton == null)
            return null;
        var scale = drawn->Skeleton->Transform.Scale.Y;
        return float.IsFinite(scale) && scale > 0 ? scale : null;
    }

    /// <summary>
    /// The address of the workspace's GPose actor's draw object, which a redraw replaces: what a read of its body is for. 0 outside
    /// GPose or while the actor isn't drawn; an identity only, never followed.
    /// </summary>
    public nint ActorDrawObject()
    {
        RequireFrameworkThread();
        return GPoseActor() is { } actor ? (nint)((Character*)actor.Address)->GetCharacterBase() : 0;
    }

    /// <summary>Your own character's object index, outside GPose's copies; null while it isn't loaded.</summary>
    public int? PlayerIndex()
    {
        RequireFrameworkThread();
        return _objects.LocalPlayer is { } player ? player.ObjectIndex : null;
    }

    /// <summary>
    /// Whether GPose's Face Camera turns the workspace's GPose actor's head after the animation, so the head's own turns don't show:
    /// the setting is on and aims the actor's look-at. Switched on after GPose began it aims nothing (measured 2026-11-18).
    /// </summary>
    public bool FaceCameraTurnsHead()
    {
        RequireFrameworkThread();
        if (GPoseActor() is not { } actor)
            return false;
        var events = EventFramework.Instance();
        if (events == null || !events->EventSceneModule.EventGPoseController.IsFaceCameraEnabled())
            return false;
        return ((Character*)actor.Address)->LookAt.Controller.Params[0].TargetParam.Type !=
               FFXIVClientStructs.FFXIV.Client.Game.Control.CharacterLookAtTargetParam.TargetInfoType.None;
    }

    // The byte in the character's RepresentationContainer (ClientStructs' private Unk24) whose bit 1 GPose's motion pause sets.
    private const int MotionPauseOffset = 0x24;
    private const byte MotionPauseBit = 1 << 1;

    /// <summary>
    /// Whether GPose's own motion pause holds the clip playing on the actor still: the pause is on, the playback isn't paused itself and no
    /// control of the clip runs (Resume starts them under the pause too). False while nothing plays.
    /// </summary>
    public bool MotionPaused()
    {
        RequireFrameworkThread();
        if (_session is not { Paused: false, Speed: > 0 } session || !_clientState.IsGPosing)
            return false;
        var chara = SessionActor(session);
        if (chara == null || !PausedInGPose(chara))
            return false;
        if (session.Fingerprint is { } fingerprint)
            foreach (var address in Matching(chara, fingerprint))
                if (((hkaDefaultAnimationControl*)address)->PlaybackSpeed != 0)
                    return false;
        return true;
    }

    /// <summary> Ends GPose's motion pause on the playback's actor alone, as GPose's own button does for its target. </summary>
    public void ResumeMotion()
    {
        RequireFrameworkThread();
        var events = EventFramework.Instance();
        var targets = FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem.Instance();
        if (_session is not { } session || !_clientState.IsGPosing || events == null || targets == null)
            return;
        var chara = SessionActor(session);
        if (chara == null || !PausedInGPose(chara))
            return;
        // The game's toggle acts on the GPose target: it is this actor for the call only.
        var before = targets->GPoseTarget;
        targets->GPoseTarget = &chara->GameObject;
        try { events->EventSceneModule.EventGPoseController.ToggleMotionFreeze(false); }
        finally { targets->GPoseTarget = before; }
    }

    private static bool PausedInGPose(Character* chara) => (((byte*)&chara->RepresentationContainer)[MotionPauseOffset] & MotionPauseBit) != 0;

    // The names ActorBoneNames read last, with the Havok skeleton and bone array they came from: identities only, never followed.
    private (nint Skeleton, nint Bones, string? Having, string[] Names)? _boneNames;

    /// <summary>
    /// The models of the character bones are edited for (the GPose actor, else your own character), each with its slot and
    /// whether other gear hides it; weapons are left out. Null when neither is drawn.
    /// </summary>
    public IReadOnlyList<Painter.PainterLiveModel>? ActorModels()
    {
        RequireFrameworkThread();
        var actor = ReadActor();
        if (actor is not { Address: not 0 } || actor is not ICharacter)
            return null;
        var drawn = ((Character*)actor.Address)->GetCharacterBase();
        if (drawn == null)
            return null;
        var models = new List<Painter.PainterLiveModel>();
        Painter.PainterLiveReader.AddModels(drawn, models, own: true);
        return models;
    }

    /// <summary>
    /// The body skeleton of the GPose character at <paramref name="index"/>, with its rest pose: Live hands a repaired clip's copy
    /// back to it by bone name. Read again only when the skeleton changes; null outside GPose, when it isn't drawn or can't be read.
    /// </summary>
    public SkeletonDescription? ActorSkeleton(ushort index)
    {
        RequireFrameworkThread();
        if (!_clientState.IsGPosing || index < FirstGPoseIndex || _objects[index] is not ICharacter { Address: not 0 } actor)
            return null;
        var drawn = ((Character*)actor.Address)->GetCharacterBase();
        if (drawn == null || drawn->Skeleton == null || drawn->Skeleton->PartialSkeletonCount < 1 || drawn->Skeleton->PartialSkeletons == null)
            return null;
        var pose = drawn->Skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (pose == null || pose->Skeleton == null || pose->Skeleton->Bones.Data == null)
            return null;
        var havok = pose->Skeleton;
        if (_actorSkeleton is { } known && known.Skeleton == (nint)havok && known.Bones == (nint)havok->Bones.Data)
            return known.Description;
        SkeletonDescription described;
        try { described = AnimationSkeleton.Describe(havok); }
        catch (InvalidDataException) { return null; }
        _actorSkeleton = ((nint)havok, (nint)havok->Bones.Data, described);
        return described;
    }

    // The skeleton ActorSkeleton described last, with the Havok skeleton and bone array it came from: identities only.
    private (nint Skeleton, nint Bones, SkeletonDescription Description)? _actorSkeleton;

    /// <summary>The race code (801 for c0801) of the GPose character at <paramref name="index"/>; null when it isn't a drawn human.</summary>
    public ushort? ActorRace(ushort index)
    {
        RequireFrameworkThread();
        return AnimationRuntime.RaceCode(GPoseCharacter(index)) is ['c', .. var digits] && ushort.TryParse(digits, out var race) ? race : null;
    }

    // A prop watch LearnProps started: the actor (an identity key only), the models still unknown and when it ends.
    private sealed record PropWatch(ushort ObjectIndex, nint Address, HashSet<ushort> Models, long UntilTicks, Action<ushort, string> Learn);
    private PropWatch? _propWatch;
    // The first weapon slot a summon lands in (summon 0 is DrawData's third); the two before it are the character's own weapons.
    private const int FirstSummonSlot = 2;

    /// <summary>
    /// Watches the GPose character at <paramref name="index"/> for <paramref name="duration"/>: every frame, a summon
    /// slot (DrawData's third weapon slot and the fourth after it) whose model is one of <paramref name="models"/> hands
    /// <paramref name="learn"/> the attach point its draw object names (see <see cref="PropAttachTypes.CodeInSlot"/>). Ends
    /// sooner once every model is learned, or the character leaves; a new watch replaces the last, and no models ends it.
    /// </summary>
    public void LearnProps(ushort index, IReadOnlyCollection<ushort> models, TimeSpan duration, Action<ushort, string> learn)
    {
        RequireFrameworkThread();
        _propWatch = models.Count > 0 && GPoseCharacter(index) is { } actor
            ? new PropWatch(index, actor.Address, [.. models], Environment.TickCount64 + (long)duration.TotalMilliseconds, learn)
            : null;
    }

    private void WatchProps()
    {
        if (_propWatch is not { } watch)
            return;
        if (Environment.TickCount64 > watch.UntilTicks || GPoseCharacter(watch.ObjectIndex) is not { } actor || actor.Address != watch.Address)
        {
            _propWatch = null;
            return;
        }
        var drawData = &((Character*)actor.Address)->DrawData;
        for (var i = FirstSummonSlot; i < drawData->WeaponData.Length + drawData->UnkWeaponData.Length; i++)
        {
            ref var slot = ref i < drawData->WeaponData.Length ? ref drawData->WeaponData[i] : ref drawData->UnkWeaponData[i - drawData->WeaponData.Length];
            if (!watch.Models.Contains(slot.ModelId.Id) ||
                PropAttachTypes.CodeInSlot(new ReadOnlySpan<byte>((byte*)Unsafe.AsPointer(ref slot), sizeof(DrawObjectData))) is not { } code)
                continue;
            var model = slot.ModelId.Id;
            watch.Models.Remove(model);
            _log.Debug("Prop {Model} attaches with {Code}.", model, code);
            // Learning saves a file: off the framework thread.
            _ = Task.Run(() => watch.Learn(model, code));
        }
        if (watch.Models.Count == 0)
            _propWatch = null;
    }

    /// <summary>
    /// Reads the body skeleton of the GPose character at <paramref name="index"/> as the game shows it this
    /// frame into <paramref name="pose"/>, for the bones the Bones window draws on it; with <paramref name="allPartials"/> its
    /// other skeletons' too (the face's, for a face). False outside GPose, for characters of the world and when the
    /// character is not drawn.
    /// </summary>
    public bool ReadPose(ushort index, ActorPose pose, bool allPartials = false)
    {
        RequireFrameworkThread();
        if (!_clientState.IsGPosing || index < FirstGPoseIndex || _objects[index] is not ICharacter { Address: not 0 } actor)
            return false;
        return pose.Read(actor.Address, allPartials);
    }

    /// <summary>
    /// Plays <paramref name="timelineId"/> on the GPose actor: saves its mode, base override and slot
    /// speeds (once per actor), sets AnimLock, makes the timeline the base override and starts it. An upper body
    /// or additive timeline (emote/u_clap, emote/add_angry: most "on the ground" versions) plays over the base the
    /// actor had instead; as the base override it leaves those bones in the A pose (seen in game 2026-11-11).
    /// <paramref name="bindingFingerprint"/> names the clip's binding for pause, seek and time reads.
    /// </summary>
    /// <param name="expectedIndex">The actor the preview was shown on; another one means the GPose target changed.</param>
    /// <param name="face">An expression's timeline: it plays on the face slot and leaves the body, its mode and its base as they are.</param>
    /// <param name="actorIndex">A GPose character to play on instead of the GPose target, such as the posed copy of your character.</param>
    /// <param name="ownedReplay">
    /// The Timeline's own play: after a redraw its rules play the clip again, so this playback doesn't (<see cref="Session.OwnedReplay"/>).
    /// Without it (the loader, Reload, save states, the Physics window) the playback plays the released timeline again by itself.
    /// </param>
    /// <param name="pausedAt">
    /// A paused clip played again after a redraw: the play leaves it paused at this clip time in seconds, its slot speeds at 0 and its
    /// sounds held, in this call, before a frame plays it (the pause's own steps, without the time read from a control not bound yet). The
    /// held time goes onto the clip's controls once they bind (<see cref="Apply"/> every frame).
    /// </param>
    /// <param name="fromZero">
    /// The clip starts at 0 also right after a redraw, when the game would start its motion where it was before (<see cref="StartAtZero"/>).
    /// </param>
    public bool Play(ushort timelineId, string? bindingFingerprint = null, ushort? expectedIndex = null, bool face = false, ushort? actorIndex = null,
        bool ownedReplay = false, float? pausedAt = null, bool fromZero = false)
    {
        RequireFrameworkThread();
        if (timelineId == 0)
            return Fail("Pick a timeline to play.");
        var actor = actorIndex is { } index ? GPoseCharacter(index) : GPoseActor();
        if (Problem(actor) is { } problem)
            return Fail(problem);
        if (expectedIndex is { } expected && actor!.ObjectIndex != expected)
            return Fail("The GPose target changed. Press Preview again.");
        // A body clip moving bones the actor's skeleton lacks crashes the game: every play is checked, whoever asks.
        if (!face && BodyProblem(actor!.ObjectIndex, timelineId) is { } tooSmall)
            return Fail(tooSmall);
        if (_session is { } running && (running.ObjectIndex != actor!.ObjectIndex || running.Address != actor.Address ||
                                        running.GameObjectId != actor.GameObjectId))
            StopSession(restore: true);
        // A face plays over the actor's own base: one a stop still owes plays first.
        if (face)
            PlayOwedBase();
        var chara = (Character*)actor!.Address;
        var session = _session ??= Capture(actor, chara);
        // The play starts the clip's sounds again: held ones would play twice.
        ReleaseSounds(session, stop: true);
        session.PlayedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        session.Timeline = timelineId;
        session.Fingerprint = bindingFingerprint;
        session.Paused = pausedAt != null;
        session.Hold = pausedAt;
        session.StartSeek = null;
        session.FromZero = fromZero && !face && pausedAt == null && bindingFingerprint != null
            ? (session.PlayedAt, Matching(chara, bindingFingerprint).ToArray()) : null;
        session.SpeedSet |= pausedAt != null;
        // A face played while a redraw's release is pending (a stop's or the poll's let go in the frame the body is back) keeps it, so the
        // body clip still goes back under the face (review F2); a body play replaces it.
        if (!face)
            session.Released = null;
        session.Away = false;
        session.OwnedReplay = ownedReplay;
        session.PlayingFace = face;
        PauseHeldExpressions(session);
        if (face)
        {
            session.FacePlayed = true;
            chara->Timeline.TimelineSequencer.PlayTimeline(timelineId);
        }
        else
            StartBody(chara, session, timelineId);
        // Paused, the slot speeds go to 0 here, right after the game started the timeline.
        if (session.SpeedSet)
            Apply(chara, session);
        if (pausedAt == null)
            return Succeed("Playing.");
        // Its sounds hold from the play on: one the timeline starts in the next frames is held then (OnUpdate's late hold), and Resume plays it on.
        session.PausedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        HoldSounds(session, chara);
        return Succeed("Paused.");
    }

    /// <summary>
    /// The body part of a play: AnimLock, the timeline made the base override and started; an upper body or additive one plays over the
    /// base the actor had instead, and a sitting or lying one holds its draw offset. With <paramref name="keepFace"/> (a face already plays
    /// again over it) the face slot stays as it is.
    /// </summary>
    private void StartBody(Character* chara, Session session, ushort timelineId, bool keepFace = false)
    {
        var baseBefore = chara->Timeline.BaseOverride;
        session.BodyPlayed = true;
        ClearOverlay(chara, session);
        chara->SetMode(CharacterModes.AnimLock, 0);
        chara->Timeline.BaseOverride = timelineId;
        // A held expression in the face slot would keep the timeline's own faces from playing.
        if (!keepFace)
            ClearFaceSlot(chara);
        chara->Timeline.TimelineSequencer.PlayTimeline(timelineId);
        // The game puts the timeline in its slot as it starts it.
        var slot = AnimationPreviewRules.SlotOf(chara->Timeline.TimelineSequencer.TimelineIds, timelineId);
        if (slot > 0)
        {
            // Over the base, sitting or standing, which keeps its held offset.
            chara->Timeline.BaseOverride = baseBefore;
            session.Overlay = ((uint)slot, timelineId);
            return;
        }
        // The clip took the base's slot: a base a stop still owes this actor would only end it.
        if (_owedBase?.Address == (nint)chara)
            _owedBase = null;
        // A sitting or lying clip stays where the actor sat the same way, and goes without heels or the game's seat
        // offset (a chair's moves the body onto the seat) when it stood or sat another way.
        var seated = AnimationPreviewRules.SeatedMode(TimelineKey(timelineId));
        session.HeldOffset = seated == 0 ? null : seated == session.SeatedMode ? session.DrawOffset : Vector3.Zero;
        HoldOffset(chara, session);
    }

    /// <summary>
    /// The actor was moved with no draw offset (a partner's Move to you): a clip playing since before holds and puts back
    /// none, not the offset it found when it started.
    /// </summary>
    public void OffsetCleared()
    {
        if (_session is not { } session)
            return;
        session.DrawOffset = session.GameOffset = Vector3.Zero;
        if (session.HeldOffset != null)
            session.HeldOffset = Vector3.Zero;
        session.OffsetBase = null;
    }

    /// <summary>
    /// Holds the clip where it is: slot speeds and the matched controls' speed go to 0, and the clip's sounds hold too. Without
    /// <paramref name="holdSounds"/> the clip's sounds play on, as when a shorter clip holds its last
    /// frame while the play group plays on.
    /// </summary>
    public bool Pause(bool holdSounds)
    {
        RequireFrameworkThread();
        if (Current(out var session, out var chara) is { } problem)
            return Fail(problem);
        // The hold writes the time every frame from now on, a seek waiting for the clip to start included: it holds that seek's time, not
        // the one the control reads as the game starts it at 0 (review F4).
        var hold = session.StartSeek is { } pending ? pending.Seconds
            : session.Fingerprint is { } fingerprint && ReadTime(chara, fingerprint) is { } now ? now
            : session.Hold;
        // The session reads paused only once Apply took the pause: a throw there leaves it playing, as the rules take it (phase 4 Task 17 (2)),
        // its slot speeds put back as they were, which Apply set first (review F3).
        ref var sequencer = ref chara->Timeline.TimelineSequencer;
        var speeds = new float[SpeedSlots.Length];
        for (var i = 0; i < SpeedSlots.Length; i++)
            speeds[i] = sequencer.TimelineSpeeds[(int)SpeedSlots[i]];
        try
        {
            Apply(chara, session, paused: true, hold);
        }
        catch
        {
            for (var i = 0; i < SpeedSlots.Length; i++)
                if (sequencer.TimelineSpeeds[(int)SpeedSlots[i]] != speeds[i])
                    sequencer.SetSlotSpeed(SpeedSlots[i], speeds[i]);
            throw;
        }
        session.Paused = true;
        session.SpeedSet = true;
        session.Hold = hold;
        session.StartSeek = null;
        session.FromZero = null;
        session.PausedAt = holdSounds ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (holdSounds)
            HoldSounds(session, chara);
        return Succeed("Paused.");
    }

    public bool Resume()
    {
        RequireFrameworkThread();
        if (Current(out var session, out var chara) is { } problem)
            return Fail(problem);
        session.Paused = false;
        session.Hold = null;
        Apply(chara, session, resuming: true);
        ReleaseSounds(session, stop: false);
        return Succeed("Playing.");
    }

    private void HoldSounds(Session session, Character* chara)
    {
        try
        {
            var actor = ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)chara)->Position;
            PreviewSounds.Hold(actor, System.Diagnostics.Stopwatch.GetElapsedTime(session.PlayedAt).TotalSeconds, session.HeldSounds);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Could not hold the preview's sounds.");
        }
    }

    /// <summary> Plays the sounds a pause held on, or with <paramref name="stop"/> ends them. </summary>
    private void ReleaseSounds(Session session, bool stop)
    {
        try { PreviewSounds.Release(session.HeldSounds, stop); }
        catch (Exception e)
        {
            session.HeldSounds.Clear();
            _log.Warning(e, "Could not release the preview's held sounds.");
        }
    }

    /// <summary> Playback speed for the base, upper body and facial slots: 0 to 4, 1 is normal. </summary>
    public bool SetSpeed(float speed)
    {
        RequireFrameworkThread();
        if (Current(out var session, out var chara) is { } problem)
            return Fail(problem);
        session.Speed = AnimationPreviewRules.ClampSpeed(speed);
        session.SpeedSet = true;
        Apply(chara, session, resuming: true);
        return Succeed(session.Paused ? "Paused." : "Playing.");
    }

    /// <summary>
    /// Moves every live control whose binding fingerprint matches to <paramref name="seconds"/>,
    /// clamped to the animation's duration. While paused the time is written again on every update, also once a control not bound yet binds;
    /// while a redraw has the clip off the actor (<see cref="Session.Away"/>) only the user's seek (<paramref name="user"/>) moves the time held
    /// (<see cref="PlaybackHold.Sought"/>).
    /// </summary>
    public bool Seek(float seconds, string bindingFingerprint, bool user = false)
    {
        RequireFrameworkThread();
        if (string.IsNullOrEmpty(bindingFingerprint))
            return Fail("Could not identify the clip.");
        if (Current(out var session, out var chara) is { } problem)
            return Fail(problem);
        session.Fingerprint = bindingFingerprint;
        session.Hold = PlaybackHold.Sought(session.Hold, paused: session.Paused, away: session.Away, owned: session.OwnedReplay, user: user, seconds: seconds);
        session.FromZero = null;
        if (WriteTime(chara, bindingFingerprint, seconds) == 0)
        {
            // Paused, the hold puts the time on the clip's controls once they bind (Apply): a seek before then is held, not refused, so the
            // play group's pause then seek of a clip just played again leaves no error (review F2).
            if (!session.Paused)
                return Fail("The clip is not playing on the character.");
            session.StartSeek = null;
            Error = string.Empty;
            return true;
        }
        // A play binds the control a frame before the game starts it at 0, which would undo this seek (885, 887 in game 2026-11-26).
        session.StartSeek = Unstarted(chara, bindingFingerprint, session.Paused) ? (seconds, System.Diagnostics.Stopwatch.GetTimestamp()) : null;
        Error = string.Empty;
        return true;
    }

    /// <summary>
    /// Moves another clip's controls on the playback's actor (<paramref name="bindingFingerprint"/>), such as the body playing under a face, to
    /// <paramref name="seconds"/>, clamped to its duration, leaving the session's own clip, its hold and its error as they are. Whether one moved.
    /// </summary>
    public bool SeekUnder(float seconds, string bindingFingerprint)
    {
        RequireFrameworkThread();
        if (string.IsNullOrEmpty(bindingFingerprint) || Current(out _, out var chara) != null)
            return false;
        return WriteTime(chara, bindingFingerprint, seconds) > 0;
    }

    /// <summary>
    /// A seek the game's start would undo (<see cref="Session.StartSeek"/>): once the clip's newest control runs, its time is written
    /// again, moved on by the time since the seek. Dropped when paused (the hold writes the time), without a clip, or after
    /// <see cref="AnimationPreviewRules.StartSeekWait"/>.
    /// </summary>
    private void SeekOnStart(Character* chara, Session session, (float Seconds, long At) pending)
    {
        var since = System.Diagnostics.Stopwatch.GetElapsedTime(pending.At).TotalSeconds;
        if (session.Paused || session.Fingerprint is not { } fingerprint || since > AnimationPreviewRules.StartSeekWait)
        {
            session.StartSeek = null;
            return;
        }
        if (Unstarted(chara, fingerprint, paused: false))
            return;
        session.StartSeek = null;
        WriteTime(chara, fingerprint, pending.Seconds + (float)since);
    }

    /// <summary>
    /// A play from 0 right after a redraw (<see cref="Session.FromZero"/>): its sounds, effects and faces start at 0, but the game starts its
    /// motion at the time the clip had before the redraw (<see cref="AnimationPreviewRules.CarriedOver"/>). Once the play's own control runs,
    /// it goes to the time since the play. The controls from before the play blend out as they are.
    /// </summary>
    private void StartAtZero(Character* chara, Session session, (long At, nint[] Before) play)
    {
        var since = System.Diagnostics.Stopwatch.GetElapsedTime(play.At).TotalSeconds;
        if (session.Paused || session.Fingerprint is not { } fingerprint || since > AnimationPreviewRules.StartSeekWait)
        {
            session.FromZero = null;
            return;
        }
        var control = Pick(chara, fingerprint, newest: true);
        if (control == null || play.Before.Contains((nint)control) || control->PlaybackSpeed == 0)
            return;
        session.FromZero = null;
        var played = (float)since * session.Speed;
        if (AnimationPreviewRules.CarriedOver(control->LocalTime, played))
            control->LocalTime = AnimationPreviewRules.ClampTime(played, control->Binding.ptr->Animation.ptr->Duration);
    }

    // Whether the clip's matched controls are bound but not started by the game yet (AnimationPreviewRules.Unstarted).
    private bool Unstarted(Character* chara, string fingerprint, bool paused)
    {
        if (paused)
            return false;
        var matches = Matching(chara, fingerprint);
        Span<float> speeds = matches.Count <= 64 ? stackalloc float[matches.Count] : new float[matches.Count];
        for (var i = 0; i < matches.Count; i++)
            speeds[i] = ((hkaDefaultAnimationControl*)matches[i])->PlaybackSpeed;
        return AnimationPreviewRules.Unstarted(paused, speeds);
    }

    /// <summary>
    /// The clip's current time in seconds, read only: on the playback's actor or the GPose actor
    /// while posing, else on the local player (for a playhead that follows the game). Null when no
    /// live control holds the clip. <paramref name="newest"/> reads the round the latest play started, also while the one
    /// before still outweighs it (<see cref="AnimationPreviewRules.PickControl"/>).
    /// </summary>
    public float? CurrentTime(string bindingFingerprint, bool newest = false)
    {
        RequireFrameworkThread();
        if (string.IsNullOrEmpty(bindingFingerprint))
            return null;
        Character* chara = null;
        if (_clientState.IsGPosing)
        {
            if (_session != null)
                chara = SessionActor(_session);
            if (chara == null && GPoseActor() is { } posed)
                chara = (Character*)posed.Address;
        }
        else if (ReadActor() is { Address: not 0 } player)
            chara = (Character*)player.Address;
        return chara == null ? null : ReadTime(chara, bindingFingerprint, newest);
    }

    /// <summary>
    /// Whether the clip has played to its end on the playback's actor: its control used up its cycles (Havok then holds
    /// LocalTime at the end) or sits at its duration. Null when no live control holds the clip, as after its timeline ended.
    /// <paramref name="newest"/> asks it of the round the latest play started, as <see cref="CurrentTime"/>.
    /// </summary>
    public bool? AtEnd(string bindingFingerprint, bool newest = false)
    {
        RequireFrameworkThread();
        if (string.IsNullOrEmpty(bindingFingerprint) || _session == null || !_clientState.IsGPosing)
            return null;
        var chara = SessionActor(_session);
        if (chara == null)
            return null;
        var best = Pick(chara, bindingFingerprint, newest);
        if (best == null)
            return null;
        var duration = best->Binding.ptr->Animation.ptr->Duration;
        return best->MaxCycles >= 0 && best->OverflowCount >= best->MaxCycles ||
               float.IsFinite(best->LocalTime) && best->LocalTime >= duration - EndTolerance;
    }

    /// <summary> The timeline the playback's character runs in its base slot now; null without a playback. </summary>
    public ushort? BaseTimeline()
    {
        RequireFrameworkThread();
        if (_session is not { } session || !_clientState.IsGPosing)
            return null;
        var chara = SessionActor(session);
        return chara == null ? null : chara->Timeline.TimelineSequencer.TimelineIds[0];
    }

    /// <summary> The timeline the GPose character at <paramref name="index"/> runs in its base slot now; null when there is none. </summary>
    public ushort? BaseTimelineAt(ushort index)
    {
        RequireFrameworkThread();
        return GPoseCharacter(index) is { } actor ? ((Character*)actor.Address)->Timeline.TimelineSequencer.TimelineIds[0] : null;
    }

    /// <summary> The upper body or additive timeline this playback runs over the base of the GPose character at <paramref name="index"/>; 0 for none. </summary>
    public ushort OverlayAt(ushort index)
    {
        RequireFrameworkThread();
        if (_session is not { Overlay: { } overlay } session || session.ObjectIndex != index)
            return 0;
        var chara = SessionActor(session);
        // An emote that played once is gone from its slot.
        return chara != null && chara->Timeline.TimelineSequencer.TimelineIds[(int)overlay.Slot] == overlay.Timeline ? overlay.Timeline : (ushort)0;
    }

    /// <summary> Puts the actor's mode, base override and slot speeds back and plays its base again. </summary>
    public void Stop()
    {
        RequireFrameworkThread();
        _propWatch = null;
        if (_session == null)
            return;
        StopSession(restore: true);
        Succeed("Stopped.");
    }

    private void OnUpdate(IFramework framework)
    {
        try { WatchProps(); }
        catch (Exception e)
        {
            _log.Warning(e, "Could not read the preview's props.");
            _propWatch = null;
        }
        try { WaitOwedBase(); }
        catch (Exception e)
        {
            _log.Warning(e, "Could not play the character's own animation after the preview.");
            _owedBase = null;
        }
        var session = _session;
        if (session == null)
            return;
        try
        {
            // Leaving GPose removes its actors; nothing is written to them any more.
            if (!_clientState.IsGPosing)
            {
                End("GPose ended. Playback stopped.");
                return;
            }
            var chara = SessionActor(session);
            if (chara == null)
            {
                End("The character left. Playback stopped.");
                return;
            }
            switch (AnimationPreviewRules.Redraw(session.BodyPlayed, session.Released != null, BodyDrawn(chara)))
            {
                case RedrawStep.Release:
                    Release(chara, session);
                    return;
                case RedrawStep.Wait:
                    return;
                case RedrawStep.Resume:
                    Resume(chara, session);
                    return;
            }
            // An expression picked in GPose's emote list while the preview plays is paused too, and played
            // after the stop instead of the one before; a body preview takes it off the face again.
            if (PauseHeldExpressions(session) && !session.PlayingFace)
                ClearFaceSlot(chara);
            if (session.SpeedSet)
                Apply(chara, session);
            HoldOffset(chara, session);
            if (session.StartSeek is { } pending)
                SeekOnStart(chara, session, pending);
            if (session.FromZero is { } play)
                StartAtZero(chara, session, play);
            // A sound the clip starts a few frames after the pause, as after a redraw's play again, is held too.
            if (session.PausedAt != 0 &&
                AnimationPreviewRules.HoldsLateSounds(session.Paused, System.Diagnostics.Stopwatch.GetElapsedTime(session.PausedAt).TotalSeconds))
                HoldSounds(session, chara);
        }
        catch (Exception e)
        {
            _log.Warning(e, "The animation preview playback failed.");
            // The character gets its speeds, draw offset and timeline back, as a stop gives them.
            try { StopSession(restore: true); }
            catch (Exception restore) { _log.Warning(restore, "Could not restore the character after the failed playback."); }
            End("Playback stopped after an error.");
        }
    }

    /// <summary> Why <paramref name="timeline"/> can't play on the body of the GPose character at <paramref name="index"/> (<c>bodyCheck</c>); null when it can or can't be told. </summary>
    private string? BodyProblem(ushort index, ushort timeline)
    {
        if (_bodyCheck == null)
            return null;
        try { return _bodyCheck(index, timeline); }
        catch (Exception e)
        {
            _log.Warning(e, "Could not check timeline {Timeline} against the character's skeleton.", timeline);
            return null;
        }
    }

    /// <summary> Whether the character's body skeleton is there to read: a redraw takes it away for a few frames. </summary>
    private static bool BodyDrawn(Character* chara)
    {
        var drawn = chara->GetCharacterBase();
        if (drawn == null || drawn->Skeleton == null || drawn->Skeleton->PartialSkeletonCount < 1 || drawn->Skeleton->PartialSkeletons == null)
            return false;
        var animated = drawn->Skeleton->PartialSkeletons[0].GetHavokAnimatedSkeleton(0);
        return animated != null && animated->Skeleton != null;
    }

    /// <summary>
    /// The actor's body went in a redraw: its own base and mode go back at once, as fields only (nothing plays on a body that
    /// isn't there), so the game doesn't play the held timeline on the new body unchecked. Written on the frame the body goes,
    /// the game plays the actor's idle instead (measured 2026-11-19).
    /// </summary>
    private static void Release(Character* chara, Session session)
    {
        var held = chara->Timeline.BaseOverride;
        session.Released = held != session.BaseOverride ? held : (ushort)0;
        session.Away = true;
        chara->Timeline.BaseOverride = session.BaseOverride;
        chara->Mode = session.Mode;
        chara->ModeParam = session.ModeParam;
    }

    /// <summary>
    /// The body is back after a redraw: the released timeline plays again through <see cref="Play"/>, so checked against the new
    /// skeleton, and a paused one is paused in the play's own call at the time held before the redraw (<see cref="PlaybackHold.Replays"/>).
    /// A body clip a face played over goes back under it, and the face plays again over it (<see cref="PlayUnder"/>). Refused, the playback
    /// ends with why. A play the Timeline owns (<see cref="Session.OwnedReplay"/>) only ends the release: its rules play it again, and the hold
    /// and the pause stay as they are for them.
    /// </summary>
    private void Resume(Character* chara, Session session)
    {
        var released = session.Released ?? 0;
        session.Released = null;
        // The actor's own base override: the game plays it again itself.
        if (released == 0 && !session.OwnedReplay)
            session.Away = false;
        if (PlaybackHold.Replays(released, session.OwnedReplay, session.PlayingFace, session.Away, session.Paused, session.Hold) is not { } replay)
            return;
        if (replay.Under
                ? PlayUnder(chara, session, replay)
                : Play(replay.Body, session.Timeline == replay.Body ? session.Fingerprint : null, actorIndex: session.ObjectIndex, pausedAt: replay.PausedAt))
            return;
        var why = Error;
        StopSession(restore: true);
        Status = why;
        Error = why;
    }

    /// <summary>
    /// The body clip a face played over goes back under it after a redraw (phase 4 Task 10 (c)): as its base, checked against the new
    /// skeleton, the face's play kept as the session's. The face plays again over it when the playback replays it; the Timeline's own face its
    /// rules play again once the character shows, and until then the body clip stands as paused as the face did, its sounds held. A body
    /// clip the new skeleton refuses ends the playback's own replay with why; under the Timeline's own face it stays off, as before, and the
    /// face plays on.
    /// </summary>
    private bool PlayUnder(Character* chara, Session session, OwnReplay replay)
    {
        if (BodyProblem(session.ObjectIndex, replay.Body) is { } tooSmall)
        {
            if (replay.Face)
                return Fail(tooSmall);
            _log.Debug("The body clip under the face stays off after the redraw: {Why}", tooSmall);
            return true;
        }
        StartBody(chara, session, replay.Body, replay.KeepsFace);
        if (replay.Face)
            return Play(session.Timeline, session.Fingerprint, face: true, actorIndex: session.ObjectIndex, pausedAt: replay.PausedAt);
        if (session.SpeedSet)
            Apply(chara, session);
        if (session.Paused)
        {
            // The late hold holds what began since this start only, not every sound in reach since the face's play before the redraw (review F1).
            session.PlayedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            session.PausedAt = session.PlayedAt;
        }
        return true;
    }

    /// <summary>
    /// Holds slot speeds and, while paused, the matched controls' speed and the held time. The game
    /// carries slot speed over to the controls itself; a pause must not wait for that, and
    /// <paramref name="resuming"/> restarts controls the pause stopped.
    /// </summary>
    private void Apply(Character* chara, Session session, bool resuming = false) => Apply(chara, session, session.Paused, session.Hold, resuming);

    /// <summary><see cref="Apply(Character*, Session, bool)"/> as if the session were <paramref name="paused"/> at <paramref name="held"/>.</summary>
    private void Apply(Character* chara, Session session, bool paused, float? held, bool resuming = false)
    {
        var speed = paused ? 0 : session.Speed;
        ref var sequencer = ref chara->Timeline.TimelineSequencer;
        foreach (var slot in SpeedSlots)
            if (sequencer.TimelineSpeeds[(int)slot] != speed)
                sequencer.SetSlotSpeed(slot, speed);
        if (session.Fingerprint is not { } fingerprint || !paused && !resuming)
            return;
        foreach (var address in Matching(chara, fingerprint))
        {
            var control = (hkaDefaultAnimationControl*)address;
            if (paused || control->PlaybackSpeed == 0)
                control->PlaybackSpeed = speed;
            if (paused && held is { } hold)
                control->LocalTime = AnimationPreviewRules.ClampTime(hold, control->Binding.ptr->Animation.ptr->Duration);
        }
    }

    private int WriteTime(Character* chara, string fingerprint, float seconds)
    {
        var matches = Matching(chara, fingerprint);
        foreach (var address in matches)
        {
            var control = (hkaDefaultAnimationControl*)address;
            control->LocalTime = AnimationPreviewRules.ClampTime(seconds, control->Binding.ptr->Animation.ptr->Duration);
        }
        return matches.Count;
    }

    /// <summary> The time of the matched control with the most weight, or with <paramref name="newest"/> the one started last. </summary>
    private float? ReadTime(Character* chara, string fingerprint, bool newest = false)
    {
        var best = Pick(chara, fingerprint, newest);
        return best == null || !float.IsFinite(best->LocalTime) ? null : best->LocalTime;
    }

    private hkaDefaultAnimationControl* Pick(Character* chara, string fingerprint, bool newest)
    {
        var matches = Matching(chara, fingerprint);
        Span<float> weights = matches.Count <= 64 ? stackalloc float[matches.Count] : new float[matches.Count];
        for (var i = 0; i < matches.Count; i++)
            weights[i] = ((hkaDefaultAnimationControl*)matches[i])->Weight;
        var index = AnimationPreviewRules.PickControl(weights, newest);
        return index < 0 ? null : (hkaDefaultAnimationControl*)matches[index];
    }

    /// <summary>
    /// Every live control, in every partial skeleton and both animated-skeleton buffers, whose
    /// binding fingerprint (<see cref="RuntimeCaptureCache.BindingFingerprint"/>) is <paramref name="fingerprint"/>.
    /// The list is reused; read it before the next call.
    /// </summary>
    private List<nint> Matching(Character* chara, string fingerprint)
    {
        _matches.Clear();
        var drawn = chara->GetCharacterBase();
        if (drawn == null || drawn->Skeleton == null)
            return _matches;
        var skeleton = drawn->Skeleton;
        if (skeleton->PartialSkeletonCount is <= 0 or > MaximumPartials || skeleton->PartialSkeletons == null)
            return _matches;
        for (var p = 0; p < skeleton->PartialSkeletonCount; p++)
        {
            var partial = &skeleton->PartialSkeletons[p];
            if (partial->SkeletonResourceHandle == null)
                continue;
            string? resource = null;
            for (var buffer = 0; buffer < 2; buffer++)
            {
                var animated = partial->GetHavokAnimatedSkeleton(buffer);
                if (animated == null || animated->Skeleton == null)
                    continue;
                try { AnimationNative.ValidateArray(animated->AnimationControls, MaximumControls, "animation controls"); }
                catch (InvalidDataException) { continue; }
                for (var i = 0; i < animated->AnimationControls.Length; i++)
                {
                    var control = animated->AnimationControls[i].Value;
                    if (control == null || control->Binding.ptr == null || control->Binding.ptr->Animation.ptr == null)
                        continue;
                    resource ??= partial->SkeletonResourceHandle->FileName.Utf8();
                    // A live motion copy counts as the clip it stands for, so pause, seek and time reads still find it.
                    if (!LiveBindings.TryGet((nint)control->Binding.ptr, out _, out var print))
                        try { print = _bindings.BindingFingerprint(control->Binding.ptr, animated->Skeleton, resource); }
                        catch (InvalidDataException) { continue; }
                    if (string.Equals(print, fingerprint, StringComparison.Ordinal) && !_matches.Contains((nint)control))
                        _matches.Add((nint)control);
                }
            }
        }
        return _matches;
    }

    private Session Capture(IGameObject actor, Character* chara)
    {
        var speeds = new float[SpeedSlots.Length];
        for (var i = 0; i < SpeedSlots.Length; i++)
            speeds[i] = chara->Timeline.TimelineSequencer.TimelineSpeeds[(int)SpeedSlots[i]];
        return new Session
        {
            ObjectIndex = actor.ObjectIndex,
            GameObjectId = actor.GameObjectId,
            Address = actor.Address,
            Name = actor.Name.TextValue,
            Mode = chara->Mode,
            ModeParam = chara->ModeParam,
            BaseOverride = chara->Timeline.BaseOverride,
            Speeds = speeds,
            DrawOffset = chara->GameObject.DrawOffset,
            GameOffset = GameOffset(chara),
            SeatedMode = chara->Mode is CharacterModes.InPositionLoop or CharacterModes.EmoteLoop && chara->ModeParam is >= 1 and <= 3
                ? chara->ModeParam
                : (byte)0,
        };
    }

    private string? TimelineKey(ushort timelineId)
        => _data.GetExcelSheet<ActionTimeline>().GetRowOrDefault(timelineId)?.Key.ExtractText();

    /// <summary>
    /// The draw offset the game gives the actor itself, under any Simple Heels offset: a chair sit on furniture moves
    /// it onto the seat this way (0, -0.5, 0.42 on an inn bed's edge, seen 2026-10-27). Simple Heels adds its offset
    /// inside SetDrawOffset, so setting 0 shows what it adds; the game's offset is put back at once.
    /// </summary>
    private static Vector3 GameOffset(Character* chara)
    {
        Vector3 drawn = chara->GameObject.DrawOffset;
        chara->GameObject.SetDrawOffset(0, 0, 0);
        var game = drawn - (Vector3)chara->GameObject.DrawOffset;
        chara->GameObject.SetDrawOffset(game.X, game.Y, game.Z);
        return game;
    }

    /// <summary>
    /// Keeps the actor's draw offset at <see cref="Session.HeldOffset"/>, or puts the game's own offset back when there
    /// is none. Simple Heels drops its heel offset only in the sitting modes, so a sitting clip in AnimLock floats by the
    /// heels; and the sitting modes play their own loop instead of the clip (seen in game 2026-10-27). Simple Heels takes
    /// a SetDrawOffset as the base it adds the heels to, so the base is set to what cancels them. Without Simple Heels
    /// the base is the offset itself.
    /// </summary>
    private static void HoldOffset(Character* chara, Session session)
    {
        if (session.HeldOffset is not { } held)
        {
            if (session.OffsetBase != null)
            {
                session.OffsetBase = null;
                chara->GameObject.SetDrawOffset(session.GameOffset.X, session.GameOffset.Y, session.GameOffset.Z);
            }
            return;
        }
        Vector3 current = chara->GameObject.DrawOffset;
        if (Vector3.Distance(current, held) <= OffsetTolerance)
            return;
        var offsetBase = (session.OffsetBase ?? session.GameOffset) + held - current;
        session.OffsetBase = offsetBase;
        chara->GameObject.SetDrawOffset(offsetBase.X, offsetBase.Y, offsetBase.Z);
    }

    /// <summary> The base a stop owes, an update on: it waits on, plays, or is dropped (<see cref="AnimationPreviewRules.OwedBase"/>). </summary>
    private void WaitOwedBase()
    {
        if (_owedBase is not { } owed)
            return;
        owed.Waited++;
        var chara = OwedActor(owed);
        switch (AnimationPreviewRules.OwedBase(owed.Waited, ours: chara != null, bodyDrawn: chara != null && BodyDrawn(chara)))
        {
            case OwedBaseStep.Drop:
                _owedBase = null;
                break;
            case OwedBaseStep.Play:
                PlayOwedBase();
                break;
        }
    }

    /// <summary> Plays the base a stop owes now, when its actor still has it. </summary>
    private void PlayOwedBase()
    {
        if (_owedBase is not { } owed)
            return;
        _owedBase = null;
        var chara = OwedActor(owed);
        if (chara != null)
            chara->Timeline.TimelineSequencer.PlayTimeline(owed.BaseOverride != 0 ? owed.BaseOverride : IdleTimeline);
    }

    /// <summary> The actor of an owed base play while it is the same object, in GPose, with the base override the stop gave back; else null. </summary>
    private Character* OwedActor(OwedBasePlay owed)
    {
        if (!_clientState.IsGPosing || _objects[owed.ObjectIndex] is not ICharacter actor || actor.Address != owed.Address || actor.GameObjectId != owed.GameObjectId)
            return null;
        var chara = (Character*)actor.Address;
        return chara->Timeline.BaseOverride == owed.BaseOverride ? chara : null;
    }

    /// <summary>
    /// Ends the session; with <paramref name="restore"/> and still in GPose, puts the actor back as Brio does. Its own base plays a few
    /// updates later (<see cref="AnimationPreviewRules.OwedBase"/>), unless <paramref name="last"/> says no update comes any more.
    /// </summary>
    private void StopSession(bool restore, bool last = false)
    {
        var session = _session;
        if (session == null)
            return;
        _session = null;
        // Held at speed 0, a sound would never end.
        ReleaseSounds(session, stop: true);
        if (!restore || !_clientState.IsGPosing)
            return;
        RestoreHeldExpressions(session);
        var chara = SessionActor(session);
        if (chara == null)
            return;
        try
        {
            if (session.SpeedSet)
                for (var i = 0; i < SpeedSlots.Length; i++)
                    chara->Timeline.TimelineSequencer.SetSlotSpeed(SpeedSlots[i], session.Speeds[i]);
            session.HeldOffset = null;
            HoldOffset(chara, session);
            ClearOverlay(chara, session);
            if (session.BodyPlayed)
            {
                chara->Timeline.BaseOverride = session.BaseOverride;
                chara->Mode = session.Mode;
                chara->ModeParam = session.ModeParam;
                // One still owed from before, mostly another actor's, plays first.
                PlayOwedBase();
                _owedBase = new OwedBasePlay(session.ObjectIndex, session.GameObjectId, session.Address, session.BaseOverride);
                if (last || !BodyDrawn(chara))
                    PlayOwedBase();
            }
            if (session.FacePlayed)
                chara->Timeline.TimelineSequencer.PlayTimeline(NeutralFaceTimeline);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Could not restore the character after the animation preview playback.");
        }
    }

    /// <summary>
    /// The posing actor: the GPose target when it is a GPose character, else the posed copy of the
    /// player. Characters of the world (below index 200) never are: they outlive GPose, and one left
    /// locked in a preview would stay that way.
    /// </summary>
    private ICharacter? GPoseActor()
    {
        if (!_clientState.IsGPosing)
            return null;
        if (_actor != null)
            return _actor.GPose();
        if (_targets.GPoseTarget is ICharacter { Address: not 0, ObjectIndex: >= FirstGPoseIndex } target)
            return target;
        return _objects[Actors.YourCopy.Index] is ICharacter { Address: not 0 } posed ? posed : null;
    }

    /// <summary>The character the bone reads are for: the workspace's actor, else the GPose actor, else your own character.</summary>
    private IGameObject? ReadActor() => _actor != null ? _actor.Reads() : (IGameObject?)GPoseActor() ?? _objects.LocalPlayer;

    /// <summary> The GPose character at <paramref name="index"/>; never a character of the world, for the same reason. </summary>
    private ICharacter? GPoseCharacter(ushort index)
        => _clientState.IsGPosing && index >= FirstGPoseIndex && _objects[index] is ICharacter { Address: not 0 } actor ? actor : null;

    private Character* SessionActor(Session session)
    {
        var current = _objects[session.ObjectIndex];
        return current is ICharacter && current.Address == session.Address && current.GameObjectId == session.GameObjectId
            ? (Character*)current.Address
            : null;
    }

    private string? Problem(ICharacter? actor)
    {
        if (!_clientState.IsGPosing)
            return "Enter GPose to play the preview.";
        if (actor == null)
            return "No character to play on.";
        var chara = (Character*)actor.Address;
        if (chara->Mode is CharacterModes.Mounted or CharacterModes.RidingPillion)
            return "Dismount to play the preview.";
        // The body skeleton, not just its holder: a redraw keeps the holder while it loads the body again, and a play then is refused.
        return BodyDrawn(chara) ? null : "The character is not drawn.";
    }

    /// <summary> The running session and its actor, or why there is none (ending a session whose actor is gone). </summary>
    private string? Current(out Session session, out Character* chara)
    {
        session = _session!;
        chara = null;
        if (_session == null)
            return "Play the preview first.";
        if (!_clientState.IsGPosing)
        {
            End("GPose ended. Playback stopped.");
            return "Enter GPose to play the preview.";
        }
        chara = SessionActor(session);
        if (chara != null)
            return null;
        End("The character left. Playback stopped.");
        return "The character is gone.";
    }

    private void End(string status)
    {
        // The posed player may be gone while GPose goes on; its held expression still plays again.
        if (_session is { } session)
        {
            ReleaseSounds(session, stop: true);
            if (_clientState.IsGPosing)
                RestoreHeldExpressions(session);
        }
        _session = null;
        Status = status;
    }

    /// <summary>
    /// Pauses GPose's held expressions for the posed player (<see cref="GPoseExpressionRecords"/>), keeping each one's
    /// emote for the stop; a newer pick in the same record replaces it. Other actors have none. True when one was paused.
    /// </summary>
    private bool PauseHeldExpressions(Session session)
    {
        if (session.ObjectIndex != Actors.YourCopy.Index || !HeldExpressionRecords(out var start, out var found))
            return false;
        var controller = new Span<byte>(start, EventGPoseController.StructSize);
        var paused = false;
        foreach (var at in found)
        {
            var emote = BinaryPrimitives.ReadUInt16LittleEndian(controller[at..]);
            if (emote == 0)
                continue;
            session.HeldExpressions[at] = emote;
            BinaryPrimitives.WriteUInt16LittleEndian(controller[at..], 0);
            paused = true;
        }
        return paused;
    }

    /// <summary> Puts paused expressions back where their record still names the player and nothing was picked since. </summary>
    private void RestoreHeldExpressions(Session session)
    {
        if (session.HeldExpressions.Count == 0)
            return;
        try
        {
            if (!HeldExpressionRecords(out var start, out var found))
                return;
            var controller = new Span<byte>(start, EventGPoseController.StructSize);
            foreach (var (at, emote) in session.HeldExpressions)
                if (found.Contains(at) && BinaryPrimitives.ReadUInt16LittleEndian(controller[at..]) == 0)
                    BinaryPrimitives.WriteUInt16LittleEndian(controller[at..], emote);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Could not put GPose's held expression back after the animation preview playback.");
        }
        finally
        {
            session.HeldExpressions.Clear();
        }
    }

    /// <summary> GPose's controller and the emote fields of its records naming the local player; false outside GPose. </summary>
    private bool HeldExpressionRecords(out byte* controller, out List<int> found)
    {
        controller = null;
        found = [];
        if (!_clientState.IsGPosing || _objects.LocalPlayer is not { Address: not 0 } player)
            return false;
        var events = EventFramework.Instance();
        if (events == null)
            return false;
        controller = (byte*)&events->EventSceneModule.EventGPoseController;
        found = GPoseExpressionRecords.Find(new ReadOnlySpan<byte>(controller, EventGPoseController.StructSize), (ulong)player.Address, player.EntityId);
        return true;
    }

    /// <summary> Empties the face slot, and the timeline it falls back to, so nothing holds the face. </summary>
    private static void ClearFaceSlot(Character* chara)
    {
        ref var sequencer = ref chara->Timeline.TimelineSequencer;
        if (sequencer.GetSchedulerTimeline(FaceSlot) == null && sequencer.TimelineIds[(int)FaceSlot] == 0)
            return;
        sequencer.TimelineIds2[(int)FaceSlot] = 0;
        sequencer.TimelineIds3[(int)FaceSlot] = 0;
        sequencer.TimelineIds4[(int)FaceSlot] = 0;
        sequencer.SetSlotTimeline(FaceSlot, 0);
    }

    /// <summary>
    /// Ends the upper body or additive timeline the session played over the base, while its slot still holds it, so it
    /// doesn't play on over the next clip or after a stop. Played this way one plays once (emote/u_clap ended after its 3 s
    /// though the sheet loops it); emptying the slot lets it finish that pass (seen in game 2026-11-11).
    /// </summary>
    private static void ClearOverlay(Character* chara, Session session)
    {
        if (session.Overlay is not { } overlay)
            return;
        session.Overlay = null;
        ref var sequencer = ref chara->Timeline.TimelineSequencer;
        var slot = (int)overlay.Slot;
        if (sequencer.TimelineIds[slot] != overlay.Timeline)
            return;
        if (sequencer.TimelineIds2[slot] == overlay.Timeline)
            sequencer.TimelineIds2[slot] = 0;
        if (sequencer.TimelineIds3[slot] == overlay.Timeline)
            sequencer.TimelineIds3[slot] = 0;
        if (sequencer.TimelineIds4[slot] == overlay.Timeline)
            sequencer.TimelineIds4[slot] = 0;
        sequencer.SetSlotTimeline(overlay.Slot, 0);
    }

    private bool Fail(string error)
    {
        Error = error;
        return false;
    }

    private bool Succeed(string status)
    {
        Status = status;
        Error = string.Empty;
        return true;
    }

    private void RequireFrameworkThread()
    {
        if (!_framework.IsInFrameworkUpdateThread)
            throw new InvalidOperationException("Animation playback must run on the framework thread.");
    }

    /// <summary> Puts the actor back when still posing; waits briefly when called off the framework thread. </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _framework.Update -= OnUpdate;
        if (_session == null && _owedBase == null)
            return;
        try
        {
            if (_framework.IsInFrameworkUpdateThread)
                Unload();
            else
                _framework.RunOnFrameworkThread(Unload).Wait(DisposeWait);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Could not restore the character while unloading.");
        }

        void Unload()
        {
            StopSession(restore: true, last: true);
            PlayOwedBase();
        }
    }
}
