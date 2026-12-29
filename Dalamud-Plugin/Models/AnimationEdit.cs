using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Models;

[Flags]
internal enum PoseComponents { None = 0, Position = 1, Rotation = 2, Scale = 4, All = 7 }
// Journals store destinations by number. Library: a save whose only file is an Instant Edit expression library's PAP.
// NewOption: a copy into a new option of an existing mod (see AnimationBakeRequest.Option).
internal enum AnimationDestination { NewMod, InPlace, Library, NewOption }
// Journals store operations by number. BakeOffsets (LivePose bakes) and 2-5 belonged to
// operations that were removed (startup transitions, slot swaps, facial expressions,
// retiming) and stay unused so those older journals still load and undo.
internal enum AnimationOperation { BakeOffsets = 0, RepairSkeleton = 1, ExcludeBones = 6, EditTimeline = 7, CopyFaces = 8 }
internal enum SkeletonResolutionState { Searching, Matched, Ambiguous, Incompatible }
internal enum SkeletonSourceKind { Collection, Game, Mod }
// The shared body skeleton layouts, each extending the one before it: the game's own,
// then IVCS's iv_ bones, then YAS's ya_ bones. Animations bind bones by index, and
// these are the indices other players' skeletons and sync plugins expect.
internal enum SkeletonStandard { Vanilla, Ivcs, IvcsYas }
internal sealed record BoneTransform(Vector3 Position, Quaternion Rotation, Vector3 Scale);
internal sealed record SkeletonBone(string Name, short Parent, byte LockTranslation, BoneTransform Reference);
internal sealed record SkeletonPartition(string Name, short Start, short Count);
internal sealed record SkeletonDescription(string Name, string Fingerprint, ImmutableArray<SkeletonBone> Bones,
    ImmutableArray<string> FloatNames, ImmutableArray<float> ReferenceFloats, ImmutableArray<SkeletonPartition> Partitions)
{
    // Beside the record, not in it: a field would count in its equality, go along with a copy and be saved.
    private static readonly ConditionalWeakTable<SkeletonDescription, PoseRig> Rigs = [];

    /// <summary>The bones as the posing solvers take them, made once per skeleton. Any thread.</summary>
    public static implicit operator PoseRig(SkeletonDescription skeleton) => Rigs.GetValue(skeleton, static own =>
        new(own.Name, [.. own.Bones.Select(bone => new RigBone(bone.Name, bone.Parent, MotionTransform.From(bone.Reference)))]));
}
internal sealed record AnimationSourceIdentity(ImmutableArray<string> MappedGamePaths, string? MappedModel,
    string? PapModel, string? CanonicalModel, string MappingFingerprint)
{
    public ImmutableArray<string> MappedGamePaths { get; init; } = MappedGamePaths.IsDefault ? [] : MappedGamePaths;
}
// The main skeleton of one skeleton file, or with LeadingBones only its first bones: a
// predictive animation made before a skeleton mod appended bones needs exactly those.
// Journals saved before only main skeletons were read also name a Variant, the mapper
// skeleton they meant; it is ignored on load.
internal sealed record SkeletonSource(SkeletonSourceKind Kind, AnimationResource Resource,
    ImmutableArray<string> MappedGamePaths = default, string? CanonicalModel = null, string MappingFingerprint = "",
    int LeadingBones = 0)
{
    public ImmutableArray<string> MappedGamePaths { get; init; } = MappedGamePaths.IsDefault ? [] : MappedGamePaths;
}
internal sealed record SkeletonCandidate(SkeletonSource Source, SkeletonDescription Skeleton, long Rank, string Rationale);
/// <summary>A standard layout's skeleton for the clip's model, and where it was found.</summary>
internal sealed record StandardSkeleton(SkeletonStandard Standard, SkeletonDescription Skeleton, string Origin);
internal sealed record SkeletonResolution(SkeletonResolutionState State, ImmutableArray<SkeletonCandidate> Candidates,
    SkeletonCandidate? Selected = null, string? Reason = null,
    // The source-skeleton bone each of the clip's transform tracks drives, in track
    // order. Resolutions recorded before this was kept load with none.
    ImmutableArray<short> TrackBones = default,
    // The standard skeletons found for the clip's model, smallest first; skeleton
    // repair retargets onto one of them. Older resolutions load with none.
    ImmutableArray<StandardSkeleton> Standards = default,
    // The character's race when the clip is another race's (e.g. "c0801"), and that race's
    // standard skeletons, smallest first. Older resolutions load with none.
    string? ActorModel = null, ImmutableArray<StandardSkeleton> ActorStandards = default)
{
    public ImmutableArray<short> TrackBones { get; init; } = TrackBones.IsDefault ? [] : TrackBones;
    public ImmutableArray<StandardSkeleton> Standards { get; init; } = Standards.IsDefault ? [] : Standards;
    public ImmutableArray<StandardSkeleton> ActorStandards { get; init; } = ActorStandards.IsDefault ? [] : ActorStandards;
}
/// <summary>
/// The race a borrowed clip is rebuilt for and the standard skeleton it is rebuilt onto. Without a
/// <paramref name="Model"/> it is a repair onto a standard of the clip's own race, edited on that standard as well.
/// </summary>
internal sealed record RaceRebuild(string? Model, StandardSkeleton Target);
// A bone's adjustments in a .livepose file: its stacks in order, each with whether it is an IK stack.
internal sealed record PoseBoneId(string Name, int Partial, int Slot = 0);
internal sealed record PoseStack(Vector3 Position, Quaternion Rotation, Vector3 Scale, PoseComponents Propagate, bool Ik);
internal sealed record PoseBone(PoseBoneId Id, ImmutableArray<PoseStack> Stacks);
internal sealed record AnimationResource(string GamePath, string ResolvedPath, string Hash, string? ModDirectory = null,
    string? ModRoot = null, string? RelativePath = null, string? ModName = null);
internal sealed record AnimationClip(string GamePath, string Name, int BindingIndex, int Partial,
    ushort Timeline, string SkeletonPath, string SkeletonFingerprint = "", SkeletonDescription? TargetSkeleton = null,
    SkeletonResolution? Resolution = null, string BindingFingerprint = "", string SourceContext = "", string? LastOperationError = null,
    AnimationSourceIdentity? SourceIdentity = null, float Duration = 0, bool IsLoop = false);
// ExpressionTimeline is set for an expression (an emote such as /smile playing a face on the
// face skeleton): its own timeline file, chara/action/facial/pose/<name>.tmb, as the collection
// resolved it. The face motion is Clip; the timeline is a file of its own, not part of the PAP.
// ActorIndex is the object the animation was captured from: 0 for your own character, 200 or
// more for a GPose actor. Captures journaled before it was kept load as your own character's.
// Captures journaled before LivePose was dropped also hold a Pose; it is ignored on load.
// FacePacks are the face packs (TMPP, such as "emot/dance") the clip's action timeline and its startup's load, as the
// collection resolves them: a vanilla emote's face events, in its PAP's own timeline, play from them. Captures journaled
// before they were kept have none.
internal sealed record AnimationCapture(string Id, ulong ActorId, long ActorAddress, Guid CollectionId,
    string CollectionName, string DisplayName, AnimationClip Clip, AnimationClip? Startup,
    ImmutableArray<string> FamilyPaths, ImmutableArray<AnimationResource> Sources,
    DateTime CapturedUtc, bool Playing, string? UnavailableReason = null,
    ImmutableArray<string> LoadedResourcePaths = default,
    ImmutableDictionary<string, ImmutableArray<string>>? ResourceAliases = null,
    AnimationResource? ExpressionTimeline = null, ushort ActorIndex = 0, ImmutableArray<string> FacePacks = default)
{
    public ImmutableArray<string> LoadedResourcePaths { get; init; } = LoadedResourcePaths.IsDefault ? [] : LoadedResourcePaths;
    public ImmutableArray<string> FacePacks { get; init; } = FacePacks.IsDefault ? [] : FacePacks;
    public ImmutableDictionary<string, ImmutableArray<string>> ResourceAliases { get; init; } =
        ResourceAliases ?? ImmutableDictionary<string, ImmutableArray<string>>.Empty;
}
/// <summary>
/// The option a New mod or New option save puts its files in: <paramref name="Group"/>'s <paramref name="Option"/> in the mod
/// <paramref name="ModDirectory"/>. For New mod <paramref name="ModDirectory"/> is the request's ModName. <paramref name="Existing"/>: a New
/// option save into an option the mod already has, which keeps its other files and maps the save's files over what it mapped there.
/// <paramref name="Single"/>: a New mod save of one actor, whose group is made single-select.
/// </summary>
internal sealed record AnimationOptionTarget(string ModDirectory, string Group, string Option, bool Existing = false, bool Single = false);
/// <summary>
/// A mod's settings in <paramref name="Collection"/> before a save turned its option on there: on or off, its priority, the
/// options picked in the option's group, and whether they came from a parent collection (or nowhere: never set there).
/// </summary>
internal sealed record CollectionBefore(Guid Collection, bool Enabled, int Priority, IReadOnlyList<string> GroupOptions, bool Inherited)
{
    /// <summary>The options picked in every group of the mod, by group; null where not read.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Groups { get; init; }
}
/// <summary>
/// What a save set in its actor's collection: the mod turned on, its new priority (null: left), the group's options; and
/// <see cref="Groups"/>, every group's picks as the save left them (null until read, then undo can't tell they're unchanged).
/// </summary>
internal sealed record CollectionChange(bool Enable, int? Priority, IReadOnlyList<string> Options)
{
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Groups { get; init; }
}
// LivePose bakes journaled the offsets they baked too (SelectedBones, Components); they are ignored on load.
internal sealed record AnimationBakeRequest(Guid Id, AnimationCapture Capture, AnimationDestination Destination,
    string ModName, bool IncludeStartup, AnimationOperation Operation,
    // Retained for old journal deserialization only; never bypasses source compatibility.
    bool AllowClosestSkeletonRepair = false,
    // Animated bones, by name, that a rebake leaves without a track so nothing in
    // the animation drives them any more. Older journals load with none.
    ImmutableArray<string> ExcludedBones = default,
    // The standard skeleton a repair retargets onto. Repairs journaled before this
    // retargeted onto the live skeleton and load with none.
    SkeletonStandard? RepairTarget = null,
    // What a timeline edit changes; null for every other operation.
    AnimationTimelineEdit? Timeline = null,
    // The race a timeline save rebuilds for (e.g. "c0801"), whose standard RepairTarget names;
    // null for the clip's own race, as in older journals.
    string? RepairModel = null,
    // The skeleton a decode or replacement retargets onto in place of the standard RepairTarget names: another clip's own
    // (an instant startup follows its loop's). Never journaled.
    [property: System.Text.Json.Serialization.JsonIgnore] SkeletonDescription? RepairSkeleton = null)
{
    public ImmutableArray<string> ExcludedBones { get; init; } = ExcludedBones.IsDefault ? [] : ExcludedBones;

    /// <summary>The option the save's files go in; null for In place and Library, and in journals written before options.</summary>
    public AnimationOptionTarget? Option { get; init; }

    /// <summary>
    /// Whether a timeline save writes the clip's silent twin (the no-sounds copy beside it); false writes none, and an In place save takes out
    /// the one the mod maps for the clip. Journals written before the option load with it on.
    /// </summary>
    public bool SilentTwin { get; init; } = true;

    /// <summary>The saves of one Save every actor that this one belongs to, undone together; null for a save on its own.</summary>
    public Guid? Batch { get; init; }
}
/// <summary>
/// A timeline edit of one clip: the loop, or its startup when <paramref name="Startup"/> is set.
/// The rewritten timeline itself travels in the staged file. <paramref name="EntryIndex"/> is the
/// clip's timeline inside its PAP, or -1 for an expression's timeline, a TMB file of its own.
/// <paramref name="DurationSeconds"/> is the clip's new length when it changed, which resamples
/// its motion. <paramref name="Motion"/> are the bone layers baked into the motion. With neither,
/// the motion stays byte for byte. Journals written before bone layers load with none.
/// <paramref name="MotionBaseHash"/> is the hash of the file whose motion the layers were baked onto, kept beside
/// the journal so the edit can be opened again with its layers (Edit again); null without layers,
/// with a new length, and in journals written before Edit again.
/// <paramref name="Cuts"/> is how the motion was cut (parts, joins, loop seam), applied before the
/// layers; null keeps it whole, as in journals written before cuts. With cuts,
/// <paramref name="DurationSeconds"/> always holds the output length.
/// <paramref name="Face"/> is the face a face session saved (its layers are <paramref name="Motion"/>, in the face's own
/// frames); null for every other edit, and in journals written before faces.
/// </summary>
internal sealed record AnimationTimelineEdit(bool Startup, int EntryIndex, float? DurationSeconds,
    ImmutableArray<MotionLayer> Motion = default, string? MotionBaseHash = null, MotionCuts? Cuts = null,
    ImmutableDictionary<string, string>? CutSounds = null, AnimationFaceEdit? Face = null)
{
    // A journal from before a kind was removed opens without its layers of that kind.
    public ImmutableArray<MotionLayer> Motion { get; init; } = MotionLayerKinds.WithoutRemoved(Motion);

    /// <summary>
    /// The partner tracks of <see cref="Motion"/>'s link layers the bake applies them with, as the save or preview took them; null leaves
    /// every link out. Never journaled: Edit again brings the links back, and they follow the partner as it is then.
    /// </summary>
    [JsonIgnore]
    public MotionLinkSet? Links { get; init; }

    /// <summary>
    /// The content (<see cref="LinkTrack.Print"/>) of each partner track the save baked an active link layer with, by layer key: Edit again
    /// tells by them whether the partner changed since. Null without links, and in journals written before links.
    /// </summary>
    public ImmutableDictionary<string, string>? LinkPrints { get; init; }

    /// <summary>
    /// The frames of the sounds each penetration layer of <see cref="Motion"/> placed on its strokes, by layer key: the file holds them
    /// as plain sounds, and Edit again makes them the layer's again. Null without any, and in journals written before them.
    /// </summary>
    public ImmutableDictionary<string, ImmutableArray<int>>? StrokeHits { get; init; }

    /// <summary>
    /// For an All races copy, the bones that take their motion from the edited file's own result instead of their layers
    /// (<see cref="Services.Animations.RaceCopies.Keep"/>). Null for every other bake. Never journaled.
    /// </summary>
    [JsonIgnore]
    public Services.Animations.KeptMotion? Kept { get; init; }

    /// <summary>
    /// The game paths an All races save writes a copy of the edit to, each built for the race in its path (see <see cref="Services.Animations.RaceCopies"/>);
    /// empty for every other save, and in journals written before it. Edit again turns the switch back on by it.
    /// </summary>
    public ImmutableArray<string> RaceCopies { get; init; } = [];

    /// <summary>
    /// The game path of the other half of an emote's no-target pair the save also wrote with the saved motion, keeping its own timeline
    /// (see <see cref="Services.Animations.NoTargetPairs"/>): sp04_no_target.pap beside sp04.pap, or the reverse. Null when it wrote none,
    /// and in journals written before it.
    /// </summary>
    public string? NoTargetPair { get; init; }

    /// <summary>
    /// The bending props' own motion the save baked, by slot set, when one of them has bone layers (see
    /// <see cref="TimelineDocument.PropsLayered"/>): Edit again brings it back. Null otherwise, and in journals written before it.
    /// </summary>
    public ImmutableDictionary<ushort, PropMotion>? PropMotion { get; init; }

    /// <summary>
    /// The hash of each prop's motion from before the edit that is kept beside the journal, by slot set: the slot's weapon.pap an
    /// As saved prop's layers were baked onto. Null when none is kept.
    /// </summary>
    public ImmutableDictionary<ushort, string>? PropBaseHashes { get; init; }

    /// <summary>
    /// The hash of the slot weapon.pap the save wrote for each of its animated props, by slot set: the clip's own file doesn't change
    /// with a prop's layers, so Edit again tells by these that the mod is still as this edit saved it. Null without prop motion.
    /// </summary>
    public ImmutableDictionary<ushort, string>? PropFileHashes { get; init; }

    /// <summary>
    /// The race whose file the saved motion came from (Load as different race), such as "c0201": the file is read as saved while that race
    /// is chosen, not from that race's file again. Null for the file's own motion, and in journals written before it.
    /// </summary>
    public string? AsRace { get; init; }
}
/// <summary>
/// The face a face session saved: its file, its entry and motion name, where it starts on the timeline and its length
/// before and after, in frames. <paramref name="AfterFingerprint"/> is the saved face's binding: a file many faces share
/// (resident face.pap) changes with each of their saves, so Edit again finds the face by it, not by the file's hash.
/// </summary>
internal sealed record AnimationFaceEdit(string GamePath, int EntryIndex, string Motion, int Anchor, int SourceFrames, int Frames,
    string AfterFingerprint);
/// <summary>
/// One member of an animation family the player can switch between, such as the
/// standing idles or the ground-sitting set. Most are numbered files like
/// <c>emote/j_pose02_loop.pap</c>, but every family also has an unnumbered base
/// member in another directory: <c>resident/jmn.pap</c> is ground-sit 0.
/// </summary>
internal sealed record AnimationSlot(string Family, int Index, bool Startup);
internal sealed record AnimationDependencyManifest(ImmutableArray<AnimationResource> Resources,
    ImmutableDictionary<string, byte[]> Files, string ManipulationsJson = "[]");
internal sealed record AnimationEditResult(Guid Id, bool Success, string Message, string? ModDirectory = null);

/// <summary>
/// The Timeline window's unsaved edits of one clip, kept on disk so a plugin reload or a game crash doesn't
/// lose them. <paramref name="FileHash"/> and <paramref name="BaseHash"/> are the clip's file and the motion
/// its layers apply to: the edits come back only onto the same ones. The document's sound edits travel in
/// <paramref name="SoundEdits"/>, since JSON can't key a dictionary by <see cref="TimelineSoundKey"/>.
/// <paramref name="Format"/> is 0 for edits kept by a build from before <see cref="PlacesFormat"/>.
/// For an expression's face session <paramref name="BaseHash"/> is the face's base and <paramref name="FaceHash"/> the
/// face's file; null for every other clip, and in edits kept before faces.
/// <paramref name="Repair"/> and <paramref name="RepairModel"/> are the skeleton choice the edits were made on; null for Keep its own.
/// <paramref name="KeepOwn"/> says Keep its own was picked by hand, so it isn't taken for no choice; false in edits kept before it.
/// <paramref name="PropBaseHashes"/> are the hashes of the saved prop motion each As saved prop of the document starts from, by slot
/// set: the edits come back only onto the same ones. Null when there are none, and in edits kept before it.
/// <paramref name="AsRace"/> is the race the clip was loaded as (Load as different race), such as "c0201": the edits come back on that
/// race's motion. Null for the actor's own, and in edits kept before it.
/// </summary>
internal sealed record TimelineAutosave(AnimationCapture Capture, bool Startup, string FileHash, string? BaseHash,
    TimelineDocument Document, ImmutableArray<(TimelineSoundKey Key, TimelineSoundEdit Edit)> SoundEdits,
    ImmutableArray<TimelineImport> Imports, DateTime SavedUtc, int Format = 0, string? FaceHash = null,
    SkeletonStandard? Repair = null, string? RepairModel = null, bool KeepOwn = false,
    ImmutableDictionary<ushort, string>? PropBaseHashes = null, string? AsRace = null)
{
    /// <summary>The format whose prop summons keep their places: one without a place was put back where the game has it.</summary>
    public const int PlacesFormat = 1;

    [JsonIgnore] // Computed from Document; writing it would store the clip's PAP twice.
    public TimelineDocument Restored => Document with { SoundEdits = SoundEdits.ToImmutableDictionary(p => p.Key, p => p.Edit) };
}

/// <summary>
/// Durable transaction state; file recovery uses compare-before-write. Journals of LivePose bakes also hold the
/// offsets they cleared (PoseBefore, PoseAfter, OffsetsCleared, PoseClearOutcome); they are ignored on load.
/// </summary>
internal sealed class AnimationEditJournal
{
    public int Version { get; set; } = 3;
    public Guid Id { get; set; }
    public string State { get; set; } = "Prepared";
    public string Message { get; set; } = "";
    public AnimationBakeRequest Request { get; set; } = null!;
    public string ModDirectory { get; set; } = "";
    public string ModRoot { get; set; } = "";
    public List<AnimationFileChange> Files { get; set; } = [];
    public Dictionary<string, string> ModFileHashes { get; set; } = [];
    // A save into an option (Request.Option): the mod-relative folder its files go in, such as "instant_edit/Partner/"; null otherwise.
    public string? OptionFolder { get; set; }
    // New option, journaled before meta.json is written: whether the save makes the option's group, and the manipulations
    // it writes into the option. Undo takes the option out while it still maps what the save wrote; null before then.
    public bool OptionGroupCreated { get; set; }
    public List<string>? OptionManipulations { get; set; }
    // A save into an existing option (Request.Option.Existing), journaled with OptionManipulations (there only the ones the option didn't hold):
    // what the option mapped at each game path the save maps, null where it mapped nothing. Undo maps those again. Null otherwise.
    public Dictionary<string, string?>? OptionReplaced { get; set; }
    // A New option save into an option of a single-select group, existing or new: activation picks only that option, and undo puts the earlier pick back.
    public bool OptionSingle { get; set; }
    // A save of Save every actor into an option: the options of its group earlier saves of the batch turned on in other collections.
    // Where the collection inherits the mod's picks, activation leaves those out (each is another actor's). Null otherwise.
    public List<string>? BatchOthers { get; set; }
    // New option: the mod's settings in the actor's collection before the save turned its option on, and what the save set
    // there, saved before any change, so undo (and a rollback) takes back only that. Null until then, for every other save,
    // and in older journals.
    public CollectionBefore? Collection { get; set; }
    public CollectionChange? CollectionSet { get; set; }
    // Game paths this edit's timeline uses that an earlier edit added and this one found
    // already in place: undoing that earlier edit would take them away, so it waits for this one.
    public List<string> ReusedFiles { get; set; } = [];
    // The mod each of ReusedFiles was found in, by game path, where the save knew it: only that mod's earlier edit waits. A path
    // without one (face packs, and every path in older journals) holds an earlier edit of any mod that added it.
    public Dictionary<string, string> ReusedFrom { get; set; } = [];
    // Meta manipulations the edit adds to the mod (a placed prop's attach overrides); null for none.
    public AnimationManipulationEdit? Manipulations { get; set; }
    // The expression library file the save writes into a library mod other than its own; null for none, and in older journals.
    public AnimationLibraryEdit? Library { get; set; }
    // More files of the same library, one per race and face folder an All races save wrote lips for; empty in older journals.
    public List<AnimationLibraryEdit> RaceLibraries { get; set; } = [];
    // How many of RaceLibraries the commit may have written: none until every one passed its checks, then all of them, saved before
    // any is written, so a rollback after a refusal finds them never written.
    public int RaceLibrariesWritten { get; set; }
    // Sound and effect files the save adds to libraries; kept by Undo last save, removed only by a failed commit's rollback.
    public List<AnimationFileChange> LibraryFiles { get; set; } = [];
    // How many of LibraryFiles the commit got to, saved before each is written: a rollback touches no file past it.
    public int LibraryFilesWritten { get; set; }
    // Set with State "Activated": from then on the library files stay, whatever happens to the save.
    public bool LibraryFilesKept { get; set; }
    // Each library's name by its mod folder, for the commit's refusals; empty in older journals (the folder name stands in).
    public Dictionary<string, string> LibraryNames { get; set; } = [];
    // The game paths of LibraryFiles that an effect needs, not an import's own file: a clash there can't be renamed away.
    public List<string> LibraryDependencies { get; set; } = [];
    // Folders inside libraries the commit made for their files, saved before each is made: a rollback removes those left empty.
    public List<string> LibraryFolders { get; set; } = [];
    // The changes the save made to the mod's Sounds and effects switch, so Undo can take them back; empty in older journals.
    public List<Services.PenumbraMods.SilentTwinMeta.TwinEdit> TwinEdits { get; set; } = [];
    // In place: the twins the save took out of the switch with its clip's last sound and effect, each with the backup of its file
    // (BeforeHash; no staged copy, no AfterHash). Undo puts the file back where the switch maps it again; empty in older journals.
    public List<AnimationFileChange> DroppedTwins { get; set; } = [];
    // The changes the save made to its mod's Expressions and lip sync group, kept apart from TwinEdits: undo takes these back first,
    // as the group comes after the switch. Empty in older journals.
    public List<Services.PenumbraMods.SilentTwinMeta.TwinEdit> FacePackEdits { get; set; } = [];
    // The face packs the group mapped that the save's own replaced and that nothing maps any more, each with the backup of its file
    // beside the journal (BeforeHash; no staged copy, no AfterHash). Undo puts the file back; empty in older journals.
    public List<AnimationFileChange> DroppedFacePacks { get; set; } = [];
    // In place: the game prop slot files an earlier save added that this one takes out (the bending prop was removed or is
    // written again), one per mapping, AddedFor its animation, with the backup of its file (BeforeHash; no staged copy, no
    // AfterHash). Undo puts the files back and maps them beside the animation again; empty in older journals.
    public List<AnimationFileChange> DroppedFiles { get; set; } = [];
    // In place with lips in the mod's own pack: what the save changes in the mod's lip records, which Undo takes back. Null for none, and
    // in older journals, which are written back without it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModLipRecordsEdit? LipRecords { get; set; }
    // Set for a wind-up (MakeInstantStartup), whose journal otherwise reads as a timeline save; false in journals from before this existed.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WindUp { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    // Past "Keep for", kept only so its layers can be edited again (KeptLayers): its backups and staged copies are gone, so every undo treats
    // it as expired. Never taken back, even when "Keep for" is raised. False in older journals.
    public bool LayersOnly { get; set; }
    // With LayersOnly: the files the edit wrote as last found unchanged, so a later start hashes only those that differ in length or date.
    public List<KeptFile> KeptFiles { get; set; } = [];
}

/// <summary>A file a kept edit wrote (its full path), by its length and date when it was last found unchanged (<see cref="AnimationEditJournal.KeptFiles"/>).</summary>
internal sealed record KeptFile(string Target, long Length, DateTime WrittenUtc);

/// <summary>
/// The face library PAP a save writes into an expression library mod: <see cref="File"/>, at a fresh path the library's
/// default data maps. It isn't one of the journal's <c>Files</c>, so a new mod's undo still puts it back. A library the
/// save made (<see cref="Created"/>) is disabled on undo, never deleted. <see cref="Mixed"/> is set when the save copied a
/// mixed timeline's faces in: a later change to the library then leaves them on undo instead of refusing it.
/// <see cref="Automatic"/> marks a library the save made as the timelines' own (its marker says so).
/// </summary>
internal sealed class AnimationLibraryEdit
{
    public string ModDirectory { get; set; } = "";
    public string ModRoot { get; set; } = "";
    public bool Created { get; set; }
    public bool Mixed { get; set; }
    public bool Automatic { get; set; }
    public string Name { get; set; } = "";
    public string Pack { get; set; } = "";
    public AnimationFileChange File { get; set; } = null!;
    // A race file whose bytes an earlier race file of the save has: it maps that file (same target, staged copy and hash), written once by it.
    public bool SharedFile { get; set; }
    // Set once an undo turned the library the save made off, so a retry after a stop doesn't turn it off again.
    public bool Disabled { get; set; }
}

/// <summary>
/// The meta manipulations an edit adds (Penumbra JSON, one per entry of <see cref="Added"/>). A new mod carries them in
/// its default data. In place they go into every option of <see cref="ModRoot"/> that maps <see cref="For"/>, the
/// edited animation, and the ones there with the identifier of one of <see cref="Removed"/> go (a prop put back where
/// the game has it); <see cref="Changes"/> records each before the meta is written, so Undo can take them back.
/// </summary>
internal sealed class AnimationManipulationEdit
{
    public string For { get; set; } = "";
    public string ModDirectory { get; set; } = "";
    public string ModRoot { get; set; } = "";
    public List<string> Added { get; set; } = [];
    public List<string> Removed { get; set; } = [];
    public List<AnimationManipulationChange> Changes { get; set; } = [];
}

/// <summary>
/// One manipulation written into one option of a mod (<paramref name="Container"/>, see ModMetadata): what was
/// written, null when the edit took one out; and the one with the same identifier it replaced or took out there,
/// null when it held none.
/// </summary>
internal sealed record AnimationManipulationChange(string Container, string? Written, string? Replaced);
internal sealed record AnimationFileChange(string GamePath, string Target, string ModDirectory, string ModRoot,
    string RelativePath, string BeforeHash, string AfterHash, string Backup, string Staged,
    // Set only when an in-place rebake landed at a fresh path instead of
    // overwriting the original file. Null for journals written before this
    // existed, which is correctly read as "this file was not renamed".
    string? RenamedFromRelativePath = null,
    // Set for a file the edit added, such as an imported sound: the game path of the
    // edited animation, whose mappings in place gain one for this file too. Undo
    // removes the file and that mapping. Null for every edited file.
    string? AddedFor = null,
    // Set for an added copy whose original the mod maps to different files in different
    // options: the mod-relative file it was made from. Only the options mapping AddedFor to
    // that file map this copy; the copies of the others share its game path. Null maps it
    // wherever AddedFor is, as journals written before this existed did.
    string? AddedForFile = null,
    // Set for an added game path that shares another added file (a prop material's other
    // version folders): the game path of that file, whose Target, RelativePath and Staged
    // this entry carries. Nothing is staged or written for it; commit maps it with its
    // file and undo removes that mapping, never the file. Null for every other entry.
    string? AliasOf = null,
    // Set for an added copy of an All races save, and for the other half of a no-target pair, added beside
    // the edited file or renamed in place: a mod that outranks it at its game path is Penumbra's decision,
    // so activation checks its file, not what the path resolves to.
    bool RaceCopy = false,
    // Set for a clip's silent twin (SilentTwin), at the clip's game path: the clip plays there, so
    // activation checks its file, and only the Sounds and effects switch maps it.
    bool Twin = false,
    // Set for a twin: the mod-relative file of the clip it was stripped from, which ties it to that clip's entry where
    // several entries share one game path (the copies made from each of an original's files). Null on every other entry.
    string? TwinOf = null,
    // Set for a race copy of an All races save renamed over a file the edited option maps: the game path and mod-relative file
    // (as it was before the save) of the file whose option it is. The rename repoints only the containers mapping that game path
    // to that file or its twin, so another option sharing the old file keeps it. Null repoints every mapping, as journals from before this did.
    string? RenamedFor = null,
    string? RenamedForFile = null,
    // Set for a face pack the save puts into its own mod (ModFacePackMeta), a new file in its faces folder: only the mod's Expressions
    // and lip sync group maps it, and activation checks its file, as the group may be Off where the actor plays.
    bool FacePack = false,
    // Set for an added file of a library sound or effect copied into the mod (the copy, or a texture or sound the effect needs): another
    // mod may give the same bytes there (the library, or another mod's copy), so which mod wins is Penumbra's decision, and activation
    // checks its file, not what the path resolves to. In place it maps only beside its owner, whatever the mod's other options map there.
    bool SharedDependency = false,
    // Set for a mod's own file edited as that file (Apply preset to a mod), whether its option is on or off: the rename repoints every mapping
    // of it, at any game path in any option, and undo puts them back; activation checks its file, not what the path resolves to.
    bool EveryMapping = false);
