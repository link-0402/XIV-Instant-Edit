using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.TestSupport;
using static InstantEdit.TestSupport.Assertions;

static void Int(byte[] bytes, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), value);
Scenarios.Run(() => SkeletonRepairFixture.Run(Check, Reject));
Scenarios.Run(() => AnimationSlotFixture.Run(Check));
Scenarios.Run(() => AnimationRenameFixture.Run(Check, Reject));
Scenarios.Run(() => AnimationBonesFixture.Run(Check));
Scenarios.Run(() => ReferenceChannelsFixture.Run(Check));
Scenarios.Run(() => BrokenTracksFixture.Run(Check, Reject));
Scenarios.Run(() => ChartSkeletonFixture.Run(Check));
Scenarios.Run(() => MainSkeletonFixture.Run(Check, Reject));
Scenarios.Run(() => AnimationExportFixture.Run(Check, Reject));
Scenarios.Run(() => AnimationExportFixture.Presentation(Check));
Scenarios.Run(() => AnimationExportFixture.Rows(Check));
Scenarios.Run(() => AnimationExportFixture.RecordingScaleCases(Check));
Scenarios.Run(() => ModelSkeletonFixture.Run(Check, Reject));
Scenarios.Run(() => AnimationPreviewFixture.Run(Check, Reject));
Scenarios.Run(() => GPoseExpressionRecordsFixture.Run(Check));
Scenarios.Run(() => TimelineCatalogFixture.Run(Check, Reject));
Scenarios.Run(() => TimelineLibrariesFixture.Run(Check, Reject));
Scenarios.Run(() => TimelineLibraryCopiesFixture.Run(Check));
Scenarios.Run(() => SoundLibraryFixture.Run(Check, Reject));
Scenarios.Run(() => SoundLibraryViewsFixture.Run(Check, Reject));
Scenarios.Run(() => AnimationTimelineCommitFixture.Run(Check, Reject));
Scenarios.Run(() => TmbFileFixture.Run(Check, Reject));
Scenarios.Run(() => SilentTwinFixture.Run(Check, Reject));
Scenarios.Run(() => TimelineEditorFixture.Run(Check, Reject));
Scenarios.Run(() => LipSyncLinksFixture.Run(Check, Reject));
Scenarios.Run(() => LipWeightFixture.Run(Check, Reject));
Scenarios.Run(() => AudioFixture.Run(Check, Reject));
await Scenarios.RunAsync(() => SoundImportFixture.Run(Check, Reject));
await Scenarios.RunAsync(() => SaveStateFixture.Run(Check, Reject));
Scenarios.Run(() => ScdModelFixture.Run(Check, Reject));
Scenarios.Run(() => TimelineSoundFixture.Run(Check, Reject));
Scenarios.Run(() => TimelineWindowViewsFixture.Run(Check, Reject));
Scenarios.Run(() => MotionLayerFixture.Run(Check, Reject));
Scenarios.Run(() => MotionEditsFixture.Run(Check, Reject));
Scenarios.Run(() => LayerSyncFixture.Run(Check));
Scenarios.Run(() => TimingLinkFixture.Run(Check));
Scenarios.Run(() => BreakdownFixture.Run(Check, Reject));
Scenarios.Run(() => MotionPathsFixture.Run(Check));
Scenarios.Run(() => CurveViewFixture.Run(Check, Reject));
Scenarios.Run(() => PoseEditorFixture.Run(Check, Reject));
Scenarios.Run(() => BoneMapFixture.Run(Check));
Scenarios.Run(() => SymmetryLayerFixture.Run(Check, Reject));
Scenarios.Run(() => PinLayerFixture.Run(Check, Reject));
Scenarios.Run(() => PinFingersFixture.Run(Check, Reject));
Scenarios.Run(() => PenetrationSolverFixture.Run(Check, Reject));
Scenarios.Run(() => PenetrationFollowFixture.Run(Check, Reject));
Scenarios.Run(() => LimbSwingFixture.Run(Check));
Scenarios.Run(() => HipDragFixture.Run(Check, Reject));
Scenarios.Run(() => HeadDragFixture.Run(Check, Reject));
Scenarios.Run(() => DragChainFixture.Run(Check));
Scenarios.Run(() => TurnIkFixture.Run(Check, Reject));
Scenarios.Run(() => FixLayerFixture.Run(Check, Reject));
Scenarios.Run(() => ClippingFixture.Run(Check, Reject));
Scenarios.Run(() => NaturalJointsFixture.Run(Check, Reject));
Scenarios.Run(() => SwingLayerFixture.Run(Check, Reject));
Scenarios.Run(() => SmoothMotionFixture.Run(Check, Reject));
Scenarios.Run(() => NoiseLayerFixture.Run(Check, Reject));
Scenarios.Run(() => JiggleLayerFixture.Run(Check, Reject));
Scenarios.Run(() => TailLayerFixture.Run(Check, Reject));
Scenarios.Run(() => RepeatLayerFixture.Run(Check, Reject));
Scenarios.Run(() => BalanceLayerFixture.Run(Check, Reject));
Scenarios.Run(() => SwingTailFixture.Run(Check, Reject));
Scenarios.Run(() => LookAtFixture.Run(Check, Reject));
Scenarios.Run(() => LinkLayerFixture.Run(Check, Reject));
Scenarios.Run(() => PenetrationLayerFixture.Run(Check, Reject));
Scenarios.Run(() => ImpactLayerFixture.Run(Check, Reject));
Scenarios.Run(() => StrokeSoundsFixture.Run(Check, Reject));
Scenarios.Run(() => LayerWeightFixture.Run(Check, Reject));
Scenarios.Run(() => FaceEditingFixture.Run(Check, Reject));
Scenarios.Run(() => ExpressionMixFixture.Run(Check, Reject));
Scenarios.Run(() => FaceTransferFixture.Run(Check));
Scenarios.Run(() => MouthShapesFixture.Run(Check, Reject));
Scenarios.Run(() => MouthShapesViewsFixture.Run(Check, Reject));
Scenarios.Run(() => CloseLoopFixture.Run(Check, Reject));
Scenarios.Run(() => MotionKeyMarkersFixture.Run(Check, Reject));
Scenarios.Run(() => EditableMotionKeysFixture.Run(Check, Reject));
Scenarios.Run(() => HandShapeFixture.Run(Check, Reject));
Scenarios.Run(() => LayerPresetFixture.Run(Check));
Scenarios.Run(() => CompanionClipFixture.Run(Check, Reject));
Scenarios.Run(() => OptionTargetFixture.Run(Check, Reject));
Scenarios.Run(() => AnimationOptionMetaFixture.Run(Check, Reject));
Scenarios.Run(() => ResolvedPathFixture.Run(Check));
Scenarios.Run(() => SilentTwinMetaFixture.Run(Check, Reject));
Scenarios.Run(() => ModFacePackMetaFixture.Run(Check, Reject));
Scenarios.Run(() => ModPackTargetFixture.Run(Check));
Scenarios.Run(() => OptionActivationFixture.Run(Check, Reject));
Scenarios.Run(() => SaveBatchFixture.Run(Check, Reject));
Scenarios.Run(() => SaveResourceRowsFixture.Run(Check, Reject));
Scenarios.Run(() => PoseFileFixture.Run(Check, Reject));
Scenarios.Run(() => EditAgainFixture.Run(Check));
Scenarios.Run(() => TimelineAutosaveFixture.Run(Check));
Scenarios.Run(() => MixedSetsFixture.Run(Check));
Scenarios.Run(() => JournalCleanupFixture.Run(Check));
Scenarios.Run(() => TimelineToolsFixture.Run(Check, Reject));
Scenarios.Run(() => MotionCutFixture.Run(Check, Reject));
Scenarios.Run(() => CutEditsFixture.Run(Check, Reject));
Scenarios.Run(() => PoseMatchFixture.Run(Check));
Scenarios.Run(() => SoundCutFixture.Run(Check, Reject));
Scenarios.Run(() => SoundCutEditsFixture.Run(Check, Reject));
Scenarios.Run(() => LipSyncAudioFixture.Run(Check));
Scenarios.Run(() => LipSyncClipFixture.Run(Check, Reject));
Scenarios.Run(() => LipSyncRacesFixture.Run(Check));
Scenarios.Run(() => SoundVolumeFixture.Run(Check, Reject));
Scenarios.Run(() => BlenderMotionFixture.Run(Check, Reject));
Scenarios.Run(() => MotionReplacementFixture.Run(Check, Reject));
Scenarios.Run(() => FromScratchFixture.Run(Check, Reject));
Scenarios.Run(() => CopyMotionFixture.Run(Check, Reject));
Scenarios.Run(() => InstantStartupFixture.Run(Check, Reject));
Scenarios.Run(() => RaceRebuildFixture.Run(Check, Reject));
Scenarios.Run(() => RaceConversionFixture.Run(Check));
Scenarios.Run(() => RaceFitFixture.Run(Check, Reject));
Scenarios.Run(() => AtchTableFixture.Run(Check, Reject));
Scenarios.Run(() => ModEffectiveFilesFixture.Run(Check));
Scenarios.Run(() => PropModelSourcesFixture.Run(Check));
Scenarios.Run(() => GearPropSlotsFixture.Run(Check));
Scenarios.Run(() => PropMotionFixture.Run(Check));
Scenarios.Run(() => GearPropMotionFixture.Run(Check));
Scenarios.Run(() => PropViewFixture.Run(Check));
Scenarios.Run(() => PropCopyCommitFixture.Run(Check, Reject));
Scenarios.Run(() => FaceLibraryCommitFixture.Run(Check, Reject));
Scenarios.Run(() => TimelineLibraryCommitFixture.Run(Check, Reject));
Scenarios.Run(() => TimelineChromeFixture.Run(Check, Reject));
Scenarios.Run(() => PartnerFixture.Run(Check, Reject));
Scenarios.Run(() => PartnerTimelineFixture.Run(Check, Reject));
Scenarios.Run(() => PlayGroupFixture.Run(Check, Reject));
Scenarios.Run(() => PlaybackTraceFixture.Run(Check, Reject));
Scenarios.Run(() => PlaybackRulesFixture.Run(Check, Reject));
Scenarios.Run(() => PlaybackDoorFixture.Run(Check));
Scenarios.Run(() => PreviewContentFixture.Run(Check));
Scenarios.Run(() => PlaybackHoldFixture.Run(Check));
Scenarios.Run(() => LiveDisplayFixture.Run(Check));
Scenarios.Run(() => DockJobsFixture.Run(Check));
// Writes the fixture take as the plugin sends it, for reading back in Blender.
if (args is ["--write-sample-take", var takePath])
    File.WriteAllBytes(takePath, AnimationTakeFormat.Write(AnimationExportFixture.SampleTake(), "Skeleton", false, "1.2.4"));
// Writes the fixture skeleton as an import request carries it, for building an armature in Blender.
if (args is ["--write-sample-skeleton", var skeletonPath])
    File.WriteAllText(skeletonPath, ModelSkeletonFixture.SamplePayload());
Scenarios.Run(CheckPapsPosesAndCommits);
Scenarios.Run(() => NativeValidationFixture.Run(Check, Reject));
Scenarios.Run(() => ObservationPerformanceFixture.Run(Check));
Scenarios.Run(() => AnimationMatchingFixture.Run(Check));
Scenarios.Run(() => FacePapPathFixture.Run(Check));
Scenarios.Run(() => FacePapFixture.Run(Check, Reject));
Scenarios.Run(() => FaceLibraryModFixture.Run(Check));
await Scenarios.RunAsync(() => ModLipRecordsFixture.Run(Check));
Scenarios.Run(() => FaceLibraryCopyFixture.Run(Check, Reject));
Scenarios.Run(() => PapLoadTableFixture.Run(Check, Reject));
Scenarios.Run(() => RaceCopiesFixture.Run(Check, Reject));
Scenarios.Run(() => RaceLoadFixture.Run(Check));
Scenarios.Run(() => RaceCopyCommitFixture.Run(Check, Reject));
Scenarios.Run(() => NoTargetPairFixture.Run(Check, Reject));
Scenarios.Run(() => OptionCommitFixture.Run(Check, Reject));
Scenarios.Run(() => HistoryJournalFixture.Run(Check));
Scenarios.Run(() => SilentTwinCommitFixture.Run(Check, Reject));
Scenarios.Run(() => FacePackCommitFixture.Run(Check, Reject));
await Scenarios.RunAsync(() => AnimationActivationFixture.Run(Check, Reject));
Console.WriteLine("Native/game acceptance must be run inside FFXIV.");
return Scenarios.Finish("Animation regressions");

static void CheckPapsPosesAndCommits()
{
    static byte[] Timeline(string code, string? path = null, int field = 20, int size = 24)
    {
        var text = Encoding.UTF8.GetBytes((path ?? "") + "\0");
        var bytes = new byte[12 + size + text.Length];
        "TMLB"u8.CopyTo(bytes); Int(bytes, 4, bytes.Length); Int(bytes, 8, 1);
        Encoding.ASCII.GetBytes(code).CopyTo(bytes, 12); Int(bytes, 16, size);
        if (path != null) Int(bytes, 12 + field, size - 8);
        text.CopyTo(bytes, 12 + size); return bytes;
    }
    static byte[] Pap(int infoPadding = 0)
    {
        var a = Timeline("C009", "loop"); var b = Timeline("C009", "start");
        var padding = (-a.Length) & 3;
        // Write the packed fields sequentially, as VFXEditor does. Do not share
        // header constants with the parser: the previous fixture hid its alignment bug.
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("pap "u8); writer.Write(0x20001); writer.Write((short)2);
        writer.Write((short)0x1234); writer.Write((byte)1); writer.Write((byte)2); // model ID, type, variant
        var offsets = stream.Position;
        writer.Write(0); writer.Write(0); writer.Write(0);
        writer.Write(new byte[infoPadding]);
        var info = (int)stream.Position;
        foreach (var (name, type, binding, face) in new[] { ("loop", (short)7, (short)0, 0), ("start", (short)3, (short)1, 1) })
        {
            var text = Encoding.UTF8.GetBytes(name);
            writer.Write(text); writer.Write(new byte[32 - text.Length]);
            writer.Write(type); writer.Write(binding); writer.Write(face);
        }
        var havok = (int)stream.Position;
        writer.Write(new byte[] { 0x57, 0xE0, 0xE0, 0x57, 0x10, 0xC0, 0xC0, 0x10 });
        var timeline = (int)stream.Position;
        writer.Write(a); writer.Write(new byte[padding]); writer.Write(b);
        stream.Position = offsets;
        writer.Write(info); writer.Write(havok); writer.Write(timeline);
        return stream.ToArray();
    }
    var papBytes = Pap(); var pap = new AnimationPap(papBytes);
    Check(pap.Entries.Length == 2 && pap.Entries[1].Binding == 1, "PAP keeps multiple named bindings");
    Check(pap.HavokOffset == 106 && pap.TimelineOffset == 114 &&
          pap.Entries[0] == new AnimationPap.Entry("loop", 7, 0, 0) &&
          pap.Entries[1] == new AnimationPap.Entry("start", 3, 1, 1),
        "packed 26-byte PAP headers decode offsets, names, types, bindings, and face flags");
    var rebuilt = new AnimationPap(pap.ReplaceHavok(new byte[21]));
    Check(rebuilt.Entries.SequenceEqual(pap.Entries) && rebuilt.Timelines.SequenceEqual(pap.Timelines), "replacing Havok preserves every clip entry and embedded timeline byte");
    // A retargeted PAP must stop advertising the race it was authored for, without
    // disturbing any offset, entry, Havok byte or timeline byte.
    var remodelled = pap.WithModel(0x1101, 0);
    var remodelledPap = new AnimationPap(remodelled);
    Check(remodelledPap.ModelId == 0x1101 && remodelledPap.ModelType == 0 &&
          remodelledPap.Entries.SequenceEqual(pap.Entries) && remodelledPap.Havok.SequenceEqual(pap.Havok) &&
          remodelledPap.Timelines.SequenceEqual(pap.Timelines) &&
          remodelled.AsSpan(13).SequenceEqual(papBytes.AsSpan(13)),
        "rewriting the PAP source model leaves every offset, entry, Havok byte and timeline byte untouched");
    Check(new AnimationPap(pap.WithModel(pap.ModelId, pap.ModelType)).Havok.SequenceEqual(pap.Havok) &&
          pap.WithModel(pap.ModelId, pap.ModelType).SequenceEqual(papBytes),
        "an unchanged PAP model rewrite is byte-identical");
    Reject(() => pap.WithModel(0x0101, 9), "unsupported PAP skeleton types cannot be written");
    foreach (var infoPadding in new[] { 0, 2, 5 })
    {
        var originalPap = Pap(infoPadding);
        var original = new AnimationPap(originalPap);
        var motion = Enumerable.Range(0, 21).Select(i => (byte)(i + 1)).ToArray();
        var replaced = original.ReplaceHavok(motion);
        // Decode the saved header independently of AnimationPap.
        using var reader = new BinaryReader(new MemoryStream(replaced));
        reader.BaseStream.Position = 14;
        var infoOffset = reader.ReadInt32(); var havokOffset = reader.ReadInt32(); var timelineOffset = reader.ReadInt32();
        Check(infoOffset == 26 + infoPadding && havokOffset == original.HavokOffset &&
              replaced.AsSpan(0, 22).SequenceEqual(originalPap.AsSpan(0, 22)) &&
              replaced.AsSpan(26, havokOffset - 26).SequenceEqual(originalPap.AsSpan(26, havokOffset - 26)) &&
              replaced.AsSpan(havokOffset, motion.Length).SequenceEqual(motion) &&
              replaced.AsSpan(timelineOffset).SequenceEqual(original.Timelines) &&
              timelineOffset % 4 == original.TimelineOffset % 4,
            $"PAP replacement updates only the packed footer offset and motion, preserving metadata and alignment (info padding {infoPadding})");
    }
    var bad = papBytes.ToArray(); Int(bad, 18, int.MaxValue);
    Reject(() => new AnimationPap(bad), "invalid PAP offsets fail before native loading");
    bad = papBytes.ToArray(); Int(bad, 14, 25);
    Reject(() => new AnimationPap(bad), "PAP entry tables cannot overlap the packed header");
    bad = papBytes.ToArray(); Int(bad, 18, 105);
    Reject(() => new AnimationPap(bad), "PAP entry tables cannot overlap Havok data");
    bad = papBytes.ToArray(); Int(bad, 22, 105);
    Reject(() => new AnimationPap(bad), "PAP timelines cannot precede Havok data");
    bad = papBytes.ToArray(); Int(bad, 22, bad.Length + 1);
    Reject(() => new AnimationPap(bad), "PAP timelines cannot point beyond the file");
    bad = papBytes.ToArray(); BinaryPrimitives.WriteInt16LittleEndian(bad.AsSpan(8), -1);
    Reject(() => new AnimationPap(bad), "negative PAP animation counts remain invalid");
    Reject(() => new AnimationPap(papBytes[..25]), "truncated packed PAP headers are rejected");
    bad = papBytes.ToArray(); Int(bad, 4, 123);
    Reject(() => new AnimationPap(bad), "unknown PAP versions fail closed");
    var sklb = new byte[32]; Int(sklb, 0, 0x736b6c62); sklb[6] = 0x33; sklb[7] = 0x31; Int(sklb, 12, 16);
    Check(AnimationPap.SkeletonHavok(sklb).Length == 16, "new-format SKLB locates its Havok payload");
    sklb[6] = 0x32; sklb[10] = 16;
    Check(AnimationPap.SkeletonHavok(sklb).Length == 16, "legacy SKLB locates its Havok payload");
    Check(AnimationPoseRules.SampleCount(1.25f, 12) == 45 && AnimationPoseRules.SampleCount(1, 121) == 121 &&
          AnimationPoseRules.SampleCount(0, 0) == 2, "sampling includes endpoints and retains higher source density");
    Reject(() => AnimationPoseRules.SampleCount(float.NaN, 0), "non-finite duration cannot reach native sampling");
    var blendFrom = new BoneTransform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 170 / 180), Vector3.One);
    var blendTo = new BoneTransform(new(10, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI * 170 / 180), new(3));
    var blendMid = AnimationPoseRules.Blend(blendFrom, blendTo, 0.5f);
    Check(blendMid.Position == new Vector3(5, 0, 0) && blendMid.Scale == new Vector3(2) &&
          Math.Abs(1 - Math.Abs(Quaternion.Dot(blendMid.Rotation, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI)))) < 0.001f &&
          AnimationPoseRules.BlendFloat(1, 5, 0.5f) == 3 &&
          AnimationPoseRules.SmoothStep(0) == 0 && AnimationPoseRules.SmoothStep(1) == 1,
        "blending uses smoothstep translation, scale, float, and shortest-path quaternion interpolation");

    var resource = new AnimationResource("chara/test.pap", "chara/test.pap", AnimationPap.Hash(papBytes));
    var capture = new AnimationCapture("clip", 42, 123, Guid.NewGuid(), "Test", "Emote", new(resource.GamePath, "loop", 0, 0, 42, "chara/test.sklb"), null,
        [resource.GamePath], [resource], DateTime.UtcNow, true);
    var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Animation regression", false, AnimationOperation.RepairSkeleton);
    var presentationSkeleton = new SkeletonDescription("test", "presentation", [], [], [], []);
    var presentationCandidate = new SkeletonCandidate(new(SkeletonSourceKind.Game, resource), presentationSkeleton, 0, "fixture");
    var matched = new SkeletonResolution(SkeletonResolutionState.Matched, [presentationCandidate], presentationCandidate);
    var standing = capture with
    {
        DisplayName = "Idle", Playing = true,
        Clip = capture.Clip with { GamePath = "chara/human/c0801/animation/a0001/bt_common/resident/idle.pap", Timeline = 3,
            SkeletonPath = "chara/human/c0801/skeleton/base/b0001/skl_c0801b0001.sklb", Resolution = matched },
        // Timeline 642 is chair sitting, so the path has to be the chair family's s_pose
        // prefix. j_pose is ground sitting and would contradict the timeline.
        Startup = capture.Clip with { GamePath = "chara/human/c0801/animation/a0001/bt_common/emote/s_pose01_start.pap", Timeline = 642, Resolution = matched },
    };
    var recentReady = standing with { Id = "recent", Playing = false, Startup = null, Clip = standing.Clip with
    { GamePath = "chara/human/c0801/animation/a0001/bt_common/resident/move_a.pap", Timeline = 13 } };
    var unavailable = standing with { Id = "unavailable", Playing = false, Clip = standing.Clip with { Resolution = new(SkeletonResolutionState.Searching, []) } };
    var resolvingCurrent = unavailable with { Id = "resolving", Playing = true, Startup = null };
    var listItems = AnimationPresentation.ListItems([standing, resolvingCurrent, recentReady, unavailable]);
    Check(listItems.Length == 4 && !listItems[0].Startup && listItems[1].Startup && listItems[2].Capture.Id == "resolving" && listItems[3].SeparatorBefore,
        "animation list shows active rows immediately while keeping unresolved recent clips hidden");
    // A clip several skeletons fit equally well waits for a choice, which must outlast its playback.
    var recentAmbiguous = recentReady with { Id = "ambiguous", Clip = recentReady.Clip with
    { Resolution = new(SkeletonResolutionState.Ambiguous, [presentationCandidate, presentationCandidate]) } };
    var recentIncompatible = recentReady with { Id = "incompatible", Clip = recentReady.Clip with
    { Resolution = new(SkeletonResolutionState.Incompatible, []) } };
    Check(AnimationPresentation.ListItems([recentAmbiguous, recentIncompatible]) is [{ Capture.Id: "ambiguous", Startup: false }] &&
          AnimationPresentation.Listed(recentAmbiguous) && !AnimationPresentation.Listed(recentIncompatible) && !AnimationPresentation.Ready(recentAmbiguous),
        "a recent clip awaiting a skeleton choice stays listed and selectable, an incompatible one does not");
    var waitingStartup = standing with { Startup = standing.Startup! with { Resolution = new(SkeletonResolutionState.Searching, []) } };
    Check(AnimationPresentation.ListItems([waitingStartup]) is [{ Startup: false }, { Startup: true }],
        "a detected startup remains visible with its active loop while its skeleton is prepared");
    Check(AnimationPresentation.AnimationName(standing) == "Standing Idle - Loop 0" &&
          AnimationPresentation.AnimationName(standing, true) == "Chair Sitting Idle 1 - Startup" &&
          AnimationPresentation.AnimationName(recentReady) == "Movement - Walk" &&
          AnimationPresentation.AnimationName(recentReady with { DisplayName = "Run", Clip = recentReady.Clip with { Timeline = 22 } }) == "Movement - Run" &&
          AnimationPresentation.AnimationState(recentReady, false) == "Movement" &&
          AnimationPresentation.AnimationName(capture with { DisplayName = "Joy" }) == "Joy" &&
          AnimationPresentation.AnimationName(standing with { DisplayName = "Change Pose", Clip = standing.Clip with
          { GamePath = "chara/human/c0801/animation/a0001/bt_common/emote/pose05_loop.pap" } }) == "Standing Idle - Loop 5",
        "animation presentation uses readable idle, movement, startup, and emote names");
    Check(AnimationPresentation.ModelName(standing.Clip) == "Female Miqo'te (c0801)" &&
          AnimationPresentation.BoneName("j_te_l") == "Left Hand (j_te_l)" &&
          AnimationPresentation.BoneName("custom_bone_l") == "Custom Bone Left (custom_bone_l)",
        "animation presentation translates model and known or fallback bone identifiers");
    var sourcePresentation = presentationCandidate with
    {
        Source = presentationCandidate.Source with
        {
            CanonicalModel = "c0101",
            MappedGamePaths = ["chara/human/c0101/skeleton/base/b0001/skl_c0101b0001.sklb", standing.Clip.SkeletonPath],
        },
    };
    Check(AnimationPresentation.ModelName(standing.Clip) == "Female Miqo'te (c0801)" &&
          AnimationPresentation.SourceModelName(sourcePresentation) == "Male Midlander (c0101)",
        "animation presentation distinguishes the live target model from the mapped source model");
    Check(AnimationPresentation.DefaultModName(standing with { Sources = [resource with { GamePath = standing.Clip.GamePath, ModName = "Paragon" }] }) == "Paragon - Instant Edit" &&
          AnimationPresentation.DefaultModName(capture with { DisplayName = "Joy" }) == "Joy - Instant Edit",
        "animation mod defaults use the source mod or readable game animation name");

    Check(AnimationCatalog.IsExplicitIdle(642) && AnimationCatalog.IsExplicitIdle(643) &&
          AnimationCatalog.IsExplicitIdle(653) && AnimationCatalog.IsExplicitIdle(654) &&
        new ushort[] { 7, 8, 13, 14, 15, 16, 22, 23, 24, 25, 26, 27, 30, 31, 32, 33 }.All(AnimationCatalog.IsMovement) &&
          !AnimationCatalog.IsMovement(17) && !AnimationCatalog.IsMovement(41) && !AnimationCatalog.IsMovement(50) &&
          AnimationCatalog.MovementName(30) == "Sprint" && AnimationCatalog.MovementName(3) == null,
        "chair/ground sit timelines and normal walk, run, sprint, jump and turn rows remain eligible without enabling battle movement rows");

    var refs = AnimationDependencies.Read(resource.GamePath, papBytes);
    Check(refs.Problems.IsEmpty && refs.References.Select(r => r.Path).SequenceEqual(new[] { "loop", "start" }), "PAP dependency reader visits every embedded timeline");
    refs = AnimationDependencies.Read("chara/action/test.tmb", Timeline("C002", "emote/start", 24, 28));
    Check(refs.References.Single() == new AnimationReference("emote/start", "timeline"), "TMB string offsets use entry-relative addressing");
    Check(!AnimationDependencies.Read("chara/action/test.tmb", Timeline("C999")).Problems.IsEmpty, "unknown timeline records are reported");
    // Footsteps, voice lines, BGM and unnamed entries have the game pick a vanilla
    // resource by ID. They name no file, so they add no dependency and block nothing.
    foreach (var (code, size) in new[] { ("C042", 28), ("C053", 28), ("C230", 40), ("C031", 24), ("C021", 28) })
    {
        var runtimeSelected = AnimationDependencies.Read("chara/action/test.tmb", Timeline(code, size: size));
        Check(runtimeSelected.Problems.IsEmpty && runtimeSelected.References.IsEmpty,
            $"{code} picks its resource at runtime, so it adds no dependency");
    }
    var invalidTimeline = Timeline("C009", "bad"); Int(invalidTimeline, 32, int.MaxValue);
    Reject(() => AnimationDependencies.Read("chara/action/test.tmb", invalidTimeline), "invalid dependency string offsets are rejected");
    Check(!AnimationDependencies.SafeGamePath("../escape.pap") && !AnimationDependencies.SafeGamePath("C:/escape.pap") &&
        !AnimationDependencies.SafeGamePath("chara//x.pap") && AnimationDependencies.SafeGamePath("chara/human/c0101/test.pap"), "dependency paths stay inside the game namespace");
    // In-place edits write the mod's own file, whose name the mod author chose freely.
    var spacedRoot = Path.Combine(Path.GetTempPath(), "[Author] Spaced Mod");
    var spacedSource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/j_pose01_loop.pap",
        Path.Combine(spacedRoot, "Animations", "Sit Pose groundsit 1 V10.pap"), "hash", "[Author] Spaced Mod", spacedRoot,
        "Animations/Sit Pose groundsit 1 V10.pap");
    Check(AnimationResources.CanReplace(spacedSource) &&
          AnimationResources.CanReplace(spacedSource with { RelativePath = @"Animations\Sit Pose groundsit 1 V10.pap" }),
        "a mod PAP whose file name has spaces can be replaced in place");
    Check(!AnimationResources.CanReplace(spacedSource with { RelativePath = "../escape.pap" }) &&
          !AnimationResources.CanReplace(spacedSource with { RelativePath = "Animations/a:b.pap" }) &&
          !AnimationResources.CanReplace(spacedSource with { RelativePath = "Animations/clip.tmb" }) &&
          !AnimationResources.CanReplace(spacedSource with { ResolvedPath = Path.Combine(Path.GetTempPath(), "elsewhere.pap") }),
        "in-place targets still refuse escapes, stream names, other file types and files outside the mod");
    // An expression's timeline is a TMB of its own, replaced in place like a PAP.
    var expressionSource = new AnimationResource("chara/action/facial/pose/comeon.tmb",
        Path.Combine(spacedRoot, "held face", "chara", "action", "facial", "pose", "comeon.tmb"), "hash", "[Author] Spaced Mod", spacedRoot,
        @"held face\chara\action\facial\pose\comeon.tmb");
    Check(AnimationResources.CanReplace(expressionSource) &&
          !AnimationResources.CanReplace(expressionSource with { RelativePath = @"held face\comeon.pap" }) &&
          !AnimationResources.CanReplace(expressionSource with { GamePath = "chara/action/facial/pose/comeon.avfx", RelativePath = "comeon.avfx" }),
        "an expression's TMB can be replaced in place, but only by a file of its own type");
    // A sound the Timeline edits is the mod's own SCD, replaced in place like the animation.
    var scdSource = spacedSource with { GamePath = "sound/moan.scd", ResolvedPath = Path.Combine(spacedRoot, "sound", "moan.scd"), RelativePath = "sound/moan.scd" };
    Check(AnimationResources.CanReplace(scdSource) && !AnimationResources.CanReplace(scdSource with { RelativePath = "sound/moan.pap" }),
        "a mod's SCD can be replaced in place, but only by an SCD");

    static byte[] VfxChunk(string key, byte[] payload)
    {
        var result = new byte[8 + payload.Length + ((-payload.Length) & 3)];
        Encoding.ASCII.GetBytes(new string(key.PadRight(4, '\0').Reverse().ToArray())).CopyTo(result, 0);
        Int(result, 4, payload.Length); payload.CopyTo(result, 8); return result;
    }
    var vfx = VfxChunk("AVFX", VfxChunk("Tex", "vfx/texture/test.tex\0"u8.ToArray())
        .Concat(VfxChunk("Emit", VfxChunk("SdNm", "sound/test.scd\0"u8.ToArray()).Concat(VfxChunk("SdNo", new byte[4])).ToArray())).ToArray());
    var vfxReferences = AnimationDependencies.Read("vfx/test.avfx", vfx);
    Check(vfxReferences.Problems.IsEmpty && vfxReferences.References.Select(r => r.Path).SequenceEqual(new[] { "vfx/texture/test.tex", "sound/test.scd" }),
        "AVFX parses aligned texture strings and nested emitter sound references");
    Check(!AnimationDependencies.Read("vfx/test.avfx", VfxChunk("AVFX", VfxChunk("NEW!", new byte[4]))).Problems.IsEmpty,
        "unknown VFX root constructs are reported");

    var packagedRoot = "chara/human/c0801/animation/a0001/bt_common/emote/pose01_loop.pap";
    var packagedDependency = "chara/human/c0801/skeleton/face/f0002/skl_c0801f0002.sklb";
    var packagedManifest = new AnimationDependencyManifest(
        [new AnimationResource(packagedRoot, packagedRoot, "root-hash"),
         new AnimationResource(packagedDependency, packagedDependency, "dependency-hash")],
        ImmutableDictionary<string, byte[]>.Empty
            .Add(packagedRoot, [1])
            .Add(packagedDependency, [2]));
    var packagedOutputs = ImmutableDictionary<string, byte[]>.Empty.Add(packagedRoot, [3]);
    var selectedModFiles = AnimationCommitService.SelectNewModFiles(packagedManifest, packagedOutputs);
    Check(selectedModFiles.Count == 1 && selectedModFiles.ContainsKey(packagedRoot) &&
          !selectedModFiles.ContainsKey(packagedDependency),
        "new animation mods copy only baked clips, not transitively discovered dependencies");
    Reject(() => AnimationCommitService.SelectNewModFiles(packagedManifest, packagedOutputs.Add("chara/absent.pap", [4])),
        "an output outside the captured dependency manifest is rejected");

    static string Metadata(JsonArray array, byte version = 0)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionMode.Compress, true))
        { gzip.WriteByte(version); gzip.Write(Encoding.UTF8.GetBytes(array.ToJsonString())); }
        return Convert.ToBase64String(output.ToArray());
    }
    static string BinaryMetadataV1(byte estSlot = 75)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionMode.Compress, true))
        using (var writer = new BinaryWriter(gzip, Encoding.UTF8, true))
        {
            writer.Write((byte)1); writer.Write("META0001"u8.ToArray());
            writer.Write(1); // IMC count
            writer.Write((ushort)10); writer.Write((byte)2); writer.Write((byte)13); // primary, variant, weapon
            writer.Write((ushort)20); writer.Write((byte)0); writer.Write((byte)4); // secondary, equip slot, body slot
            writer.Write((byte)3); writer.Write((byte)4); writer.Write((ushort)((7 << 10) | 0x15)); writer.Write((byte)5); writer.Write((byte)6);
            writer.Write(1); // EQP count: 4-byte identifier, 8-byte entry
            writer.Write(Convert.FromHexString("341204008877665544332211"));
            writer.Write(1); // EQDP count: 6-byte identifier, 2-byte entry
            writer.Write(Convert.FromHexString("7856040065000300"));
            writer.Write(1); // EST count
            // Penumbra MetaIndex values, not zero-based ordinals (Est.cs / MetaIndex.cs).
            writer.Write((ushort)2); writer.Write(estSlot); writer.Write((byte)0); writer.Write((ushort)101); writer.Write((ushort)3);
            writer.Write(0); // RSP count
            writer.Write(0); // GMP count
            writer.Write(0); // global EQP count
        }
        return Convert.ToBase64String(output.ToArray());
    }
    var meta = JsonNode.Parse("""
    [{"Type":"Est","Manipulation":{"Race":"Midlander","Gender":"Male","SetId":1,"Slot":"Body","Entry":2}},
     {"Type":"Est","Manipulation":{"Race":"Midlander","Gender":"Female","SetId":1,"Slot":"Body","Entry":2}},
     {"Type":"Imc","Manipulation":{"ObjectType":"Weapon","PrimaryId":10,"Entry":{"MaterialId":2}}}]
    """)!.AsArray();
    Check(AnimationMetadata.Decode(Metadata(meta)).Count == 3, "effective metadata decoding preserves all fields");
    var binaryMeta = AnimationMetadata.Decode(BinaryMetadataV1());
    Check(binaryMeta.Count == 2 && binaryMeta[0]!["Manipulation"]!["ObjectType"]!.GetValue<string>() == "Weapon" &&
          binaryMeta[0]!["Manipulation"]!["Entry"]!["AttributeMask"]!.GetValue<int>() == 0x15 &&
          binaryMeta[0]!["Manipulation"]!["Entry"]!["SoundId"]!.GetValue<int>() == 7 &&
          binaryMeta[1]!["Manipulation"]!["Race"]!.GetValue<string>() == "Midlander" &&
          binaryMeta[1]!["Manipulation"]!["Gender"]!.GetValue<string>() == "Male" &&
          binaryMeta[1]!["Manipulation"]!["Slot"]!.GetValue<string>() == "Body",
        "Penumbra v1 binary metadata decodes IMC and EST records for animation packaging");
    Check(AnimationMetadata.DecodeEqdp(BinaryMetadataV1()).SequenceEqual([new AnimationMetadata.EqdpManipulation(0x5678, 4, 101, 3)]) &&
          AnimationMetadata.DecodeEqdp(Metadata(JsonNode.Parse("""
              [{"Type":"Eqdp","Manipulation":{"Entry":48,"Gender":"Female","Race":"Miqote","SetId":0,"Slot":"Hands"}},
               {"Type":"Est","Manipulation":{"Race":"Midlander","Gender":"Male","SetId":1,"Slot":"Body","Entry":2}}]
              """)!.AsArray())).SequenceEqual([new AnimationMetadata.EqdpManipulation(0, 5, 801, 48)]),
        "EQDP manipulations decode from binary and JSON metadata, with Penumbra's slot values and gender-race codes");
    Check(AnimationMetadata.Applicable(binaryMeta, ["chara/weapon/w0010/obj/body/b0020/model/test.mdl"]).Count == 1 &&
          AnimationMetadata.Applicable(binaryMeta, ["chara/weapon/w0011/obj/body/b0020/model/test.mdl"]).Count == 0 &&
          JsonNode.DeepEquals(AnimationMetadata.Applicable(binaryMeta,
                  ["chara/human/c0101/skeleton/base/b0003/skl_c0101b0003.sklb"]),
              AnimationMetadata.Applicable(AnimationMetadata.Decode(Metadata(binaryMeta)),
                  ["chara/human/c0101/skeleton/base/b0003/skl_c0101b0003.sklb"])),
        "binary IMC and EST numeric fields support filtering with the same results as v0 JSON");
    foreach (var (slot, name, part, prefix) in new[]
             { (72, "Face", "face", "f"), (73, "Hair", "hair", "h"), (74, "Head", "met", "m"), (75, "Body", "base", "b") })
    {
        var decoded = AnimationMetadata.Decode(BinaryMetadataV1((byte)slot));
        var est = decoded[1]!["Manipulation"]!;
        Check(est["Slot"]!.GetValue<string>() == name && est["SetId"]!.GetValue<int>() == 2 &&
              est["Entry"]!.GetValue<int>() == 3 && est["Gender"]!.GetValue<string>() == "Male" &&
              est["Race"]!.GetValue<string>() == "Midlander",
            $"Penumbra EST slot {slot} decodes as {name} after nonempty EQP and EQDP sections");
        Check(AnimationMetadata.Applicable(decoded,
                  [$"chara/human/c0101/skeleton/{part}/{prefix}0003/skl_c0101{prefix}0003.sklb"]).Count == 1 &&
              AnimationMetadata.Applicable(decoded,
                  [$"chara/human/c0201/skeleton/{part}/{prefix}0003/skl_c0201{prefix}0003.sklb"]).Count == 0,
            $"decoded {name} EST metadata selects only the matching player skeleton");
    }
    foreach (var slot in new byte[] { 0, 1, 2, 3, 71, 76, 255 })
        Reject(() => AnimationMetadata.Decode(BinaryMetadataV1(slot)), $"invalid EST wire slot {slot} is rejected");
    Check(AnimationMetadata.Applicable(meta, ["chara/human/c0101/skeleton/base/b0002/skl_c0101b0002.sklb"]).Count == 1,
        "EST packaging is scoped to the player's skeleton, race, and gender");
    Reject(() => AnimationMetadata.Decode(Metadata(meta, 99)), "unknown metadata protocol versions cannot silently lose dependencies");
    var animationRelative = "files/" + resource.GamePath;
    var animationMetadata = AnimationCommitService.CreateNewModMetadata(
        "Animation regression",
        [new AnimationFileChange(resource.GamePath, "target", "Animation regression", "root",
            animationRelative, "", resource.Hash, "", "staged")],
        meta.ToJsonString());
    Check(animationMetadata["FileVersion"]!.GetValue<int>() == 4 &&
          Guid.TryParse(animationMetadata["Identifier"]!.GetValue<string>(), out _) &&
          animationMetadata["LastWrite"] is not null &&
          animationMetadata["Groups"]!.AsArray().Count == 0 &&
          animationMetadata["DefaultData"]!["Files"]![resource.GamePath]!.GetValue<string>() == animationRelative &&
          JsonNode.DeepEquals(animationMetadata["DefaultData"]!["Manipulations"], meta),
        "new animation mods embed mappings and manipulations in v4 meta.json data");
    Reject(() => AnimationCommitService.CreateNewModMetadata("Invalid", [], "{}"),
        "animation metadata rejects non-array manipulations");

    var temp = Path.Combine(Path.GetTempPath(), "ie-animation-regression-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(temp);
    try
    {
        var store = new AnimationJournalStore(temp);
        var journal = new AnimationEditJournal { Id = request.Id, Request = request, State = "Prepared" };
        store.Save(journal); var loaded = new AnimationJournalStore(temp).Load().Single();
        Check(loaded.State == "Prepared" && loaded.Request.Operation == AnimationOperation.RepairSkeleton && loaded.Request.Capture.Id == capture.Id,
            "restart recovery keeps the edit's state, operation and capture");
        journal.State = "Completed"; store.Save(journal);
        Check(store.Load().Single().State == "Completed", "journal transitions replace the previous durable state atomically");
        // LivePose bakes were removed. Their journals, with the offsets they baked and cleared, must still load for undo.
        var journalPath = Path.Combine(temp, "AnimationEdits", request.Id.ToString("N"), "journal.json");
        var bakeJournal = JsonNode.Parse(File.ReadAllText(journalPath))!;
        var bakePose = new JsonObject
        {
            ["MainTimeline"] = 42, ["UpperTimeline"] = 0, ["FaceTimeline"] = 5, ["Global"] = false, ["CapturedUtc"] = "2026-10-01T00:00:00Z",
            ["AdapterIdentity"] = "livepose-v1:fixture",
            ["Bones"] = new JsonArray(new JsonObject
            {
                ["Id"] = new JsonObject { ["Name"] = "hand", ["Partial"] = 0, ["Slot"] = 0 }, ["Face"] = false, ["IkChain"] = new JsonArray("hand", "forearm"),
                ["Stacks"] = new JsonArray(new JsonObject
                {
                    ["Position"] = new JsonObject { ["X"] = 1, ["Y"] = 2, ["Z"] = 3 }, ["Propagate"] = 1,
                    ["Ik"] = new JsonObject { ["Enabled"] = true, ["Type"] = 1, ["EnforceConstraints"] = true },
                }),
            }),
        };
        bakeJournal["Version"] = 1;
        bakeJournal["State"] = "ClearingOffsets";
        bakeJournal["Request"]!["Operation"] = 0;
        bakeJournal["Request"]!["SelectedBones"] = new JsonArray(new JsonObject { ["Name"] = "hand", ["Partial"] = 0, ["Slot"] = 0 });
        bakeJournal["Request"]!["Components"] = 1;
        bakeJournal["Request"]!["Capture"]!["Pose"] = bakePose.DeepClone();
        bakeJournal["Request"]!["Capture"]!["PoseUnavailableReason"] = null;
        bakeJournal["PoseBefore"] = bakePose.DeepClone();
        bakeJournal["PoseAfter"] = bakePose.DeepClone();
        bakeJournal["OffsetsCleared"] = true;
        bakeJournal["PoseClearOutcome"] = "Cleared";
        bakeJournal["Files"] = new JsonArray(new JsonObject
        {
            ["GamePath"] = "chara/x.pap", ["Target"] = "target", ["ModDirectory"] = "mod", ["ModRoot"] = "root",
            ["RelativePath"] = "files/chara/x.pap", ["BeforeHash"] = "", ["AfterHash"] = "after", ["Backup"] = "", ["Staged"] = "staged",
        });
        File.WriteAllText(journalPath, bakeJournal.ToJsonString());
        Check(store.Load().Single() is { Version: 1, State: "ClearingOffsets", Request.Operation: AnimationOperation.BakeOffsets } bakeLoaded &&
              bakeLoaded.Files.Single() is { RelativePath: "files/chara/x.pap", AfterHash: "after" } &&
              bakeLoaded.Request.Capture.Id == capture.Id && AnimationEditService.EditAgainProblem(bakeLoaded) != null,
            "a LivePose bake's journal still loads with its files for undo, and can't be edited again");
        // Startup transitions, slot swaps, expressions and length changes were removed.
        // Journals they wrote must still load, or those edits could never be undone.
        var legacyJournal = JsonNode.Parse(File.ReadAllText(journalPath))!;
        legacyJournal["Version"] = 3;
        legacyJournal["Request"]!["Operation"] = 3;
        legacyJournal["Request"]!["StartupOptions"] = new JsonObject { ["Pose"] = 1, ["DurationSeconds"] = 0.5 };
        legacyJournal["Request"]!["SlotSwaps"] = new JsonArray(new JsonObject { ["Option"] = "Pose 1" });
        legacyJournal["Request"]!["FaceOptions"] = new JsonObject { ["ToMotion"] = "cfxf_smile" };
        legacyJournal["Request"]!["RetimeOptions"] = new JsonObject { ["DurationSeconds"] = 2 };
        legacyJournal["Files"] = new JsonArray(new JsonObject
        {
            ["GamePath"] = "chara/x.pap", ["Target"] = "target", ["ModDirectory"] = "mod", ["ModRoot"] = "root",
            ["RelativePath"] = "files/pose-1/chara/x.pap", ["BeforeHash"] = "", ["AfterHash"] = "after", ["Backup"] = "",
            ["Staged"] = "staged", ["Option"] = "Pose 1",
        });
        File.WriteAllText(journalPath, legacyJournal.ToJsonString());
        var legacyLoaded = store.Load().Single();
        Check(!Enum.IsDefined(legacyLoaded.Request.Operation) &&
              legacyLoaded.Files.Single() is { RelativePath: "files/pose-1/chara/x.pap", AfterHash: "after", RenamedFromRelativePath: null },
            "journals written by removed animation operations still load for undo");
        Check(legacyLoaded.Files.Single().AddedFor == null && legacyLoaded.Request.Timeline == null,
            "older journals load with no added files and no timeline edit");
        // A timeline edit journals its clip and new length, and the files it adds.
        var timelineId = Guid.NewGuid();
        store.Save(new AnimationEditJournal
        {
            Id = timelineId, State = "Completed",
            Request = request with
            {
                Id = timelineId, Operation = AnimationOperation.EditTimeline, Timeline = new AnimationTimelineEdit(true, 1, 2.5f),
            },
            Files = [new AnimationFileChange("sound/instant_edit/a_00000000.scd", "target", "mod", "root",
                "instant_edit/sound/instant_edit/a_00000000.scd", "", "after", "", "staged", AddedFor: "chara/x.pap")],
        });
        var timelineLoaded = new AnimationJournalStore(temp).Load().Single(j => j.Id == timelineId);
        Check(timelineLoaded.Request is { Operation: AnimationOperation.EditTimeline, Timeline: { Startup: true, EntryIndex: 1, DurationSeconds: 2.5f } } &&
              timelineLoaded.Files.Single().AddedFor == "chara/x.pap",
            "timeline edit journals keep the edited clip, its new length and the added files across a restart");
        // Records moved out of an older version's cache (issue #8) must still pass the undo's
        // staging check, which wants their staged outputs in the record's new folder.
        var legacyRoot = Path.Combine(temp, "legacy-cache");
        var legacyFolder = Path.Combine(legacyRoot, "AnimationEdits", request.Id.ToString("N"));
        Directory.CreateDirectory(legacyFolder);
        legacyJournal["Files"]![0]!["Staged"] = Path.Combine(legacyFolder, "0.staged");
        File.WriteAllText(Path.Combine(legacyFolder, "journal.json"), legacyJournal.ToJsonString());
        File.WriteAllBytes(Path.Combine(legacyFolder, "0.staged"), papBytes);
        var migratedRoot = Path.Combine(temp, "migrated-config");
        AnimationJournalStore.ImportLegacy(legacyRoot, migratedRoot);
        var migratedStore = new AnimationJournalStore(migratedRoot);
        var migratedStaged = migratedStore.Load().Single().Files.Single().Staged;
        Check(!Directory.Exists(legacyFolder) && File.Exists(migratedStaged) &&
              migratedStaged == Path.Combine(migratedStore.DirectoryFor(request.Id), "0.staged"),
            "journals moved out of the cache point at their staged outputs in the config folder");
        var file = Path.Combine(temp, "test.pap"); File.WriteAllBytes(file, papBytes);
        var backups = new ModelBackupStore(temp); var backup = backups.Create(file, "test", "files/test.pap");
        var target = backups.Describe("test", "files/test.pap");
        Check(backups.Resolve(target.Id, Path.GetFileName(backup)) == backup, "managed PAP backups can be resolved after restart");
        // A timeline save in place writes over the mod's own sound too; commit backs it up first.
        var scdFile = Path.Combine(temp, "moan.scd"); File.WriteAllBytes(scdFile, ScdModelFixture.RandomSet(2));
        var scdBackup = backups.Create(scdFile, "test", "sound/moan.scd");
        Check(backups.Resolve(backups.Describe("test", "sound/moan.scd").Id, Path.GetFileName(scdBackup)) == scdBackup &&
              backups.Describe("test", "sound/moan.ie0123abcd.scd").Id.Length > 0,
            "a mod's sound saved in place is backed up, under its own and its renamed path");
        File.WriteAllText(file, "newer user work");
        Reject(() => AnimationCommitService.RequireHash(file, resource.Hash), "conflict protection refuses to overwrite newer PAP work");
        Check(File.ReadAllText(file) == "newer user work", "failed conflict checks leave later work intact");
    }
    finally { Directory.Delete(temp, true); }
}
