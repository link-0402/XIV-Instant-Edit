using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using InstantEdit.Models;
using InstantEdit.Services.Animations;

internal static class SkeletonRepairFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        BoneTransform T(float x = 0, float y = 0) => new(new(x, y, 0), Quaternion.Identity, Vector3.One);
        SkeletonBone B(string name, short parent, float x = 0, float y = 0) => new(name, parent, 0, T(x, y));
        SkeletonDescription S(string fingerprint, params SkeletonBone[] bones) => new("rig", fingerprint, bones.ToImmutableArray(), [], [], []);
        var source = S("source", B("root", -1), B("hand", 0, 1), B("extra", 0));
        var target = S("target", B("root", -1), B("hand", 0, 2));
        var channels = new AnimationChannels("rig", [0, 1, 2], [], [], 3, 0);
        check(AnimationSkeleton.Fits(channels, source) && !AnimationSkeleton.Fits(channels, target), "predictive reference channels reject the short live skeleton without sampling");
        check(!AnimationSkeleton.Fits(channels with { ReferenceFloats = 1 }, source), "predictive reference float mismatch is rejected");
        check(!AnimationSkeleton.Fits(channels with { Bones = [0, 0] }, source), "duplicate source bindings cannot be used for matching");
        // Cute Groove's Side Step on a vanilla c0801 actor (2026-10-24): 153 tracks on bones 1-153 against 106 bones crashed the game.
        var dance = Enumerable.Range(1, 153).Select(i => (short)i).ToArray();
        check(!AnimationSkeleton.TracksFit(dance, 153, 106) && AnimationSkeleton.TracksFit(dance, 153, 154) &&
              !AnimationSkeleton.TracksFit([2], 1, 2) && AnimationSkeleton.TracksFit([1], 1, 2),
            "a clip plays on an actor only when every track's bone and float slot is inside the actor's skeleton");
        check(!AnimationSkeleton.TracksFit([], 153, 106) && AnimationSkeleton.TracksFit([], 153, 153) && AnimationSkeleton.TracksFit([], 0, 0),
            "an empty track map binds track i to bone i, so it fits only a skeleton with as many bones as tracks");
        check(!AnimationSkeleton.TracksFit([0, -1], 2, 3) && !AnimationSkeleton.TracksFit([0, 1], 3, 3),
            "a track before the first bone, or past the end of the track map, doesn't fit");
        reject(() => AnimationSkeleton.Validate(S("bad", B("root", -1), B("root", 0))), "duplicate skeleton names are rejected");
        reject(() => AnimationSkeleton.Validate(S("bad", B("root", 0))), "cyclic skeleton ancestry is rejected");
        var retarget = new AnimationRetarget(source, target, channels);
        var pose = new[] { T(), T(1), T() };
        check(retarget.Map(pose)[1] == T(2), "reference-only extra tracks can be omitted while retaining target proportions");
        pose[1] = T(1.5f);
        check(Vector3.Distance(retarget.Map(pose)[1].Position, new(2.5f, 0, 0)) < 1e-6, "rest-relative translation retains target bone length");
        pose[0] = T(4);
        check(retarget.Map(pose)[0].Position.X == 4, "root-motion translation distance is retained");
        pose[2] = T(.1f);
        reject(() => retarget.Map(pose), "a constant non-reference transform on a missing bone blocks retargeting");
        pose[2] = T();
        var reordered = S("reordered", B("root", -1), B("extra", 0), B("hand", 0, 2));
        var reorderMap = new AnimationRetarget(source, reordered, channels);
        check(reorderMap.BoneMap.SequenceEqual(new[] { 0, 2, 1 }) && reorderMap.Map(pose)[2].Position.X == 2.5f, "bone names map reordered indices to the correct destination");
        var helpers = S("helpers", B("root", -1), B("helper", 0, 1), B("hand", 1, 1));
        var helperMap = new AnimationRetarget(helpers, target, channels);
        var helperPose = new[] { T(), T(1), T(1.5f) };
        check(Math.Abs(helperMap.Map(helperPose)[1].Position.X - 2.5f) < 1e-6, "reference-only intermediate helpers collapse through the shared ancestor");
        helperPose[1] = T(2);
        reject(() => helperMap.Map(helperPose), "a moving missing helper cannot be silently dropped");
        var inserted = new AnimationRetarget(target, helpers, channels with { Bones = [0, 1], ReferenceBones = 2 });
        check(inserted.MapTracks([0, 1]).SequenceEqual(new short[] { 0, 2 }),
            "repair rewrites numeric animation tracks around inserted destination helper bones");
        check(Math.Abs(inserted.Map(new[] { T(), T(2.5f) })[2].Position.X - 1.5f) < 1e-6, "target reference helpers are removed from collapsed output to recover local transforms");
        var wrongParent = S("parent", B("root", -1), B("extra", 0), B("hand", 1, 2));
        check(Math.Abs(new AnimationRetarget(source, wrongParent, channels).Map(pose)[2].Position.X - 2.5f) < 1e-6,
            "meaningful reparented bones preserve global rest-relative motion in destination-local space");
        var sourcePhysics = S("source-physics", B("root", -1), B("j_sebo_b", 0), B("j_sebo_c", 1), B("iv_kyokin_phys_l", 1));
        var targetPhysics = S("target-physics", B("root", -1), B("j_sebo_b", 0), B("j_sebo_c", 1), B("iv_kyokin_phys_l", 2));
        var physicsMap = new AnimationRetarget(sourcePhysics, targetPhysics, channels with { Bones = [0, 1, 2, 3], ReferenceBones = 4 });
        var physicsPose = new[] { T(), T(.25f), T(), T() };
        check(physicsMap.Map(physicsPose)[3] == targetPhysics.Bones[3].Reference,
            "a reference-only custom physics bone may keep its target rest transform when an animated ancestor differs");
        physicsPose[3] = T(.1f);
        var mappedPhysics = physicsMap.Map(physicsPose);
        check(Math.Abs(mappedPhysics[3].Position.X - .1f) < 1e-6,
            "an animated custom physics bone survives a j_sebo_b to j_sebo_c ancestry change");
        var reversePhysics = new AnimationRetarget(targetPhysics, sourcePhysics,
            channels with { Bones = [], Floats = [], Partitions = [], ReferenceBones = null, ReferenceFloats = null });
        var sourceRoundTrip = reversePhysics.Map(mappedPhysics);
        check(Vector3.Distance(sourceRoundTrip[1].Position, physicsPose[1].Position) < 1e-6 &&
              Vector3.Distance(sourceRoundTrip[3].Position, physicsPose[3].Position) < 1e-6,
            "live-space edits on reparented bones round-trip to canonical source space for game playback");
        var rotatedRest = T(2) with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2) };
        var rotation = AnimationRetarget.Transfer(T(1.5f), T(1), rotatedRest);
        check(Vector3.Distance(rotation.Position, new(2, .5f, 0)) < 1e-5 && Math.Abs(Quaternion.Dot(rotation.Rotation, rotatedRest.Rotation)) > .99999f,
            "reference orientation transforms motion deltas into target axes");
        reject(() => AnimationRetarget.Transfer(T(), T() with { Scale = Vector3.Zero }, T()), "singular rest scales block retargeting");
        var tall = S("tall", B("n_root", -1), B("n_hara", 0, 0, 1), B("j_kosi", 1, 0, .1f));
        var short_ = S("short", B("n_root", -1), B("n_hara", 0, 0, .9f), B("j_kosi", 1, 0, .1f));
        var placement = new AnimationRetarget(tall, short_, channels with { Bones = [1, 2], ReferenceBones = 3 });
        var lying = placement.Map([T(), T(.2f, .1f), T(0, .15f)]);
        var standing = placement.Map([T(), T(0, 1), T(0, .1f)]);
        check(Math.Abs(lying[1].Position.Y - .09f) < 1e-5 && Math.Abs(lying[1].Position.X - .18f) < 1e-5 && Math.Abs(standing[1].Position.Y - .9f) < 1e-5 &&
              Math.Abs(lying[2].Position.Y - .15f) < 1e-5,
            "a race rebuild scales the hips' move by the rests' heights, so a pose on the ground stays on it and the rest stays the rest");
        var reference = rotatedRest with { Scale = new(2, 3, 4) };
        var modified = new BoneTransform(new(3, 4, 5), Quaternion.CreateFromAxisAngle(Vector3.UnitX, .6f), new(3, 5, 7));
        foreach (sbyte hint in new sbyte[] { 1, 2 })
        {
            var encoded = AnimationRetarget.Encode(modified, reference, hint);
            var rotationAfterBlend = hint == 2 ? reference.Rotation * encoded.Rotation : encoded.Rotation * reference.Rotation;
            // The game applies a deprecated-additive track as delta * reference (measured on Smile's face): the delta
            // turns the reference's position too.
            var positionAfterBlend = hint == 2 ? encoded.Position + reference.Position
                : encoded.Position + Vector3.Transform(reference.Position, encoded.Rotation);
            check(Vector3.Distance(positionAfterBlend, modified.Position) < 1e-5 &&
                Vector3.Distance(encoded.Scale * reference.Scale, modified.Scale) < 1e-6 && Math.Abs(Quaternion.Dot(rotationAfterBlend, modified.Rotation)) > .99999f,
                $"blend hint {hint} reconstructs retargeted translation, scale and noncommuting rotation against the destination rest pose");
        }
        check(AnimationRetarget.Encode(modified, reference, 0) == modified, "normal animation output preserves the retargeted pose directly");
        check(AnimationRetarget.MapFloat(.75f, .5f, 1, 0) == .75f && AnimationRetarget.MapFloat(.75f, .5f, 1, 2) == 1.25f,
            "float retargeting preserves normal values and transfers additive deltas to target references");
        reject(() => AnimationSkeleton.Validate(source with { Bones = default }), "incomplete cached skeleton arrays fail validation");

        var sf = source with { FloatNames = ["blink", "smile"], ReferenceFloats = [0f, .5f], Partitions = [new("body", 0, 3)] };
        var tf = reordered with { FloatNames = ["smile", "blink"], ReferenceFloats = [.5f, 0f], Partitions = [new("body", 0, 3)] };
        var fc = channels with { Floats = [0, 1], ReferenceFloats = 2, Partitions = [0] };
        check(new AnimationRetarget(sf, tf, fc).FloatMap.SequenceEqual(new short[] { 1, 0 }), "floating channels map by exact names");
        reject(() => new AnimationRetarget(sf, target, fc), "missing floating channels block output");
        reject(() => new AnimationRetarget(sf, tf with { Partitions = [new("other", 0, 3)] }, fc), "missing destination partitions block output");
        reject(() => new AnimationRetarget(sf, tf with { Partitions = [new("body", 0, 1)] }, fc), "partition membership must cover mapped source bones");

        const string game = "chara/human/c0801/skeleton/base/b0001/skl_c0801b0001.sklb";
        SkeletonCandidate Candidate(SkeletonDescription s, string file) => new(new(SkeletonSourceKind.Mod,
            new(game, file, file, "Example mod", "root", file)), s, 0, "");
        var candidate = Candidate(source, "first.sklb");
        var malformed = Candidate(S("invalid", B("root", 0)), "invalid-container.sklb");
        var failures = new List<string>();
        var loaded = AnimationSkeletonIndex.ReadCandidatesAsync(new[] { malformed.Source, candidate.Source },
            s => s == malformed.Source ? Task.FromException<SkeletonCandidate>(new InvalidDataException("Invalid Havok animation container.")) : Task.FromResult(candidate),
            (s, e) => failures.Add(e.Message), CancellationToken.None).GetAwaiter().GetResult();
        check(loaded.Count == 1 && loaded[0] == candidate && failures.SequenceEqual(new[] { "Invalid Havok animation container." }),
            "invalid Havok container exceptions stay local to the candidate and scanning continues");
        check(AnimationSkeletonIndex.Rank(channels, [malformed, candidate], source, game).Selected?.Skeleton.Fingerprint == source.Fingerprint,
            "a malformed skeleton candidate does not interrupt matching the next valid skeleton");
        var distinctRest = source with { Fingerprint = "different", Bones = source.Bones.SetItem(1, B("hand", 0, 3)) };
        var other = Candidate(distinctRest, "second.sklb");
        var ambiguity = AnimationSkeletonIndex.Rank(channels, [candidate, other], source, game);
        check(ambiguity.State == SkeletonResolutionState.Ambiguous && ambiguity.Selected == null, "equal-ranked skeletons with different reference poses require a picker");
        check(AnimationSkeletonIndex.Rank(channels, [candidate, other], source, game, AnimationSkeletonIndex.SelectionId(other)).Selected == other with
            { Rank = ambiguity.Candidates.Single(c => c.Skeleton.Fingerprint == "different").Rank, Rationale = ambiguity.Candidates.Single(c => c.Skeleton.Fingerprint == "different").Rationale },
            "manual choice selects a compatible tied skeleton");
        check(AnimationSkeletonIndex.Rank(channels, [candidate, candidate with { Source = candidate.Source with { Resource = candidate.Source.Resource with { ResolvedPath = "alias.sklb" } } }], source, game).Candidates.Length == 1,
            "duplicate skeleton content is deduplicated before ambiguity checks");
        var library = AnimationSkeletonIndex.DeduplicateLibrary([candidate,
            candidate with { Source = candidate.Source with { Resource = candidate.Source.Resource with { ResolvedPath = "alias.sklb" } } }]);
        check(library.Length == 1 && library[0].Sources.Length == 2 && library[0].CandidateFor(game).Source.Resource.GamePath == game,
            "the session skeleton library retains aliases without duplicate skeleton entries");
        check(AnimationSkeletonIndex.Rank(channels, [Candidate(target, "short.sklb")], source, game).State == SkeletonResolutionState.Incompatible,
            "no matching source reports per-clip incompatibility");
        var closestRepair = AnimationSkeletonIndex.Rank(channels with { ReferenceBones = source.Bones.Length + 1 }, [candidate], source, game);
        check(closestRepair is { State: SkeletonResolutionState.Incompatible, Selected: null } && closestRepair.Candidates.IsEmpty,
            "an incompatible reference pose cannot be offered as a repair source that the decoder will reject");
        // A skeleton mod's Posing variant has its general variant's bones with other IVCS toe and genital rests; a
        // bake sampled on it freezes those rests into the output, so it is never picked or offered.
        SkeletonCandidate In(SkeletonCandidate c, string file, string? relative = null) =>
            c with { Source = c.Source with { Resource = c.Source.Resource with { ResolvedPath = file, RelativePath = relative ?? file } } };
        check(AnimationSkeletonIndex.IsPosingFile(new(game, @"D:\Mods\Skeleton Mod\Skeleton Mod\Posing\chara\human\c0801\skeleton\base\b0001\skl_c0801b0001.sklb", "")) &&
              AnimationSkeletonIndex.IsPosingFile(new(game, "synced.sklb", "", RelativePath: "files/posing/skl.sklb")) &&
              !AnimationSkeletonIndex.IsPosingFile(new(game, @"D:\Mods\Skeleton Mod\Skeleton Mod\Animation_General\chara\skl_c0801b0001.sklb", "")) &&
              !AnimationSkeletonIndex.IsPosingFile(new(game, @"D:\Mods\Some mod\Posing.sklb", "")),
            "a posing skeleton is one in a folder named Posing, not a file of that name");
        check(!AnimationSkeletonIndex.IsPosingFile(new(game, @"X:\Posing\Mods\Skeleton Mod\Animation_General\chara\skl_c0801b0001.sklb", "",
                  "Skeleton Mod", @"X:\Posing\Mods\Skeleton Mod", "Animation_General/chara/skl_c0801b0001.sklb")) &&
              !AnimationSkeletonIndex.IsPosingFile(new(game, @"X:\Posing\Mods\Posing\chara\skl_c0801b0001.sklb", "", ModRoot: @"X:\Posing\Mods\Posing")) &&
              // ModRoot is the mod's own folder, so its first folder is inside the mod.
              AnimationSkeletonIndex.IsPosingFile(new(game, @"X:\Posing\Mods\Skeleton Mod\Posing\chara\skl_c0801b0001.sklb", "", ModRoot: @"X:\Posing\Mods\Skeleton Mod")) &&
              AnimationSkeletonIndex.InModPath(new(game, @"X:\Posing\Mods\Skeleton Mod\Posing\skl.sklb", "", ModRoot: @"X:\Posing\Mods\Skeleton Mod\")) == "Posing/skl.sklb",
            "only folders inside the mod count: a Penumbra root or a mod named Posing doesn't make its skeletons posing ones");
        var posingFile = In(other, @"D:\Mods\Skeleton Mod\Posing\skl.sklb");
        var leftOut = AnimationSkeletonIndex.Rank(channels, [posingFile, candidate], source, game);
        check(leftOut is { State: SkeletonResolutionState.Matched } && leftOut.Selected!.Skeleton.Fingerprint == source.Fingerprint &&
              leftOut.Candidates.All(c => c.Skeleton.Fingerprint != "different"),
            "a posing skeleton is neither picked nor offered when another skeleton fits as well");
        var syncedCopy = In(other, @"D:\Mods\Someone@World\skl.sklb");
        check(AnimationSkeletonIndex.Rank(channels, [syncedCopy, candidate], source, game,
                posing: AnimationSkeletonIndex.PosingSkeletons([posingFile])).Selected?.Skeleton.Fingerprint == source.Fingerprint,
            "a byte-identical copy of a posing skeleton outside its Posing folder is left out too");
        check(AnimationSkeletonIndex.Rank(channels, [posingFile, candidate], source, game, AnimationSkeletonIndex.SelectionId(posingFile)).Selected?.Skeleton.Fingerprint == source.Fingerprint,
            "an earlier choice of a posing skeleton falls back to the skeleton that fits");
        check(AnimationSkeletonIndex.Rank(channels, [posingFile], source, game).Selected?.Skeleton.Fingerprint == "different",
            "a posing skeleton is still used when no other skeleton fits");
        check(AnimationSkeletonIndex.Rank(channels, [candidate, other], source, game, "removed").State == SkeletonResolutionState.Ambiguous,
            "changed source fingerprints invalidate a previous manual selection");
        var changedBytes = candidate with { Source = candidate.Source with { Resource = candidate.Source.Resource with { Hash = "changed-content" } } };
        check(AnimationSkeletonIndex.Rank(channels, [changedBytes, other], source, game, AnimationSkeletonIndex.SelectionId(candidate)).State == SkeletonResolutionState.Ambiguous,
            "changed file content invalidates a manual choice even when the decoded skeleton fingerprint is unchanged");
        var clip = new AnimationClip("example.pap", "walk", 0, 0, 1, game, target.Fingerprint, target, ambiguity, "motion");
        var capture = new AnimationCapture("walk", 1, 1, Guid.NewGuid(), "Test", "Walk", clip, clip,
            ["example.pap"], [], DateTime.UtcNow, true);
        var recent = capture with { Id = "idle", DisplayName = "Idle" };
        var merged = AnimationObserver.MergeHistory([capture], [recent]);
        check(merged.Length == 2 && merged[0].Playing && !merged[1].Playing && merged[0].Clip.Resolution?.State == SkeletonResolutionState.Ambiguous,
            "a mismatched clip remains listed and playing while old clips become recent");
        var staleSource = new AnimationResource(clip.GamePath, "resolved.pap", "before-edit-hash");
        var sourcedCapture = capture with { Sources = [staleSource] };
        var refreshedByEdit = AnimationObserver.ApplyUpdatedSources([sourcedCapture], "walk", [staleSource with { Hash = "after-edit-hash" }]);
        var untouchedCapture = AnimationObserver.ApplyUpdatedSources([sourcedCapture], "other-clip", [staleSource with { Hash = "after-edit-hash" }]);
        check(refreshedByEdit.Single().Sources.Single().Hash == "after-edit-hash" && untouchedCapture.Single().Sources.Single().Hash == "before-edit-hash",
            "an in-place edit's refreshed source hash reaches only its own captured clip, by id and game path");
        // The walk and the run both live in move_a: saving one moves the other onto the saved file too.
        var sibling = sourcedCapture with { Id = "run", Clip = clip with { Name = "run", BindingIndex = 1 } };
        var otherFile = sourcedCapture with { Id = "idle", Sources = [staleSource with { GamePath = "idle.pap" }] };
        var otherCollection = sibling with { Id = "elsewhere", CollectionId = Guid.NewGuid() };
        var siblings = AnimationObserver.ApplyUpdatedSources([sourcedCapture, sibling, otherFile, otherCollection], "walk",
            [staleSource with { Hash = "after-edit-hash" }]);
        check(siblings[1].Sources.Single().Hash == "after-edit-hash" && siblings[2].Sources.Single().Hash == "before-edit-hash" &&
              siblings[3].Sources.Single().Hash == "before-edit-hash",
            "an in-place edit refreshes other clips captured from the same file in the same collection, and nothing else");
        ChoiceCarry(check, ambiguity);
        ReadAsChoice(check, ambiguity);
        ListenerLeftovers(check, ambiguity);
        var selectedResolution = ambiguity with { State = SkeletonResolutionState.Matched, Selected = ambiguity.Candidates[0] };
        var request = new AnimationBakeRequest(Guid.NewGuid(), capture with { Clip = clip with { Resolution = selectedResolution }, Startup = clip with { Resolution = selectedResolution } },
            AnimationDestination.NewMod, "Repair", true, AnimationOperation.RepairSkeleton);
        var compact = AnimationCommitService.RecoveryRequest(request);
        check(compact.Operation == AnimationOperation.RepairSkeleton && compact.Capture.Clip.Resolution!.Candidates.Length == 1 &&
            compact.Capture.Startup!.Resolution!.Candidates.Length == 1 && compact.Capture.Clip.Resolution.Selected == selectedResolution.Selected &&
            compact.Capture.Clip.TargetSkeleton == target,
            "recovery retains selected source and destination identities without serializing the whole skeleton index");
        // Repair retargets onto standard skeletons found among the files mapped to the live
        // path, never onto the live rig, which all-in-one skeleton mods grow to every group.
        var rigs = (Game: AnimationBonesFixture.Rigs.Game, Ivcs: AnimationBonesFixture.Rigs.Ivcs,
            Yas: AnimationBonesFixture.Rigs.Yas, AllInOne: AnimationBonesFixture.Rigs.AllInOne);
        const string live = "chara/human/c0801/skeleton/base/b0001/skl_c0801b0001.sklb";
        SkeletonCandidate Mapped(SkeletonDescription s, string file, string path = live) =>
            new(new(SkeletonSourceKind.Mod, new(path, file, file, file, "root", file)), s, 0, "");
        var standards = AnimationSkeletonIndex.Standards(rigs.Game, [
            Mapped(rigs.AllInOne, "nf.sklb"),
            Mapped(rigs.Yas, "yas.sklb"),
            Mapped(rigs.Ivcs with { Fingerprint = "ivcs-before-late-bone", Bones = rigs.Ivcs.Bones.RemoveAt(9) }, "ivcs-old.sklb"),
            Mapped(rigs.Ivcs, "ivcs.sklb"),
            Mapped(rigs.Ivcs with { Fingerprint = "other-race" }, "other.sklb", "chara/human/c0101/skeleton/base/b0001/skl_c0101b0001.sklb"),
        ], live);
        check(standards.Select(s => s.Standard).SequenceEqual([SkeletonStandard.Vanilla, SkeletonStandard.Ivcs, SkeletonStandard.IvcsYas]) &&
              standards[0].Skeleton == rigs.Game && standards[1].Skeleton == rigs.Ivcs && standards[2].Skeleton == rigs.Yas && standards[2].Origin == "yas.sklb",
            "standards are the game's skeleton and the main IVCS and YAS layouts mapped to the live path; the all-in-one rig is none");
        var yasPosing = rigs.Yas with { Fingerprint = "yas-posing" };
        var posingStandards = AnimationSkeletonIndex.Standards(rigs.Game, [
            Mapped(yasPosing, @"A mod\Posing\skl.sklb"),
            Mapped(yasPosing, @"B mod\Posing\skl.sklb"),
            Mapped(yasPosing, @"Someone@World\skl.sklb"),
            Mapped(rigs.Yas, @"Z mod\Animation_General Usage\skl.sklb"),
        ], live);
        check(posingStandards.Last() is { Standard: SkeletonStandard.IvcsYas } yasStandard && yasStandard.Skeleton == rigs.Yas,
            "the IVCS + YAS standard is never the Posing variant, though more files and earlier paths hold it");
        check(AnimationSkeletonIndex.Standards(rigs.Game, [Mapped(yasPosing, @"A mod\Posing\skl.sklb")], live)
                .All(s => s.Standard != SkeletonStandard.IvcsYas),
            "with only the Posing variant found there is no IVCS + YAS standard to repair onto");
        check(AnimationSkeletonIndex.Standards(null, [Mapped(rigs.Ivcs, "ivcs.sklb")], live).IsEmpty &&
              AnimationSkeletonIndex.Standards(rigs.Game, [], live).Single().Standard == SkeletonStandard.Vanilla,
            "without the game's own skeleton there is no standard; without mods there is only the game's");

        var everyTrack = channels with { OriginalSkeleton = "c0801", Bones = [.. Enumerable.Range(0, rigs.AllInOne.Bones.Length).Select(i => (short)i)], ReferenceBones = null };
        var toGame = new AnimationRetarget(rigs.AllInOne, rigs.Game, everyTrack, dropMissing: true);
        check(toGame.MapTracks(everyTrack.Bones).SequenceEqual(new short[] { 0, 1, 2, 3, 4, 5, 6 }),
            "a repair of an every-bone animation onto the game's skeleton binds only its bones, the late bone back at the game's index");
        check(new AnimationRetarget(rigs.AllInOne, rigs.Yas, everyTrack, dropMissing: true).MapTracks(everyTrack.Bones)
                .SequenceEqual(new short[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }),
            "a repair onto IVCS + YAS moves IVCS physics and YAS bones back to their standard indices");
        var earMoves = rigs.AllInOne.Bones.Select(b => b.Reference).ToArray();
        earMoves[8] = earMoves[8] with { Position = earMoves[8].Position + Vector3.UnitY };
        reject(() => new AnimationRetarget(rigs.AllInOne, rigs.Game, everyTrack).Map(earMoves),
            "without a chosen target, a moving bone the target lacks still blocks retargeting");
        check(toGame.Map(earMoves).SequenceEqual(rigs.Game.Bones.Select(b => b.Reference)),
            "a repair onto a chosen standard leaves out a moving bone that standard lacks");
        var withMid = S("with-mid", B("root", -1), B("nf_mid", 0, 1), B("j_kao", 1, 1));
        var withoutMid = S("without-mid", B("root", -1), B("j_kao", 0, 2));
        var midChannels = channels with { Bones = [0, 1], ReferenceBones = null };
        var dropMid = new AnimationRetarget(withMid, withoutMid, midChannels, dropMissing: true);
        check(dropMid.MapTracks(midChannels.Bones).SequenceEqual(new short[] { 0 }) &&
              Math.Abs(dropMid.Map(new[] { T(), T(1.5f), T(1) })[1].Position.X - 2.5f) < 1e-6,
            "a left-out moving bone still moves the kept bone below it, which the bake then tracks");

        var repairRequest = request with
        {
            RepairTarget = SkeletonStandard.Ivcs,
            Capture = request.Capture with { Clip = request.Capture.Clip with { Resolution = selectedResolution with { Standards = standards } } },
        };
        check(AnimationCommitService.RecoveryRequest(repairRequest).Capture.Clip.Resolution!.Standards.Single().Standard == SkeletonStandard.Ivcs &&
              AnimationCommitService.RecoveryRequest(repairRequest with { Operation = AnimationOperation.ExcludeBones, RepairTarget = null })
                  .Capture.Clip.Resolution!.Standards.IsEmpty,
            "recovery keeps only the standard skeleton a repair used");

        var frames = AnimationPoseRules.SampleCount(1, 25);
        check(frames >= 31 && (frames - 1) % 24 == 0, "uniform bake grid includes every source sample even below thirty frames per second");

        var temp = Path.Combine(Path.GetTempPath(), "ie-skeleton-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            File.WriteAllBytes(Path.Combine(temp, "disabled.sklb"), [1]);
            File.WriteAllBytes(Path.Combine(temp, "inactive.sklb"), [2]);
            File.WriteAllText(Path.Combine(temp, "meta.json"), JsonSerializer.Serialize(new { DefaultData = new { Files = new Dictionary<string, string> { [game] = "disabled.sklb" } } }));
            File.WriteAllText(Path.Combine(temp, "group_001.json"), JsonSerializer.Serialize(new { Options = new[] { new { Files = new Dictionary<string, string> { [game] = "inactive.sklb" } } } }));
            var scan = AnimationSkeletonIndex.Scan(new[] { ("Disabled mod", temp) }, CancellationToken.None);
            check(scan.Length == 2 && scan.All(s => s.Resource.GamePath == game && s.Resource.ModDirectory == "Disabled mod"), "registered mod scan includes disabled mods, inactive options and v4 mappings");
            File.Delete(Path.Combine(temp, "inactive.sklb"));
            check(AnimationSkeletonIndex.Scan(new[] { ("Disabled mod", temp) }, CancellationToken.None).Length == 1, "rescan drops removed skeleton files");
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            try { AnimationSkeletonIndex.Scan(new[] { ("Disabled mod", temp) }, cancel.Token); check(false, "skeleton scan respects cancellation"); }
            catch (OperationCanceledException) { check(true, "skeleton scan respects cancellation"); }
            var journals = new AnimationJournalStore(temp);
            journals.Save(new AnimationEditJournal { Id = repairRequest.Id, Request = AnimationCommitService.RecoveryRequest(repairRequest) });
            var reloaded = new AnimationJournalStore(temp).Load().Single().Request;
            check(reloaded.RepairTarget == SkeletonStandard.Ivcs && reloaded.Capture.Clip.Resolution!.Standards.Single().Skeleton.Fingerprint == "ivcs",
                "a repair journal keeps its target and that standard's skeleton");
            var options = new JsonSerializerOptions { IncludeFields = true };
            var roundtrip = JsonSerializer.Deserialize<SkeletonDescription>(JsonSerializer.Serialize(source, options), options)!;
            check(roundtrip.Bones.SequenceEqual(source.Bones) && roundtrip.Fingerprint == source.Fingerprint, "skeleton cache round-trips reference transforms and hierarchy");
        }
        finally { Directory.Delete(temp, true); }
    }

    // Phase 3 Task 12, vault ruling 2026-11-25: a skeleton chosen under Source on a saved clip carries over to the saved file, so it
    // holds once the game plays that file. The listener hears the saved file as the same capture under another choice key.
    private static void ChoiceCarry(Action<bool, string> check, SkeletonResolution tie)
    {
        var first = tie.Candidates[0];
        var second = tie.Candidates[1];
        static string Id(SkeletonCandidate? candidate) => candidate == null ? "none" : AnimationSkeletonIndex.SelectionId(candidate);
        // What the skeleton index finds for a file on its own: the first skeleton, of both or of the first alone.
        var both = new SkeletonResolution(SkeletonResolutionState.Matched, [first, second], first);
        var firstOnly = new SkeletonResolution(SkeletonResolutionState.Matched, [first], first);
        CarryBench Opened()
        {
            var opened = new CarryBench();
            opened.Publish(CarryBench.Heard("before"));
            opened.Match(both);
            return opened;
        }

        var bench = Opened();
        var open = bench.History[0].Clip;
        bench.Choose(open, second);
        // A save in place moves the capture's sources onto the saved file; its key stays the file captured.
        bench.History = AnimationObserver.ApplyUpdatedSources(bench.History, CarryBench.CaptureId, [CarryBench.File("after")]);
        bench.Saved(open, "after");
        bench.Publish(CarryBench.Heard("after"));
        bench.Match(both);
        check(Id(bench.Shown("after")) == Id(second) && bench.Choices.ChoiceFor(bench.KeyOf("after")) == Id(second),
            "a skeleton chosen before a save holds on the saved file once the listener hears it [Task 12]");

        bench = Opened();
        open = bench.History[0].Clip;
        bench.Choose(open, second);
        bench.Publish(CarryBench.Heard("after"));
        bench.Match(both);
        bench.Saved(open, "after");
        var shownAtOnce = Id(bench.Shown("after"));
        var keptAtOnce = Id(bench.Choices.Kept(CarryBench.Actor, bench.History[0].Clip)?.Selected);
        bench.Publish(CarryBench.Heard("after"));
        check(shownAtOnce == Id(second) && keptAtOnce == Id(second) && Id(bench.Shown("after")) == Id(second),
            "a saved file heard and matched before the save's reload gets the choice once the reload comes, and keeps it when heard again [Task 12]");

        bench = Opened();
        open = bench.History[0].Clip;
        bench.Saved(open, "after");
        bench.Publish(CarryBench.Heard("after"));
        bench.Match(both);
        // The window still chooses under the file it read, from the candidates of the saved file's match it shows.
        bench.Choose(open with { Resolution = bench.History[0].Clip.Resolution }, second);
        check(Id(bench.Shown("after")) == Id(second),
            "a skeleton chosen on the open clip after the listener heard the saved file holds on that file [Task 12]");

        bench = Opened();
        open = bench.History[0].Clip;
        bench.Choose(open, second);
        bench.Saved(open, "after");
        bench.Publish(CarryBench.Heard("after"));
        bench.Match(both);
        // Opened afresh from the saved file's capture, the clip's key is that file's.
        bench.Choose(bench.History[0].Clip, first);
        bench.Publish(CarryBench.Heard("after"));
        bench.Match(both);
        check(Id(bench.Shown("after")) == Id(first) && bench.Choices.ChoiceFor(bench.KeyOf("after")) == Id(first),
            "a skeleton chosen on the saved file's own capture is never overwritten by the save's older choice [Task 12]");

        bench = Opened();
        open = bench.History[0].Clip;
        bench.Choose(open, second);
        bench.Saved(open, "after");
        bench.Publish(CarryBench.Heard("after"));
        bench.Match(firstOnly);
        check(Id(bench.Shown("after")) == Id(first) && bench.History[0].Clip.Resolution == firstOnly,
            "a choice the saved file's match doesn't offer isn't forced: that file keeps its own match [Task 12]");

        bench = Opened();
        open = bench.History[0].Clip;
        bench.Choose(open, second);
        bench.Saved(open, "after");
        bench.Publish(CarryBench.Heard("switched"));
        bench.Match(both);
        var switched = Id(bench.Shown("switched"));
        bench.Publish(CarryBench.Heard("after", Guid.NewGuid()));
        bench.Match(both);
        check(switched == Id(first) && Id(bench.Shown("after")) == Id(first),
            "a save's choice goes only to the file it wrote: another file or collection under the same capture keeps its own match [Task 12]");

        bench = Opened();
        open = bench.History[0].Clip;
        bench.Choose(open, second);
        bench.Saved(open, "first-save");
        bench.Saved(open, "second-save");
        bench.Publish(CarryBench.Heard("first-save"));
        bench.Match(both);
        var older = Id(bench.Shown("first-save"));
        bench.Publish(CarryBench.Heard("second-save"));
        bench.Match(both);
        check(older == Id(first) && Id(bench.Shown("second-save")) == Id(second),
            "a second save of the clip moves its carry onto the newer file [Task 12]");

        // A choice lands on the framework thread after a match read the choices, and the match's result is written after it: the
        // match's apply, on the framework thread, puts the choice back.
        bench = Opened();
        open = bench.History[0].Clip;
        var raced = bench;
        raced.Match(both, meanwhile: () => raced.Choose(raced.History[0].Clip, second));
        check(Id(raced.History[0].Clip.Resolution?.Selected) == Id(second) && Id(raced.Choices.Kept(CarryBench.Actor, open)?.Selected) == Id(second),
            "a skeleton chosen while a match ran holds over that match's result [Task 12]");

        bench = new CarryBench();
        bench.Publish(CarryBench.Heard("before", startupHash: "start-before"));
        bench.Match(both);
        var opening = bench.History[0].Startup!;
        bench.Choose(opening, second);
        bench.Publish(CarryBench.Heard("before", startupHash: "start-after"));
        bench.Match(both);
        bench.Saved(opening, "start-after");
        check(Id(bench.History[0].Startup?.Resolution?.Selected) == Id(second) && Id(bench.History[0].Clip.Resolution?.Selected) == Id(first),
            "a startup's skeleton choice holds on its saved file, and its loop keeps its own match [Task 12]");

        bench = Opened();
        open = bench.History[0].Clip;
        var quiet = !bench.Choices.Carrying;
        bench.Choose(open, second);
        bench.Saved(open, "after");
        var carrying = bench.Choices.Carrying;
        bench.Choices.Clear();
        check(quiet && carrying && !bench.Choices.Carrying && bench.Choices.ChoiceFor(CarryBench.Key(open)) == null,
            "only a save starts a carry, and the library rebuild's refresh forgets carries with the choices [Task 12]");

        // Which reloads of the Timeline window start a carry: a save's own, reading the file that save wrote while it stands.
        const string path = "chara/human/c0101/animation/a0001/bt_common/emote/sample.pap";
        AnimationEditJournal Save(string state) => new()
        {
            Id = Guid.NewGuid(), State = state,
            Files = [new AnimationFileChange(path, "target.pap", "Ring Mod", "root", "sample.pap", "before", "after", "", "")],
        };
        var saved = Save("Completed");
        bool Carries(bool keepView = true, bool sameClip = true, bool again = false, bool afterUndo = false, bool standalone = false,
            bool fileMatched = false, AnimationEditJournal? lastSave = null, string hash = "after") =>
            SkeletonChoices.CarriesOnReload(keepView, sameClip, again, afterUndo, standalone, fileMatched, null, null, false, null, null, lastSave ?? saved, path, hash);
        check(Carries(), "a save's reload of the clip it saved starts a carry [Task 12]");
        check(!Carries(lastSave: Save("Undone")) && !Carries(lastSave: Save("FilesUndone")) && !Carries(afterUndo: true) && !Carries(hash: "before"),
            "an undo's reload starts no carry: its save is undone, or the file read isn't the one the save wrote [Task 12]");
        check(!Carries(again: true) && !Carries(keepView: false) && !Carries(sameClip: false),
            "Edit again, a fresh open and another clip start no carry [Task 12]");
        check(!Carries(fileMatched: true) && !Carries(standalone: true) &&
              !SkeletonChoices.CarriesOnReload(true, true, false, false, false, false, null, null, false, null, null, null, path, "after"),
            "a file matched for its own binding or race, an expression on its own and a reload with no save start no carry [Task 12]");
    }

    // Phase 4 Task 3, vault ruling 2026-11-27: a skeleton chosen on a clip read as another race than its capture's header names holds
    // after a save, in the window and for the saved file, as long as the clip is still read as the race it was chosen under. A save
    // that rebuilt the clip for another race still drops it (in game 2026-11-17), and a file matched for its own binding is as before.
    private static void ReadAsChoice(Action<bool, string> check, SkeletonResolution tie)
    {
        var first = tie.Candidates[0];
        var second = tie.Candidates[1];
        static string Id(SkeletonCandidate? candidate) => candidate == null ? "none" : AnimationSkeletonIndex.SelectionId(candidate);
        // The captured file's header names c0101; the window reads the clip as c1401, the race its motion is built for. The reload's
        // match for the saved file picks the first skeleton, as a match without a preference does; the window had the second selected.
        const string header = "c0101", readAs = "c1401", rebuilt = "c0801";
        const string path = "chara/human/c0101/animation/a0001/bt_common/emote/sample.pap";
        var reloaded = new SkeletonResolution(SkeletonResolutionState.Matched, [first, second], first);
        var had = reloaded with { Selected = second };
        var firstOnly = new SkeletonResolution(SkeletonResolutionState.Matched, [first], first);
        // The clip as the Timeline window holds it: read as `model`, matched for its file or not, from a capture whose header names `captured`.
        AnimationTimelineSource Read(string? model, bool fileMatched, SkeletonResolution resolution, string? captured = header)
        {
            var clip = new AnimationClip(path, "sample", 0, 0, 7, "chara/human/c0101/skeleton/base/b0001/skl_c0101b0001.sklb", "rig",
                Resolution: resolution, BindingFingerprint: "motion",
                SourceIdentity: captured == null ? null : new AnimationSourceIdentity([], null, captured, captured, "mapping"));
            var capture = new AnimationCapture("loop", 1, 1, Guid.NewGuid(), "Test", "Sample", clip, null, [path], [], DateTime.UtcNow, true);
            return new AnimationTimelineSource(capture, false, clip, new AnimationResource(path, "sample.pap", "after"), [], 0, [], null, null)
                { FileModel = model, FileMatched = fileMatched };
        }
        // What the window's Apply runs for a same-clip reload that keeps the view: the match it shows and whether the read-as race holds.
        (SkeletonResolution? Shown, bool Holds) Reload(AnimationTimelineSource? before, AnimationTimelineSource loaded) =>
            SkeletonChoices.OnReload(true, true, before, loaded);
        var saved = new AnimationEditJournal
        {
            Id = Guid.NewGuid(), State = "Completed",
            Files = [new AnimationFileChange(path, "target.pap", "Ring Mod", "root", "sample.pap", "before", "after", "", "")],
        };
        // The carry gate as Apply asks it: the reload matched for its file or not, the race the saved file's header names (`now`) and the
        // captured one, the read-as race holding, the choice kept under the clip's key and the match the window shows.
        bool Carries(bool fileMatched, bool holds, string? choice, SkeletonResolution? shown, string? now = header, string? captured = header) =>
            SkeletonChoices.CarriesOnReload(true, true, false, false, false, fileMatched, captured, now, holds, choice, shown, saved, path, "after");

        // After the save the header names the race the clip was read as (or the file is read as it again): the window reads it as c1401.
        check(Reload(Read(readAs, true, had), Read(readAs, true, reloaded)) is { Holds: true } kept && Id(kept.Shown?.Selected) == Id(second),
            "a clip read as another race keeps its chosen skeleton after a save while it is still read as that race [Task 3 phase 4]");
        check(ReferenceEquals(Reload(Read(readAs, true, had), Read(readAs, true, firstOnly)).Shown, firstOnly) &&
              ReferenceEquals(SkeletonChoices.KeptSelection(reloaded, null), reloaded),
            "a read-as reload whose match doesn't offer the chosen skeleton keeps its own match [Task 3 phase 4]");
        check(Reload(Read(header, false, had), Read(rebuilt, true, reloaded)) is { Holds: false } dropped && Id(dropped.Shown?.Selected) == Id(first),
            "a save that rebuilt the clip for another race still drops the chosen skeleton [Task 3 phase 4, 2026-11-17]");
        check(Reload(Read(readAs, true, had), Read(rebuilt, true, reloaded)) is { Holds: false } other && Id(other.Shown?.Selected) == Id(first),
            "a reload read as another race than the one the skeleton was chosen under drops it [Task 3 phase 4]");
        check(Reload(Read(header, true, had), Read(header, true, reloaded)) is { Holds: false } own && ReferenceEquals(own.Shown, reloaded) &&
              !Reload(Read(readAs, true, had, null), Read(readAs, true, reloaded, null)).Holds &&
              !SkeletonChoices.OnReload(false, true, Read(readAs, true, had), Read(readAs, true, reloaded)).ReadAsHolds &&
              !SkeletonChoices.OnReload(true, false, Read(readAs, true, had), Read(readAs, true, reloaded)).ReadAsHolds &&
              !Reload(null, Read(readAs, true, reloaded)).Holds,
            "a clip read as its capture's own race, or whose capture names none, is left to its file's match, as before [Task 3 phase 4]");
        // The race is all the window compares: a clip a save rebuilt for another race, saved again as that race, holds too.
        check(Reload(Read(rebuilt, true, had), Read(rebuilt, true, reloaded)) is { Holds: true } again && Id(again.Shown?.Selected) == Id(second),
            "a clip saved again as the race an earlier save rebuilt it for keeps the skeleton selected under that race [Task 3 phase 4]");
        // Review F2: the rematch after a race-changing save failed, so the clip kept its capture's match, from the old race.
        check(Reload(Read(rebuilt, false, had), Read(rebuilt, true, reloaded)) is { Holds: false } unmatched && ReferenceEquals(unmatched.Shown, reloaded),
            "a clip whose match after a race change failed keeps no skeleton from the old race on its next reload [Task 3 phase 4, F2]");
        // The reload's match may be a tie with nothing selected, the reason a skeleton was chosen.
        check(Reload(Read(readAs, true, had), Read(readAs, true, tie)).Shown is { State: SkeletonResolutionState.Matched } fromTie &&
              Id(fromTie.Selected) == Id(second),
            "a read-as reload whose match is a tie takes the skeleton chosen before [Task 3 phase 4]");

        check(Carries(true, true, Id(second), had) && Carries(false, false, null, null),
            "the carry gate lets a save's reload through when the clip is still read as the race its skeleton was chosen under [Task 3 phase 4]");
        check(!Carries(true, false, Id(second), had) && !Carries(true, false, null, null),
            "a reload read as another race, a rebuild for another race and a file matched for its own binding start no carry, as before [Task 3 phase 4]");
        check(!Carries(true, true, Id(second), reloaded) && !Carries(true, true, null, had),
            "a read-as reload carries only the skeleton the window kept, not another choice under the clip's key [Task 3 phase 4, F1]");
        // Review LM5: a reload not matched for its file whose header names another race than the capture's: the rematch failed.
        check(!Carries(false, false, null, null, rebuilt) && !Carries(false, true, Id(second), had, readAs),
            "a reload whose rematch after a race change failed starts no carry, read as another race or not [Task 3 phase 4, LM5]");
        check(Carries(false, false, null, null, header) && Carries(false, false, null, null, null) && Carries(false, false, null, null, rebuilt, null),
            "a reload not matched for its file carries while its header names the captured race, or either names none [Task 3 phase 4, LM5]");

        // The saved file's capture: the listener hears it under another key, matched as c1401 since its header names that race now.
        // `chooseFirst` makes the choice under the clip's key before the window opened; `opened` and `saves` are the window's reads.
        CarryBench Saving(Action<CarryBench>? chooseFirst, AnimationTimelineSource opened, params AnimationTimelineSource[] saves)
        {
            var bench = new CarryBench();
            bench.Publish(CarryBench.Heard("before"));
            bench.Match(reloaded);
            var open = bench.History[0].Clip;
            chooseFirst?.Invoke(bench);
            var shown = opened;
            foreach (var read in saves)
            {
                bench.History = AnimationObserver.ApplyUpdatedSources(bench.History, CarryBench.CaptureId, [CarryBench.File("after")]);
                var (keptNow, holdsNow) = SkeletonChoices.OnReload(true, true, shown, read);
                if (Carries(read.FileMatched, holdsNow, bench.Choices.ChoiceFor(CarryBench.Key(open)), keptNow, read.FileModel,
                        read.Clip.SourceIdentity?.PapModel))
                    bench.Saved(open, "after");
                shown = read with { Clip = read.Clip with { Resolution = keptNow } };
            }
            bench.Publish(CarryBench.Heard("after"));
            bench.Match(reloaded);
            return bench;
        }
        // The window's clip keeps the capture's key; the skeleton is chosen in it, from the candidates of its match as c1401.
        var chosen = Saving(bench => bench.Choose(bench.History[0].Clip with { Resolution = reloaded }, second), Read(readAs, true, had),
            Read(readAs, true, reloaded));
        check(Id(chosen.Shown("after")) == Id(second) && chosen.Choices.ChoiceFor(chosen.KeyOf("after")) == Id(second),
            "the saved file's capture gets the skeleton chosen on a clip read as another race [Task 3 phase 4]");
        // Review F1, scenario A: chosen under the header's race in the Source page before the window opened, which read the clip as
        // c1401 and dropped it for its own match; the save's reload keeps that match, and the old choice must not reach the saved file.
        var older = Saving(bench => bench.Choose(bench.History[0].Clip, second), Read(readAs, true, reloaded), Read(readAs, true, reloaded));
        check(Id(older.Shown("after")) == Id(first),
            "a choice made under the header's race before the clip was read as another race doesn't reach the saved file [Task 3 phase 4, F1]");
        // Scenario B: chosen under c0101, then a save rebuilt the clip for c0801 and the next saved it again as c0801.
        var beforeRebuild = Saving(bench => bench.Choose(bench.History[0].Clip, second), Read(header, false, had),
            Read(rebuilt, true, reloaded), Read(rebuilt, true, reloaded));
        check(Id(beforeRebuild.Shown("after")) == Id(first),
            "a choice made before a save rebuilt the clip for another race doesn't reach the file a later save wrote [Task 3 phase 4, F1]");
        // Review LM5: chosen under c0101, then a save rebuilt the clip for c0801 and its reload's rematch failed, so the reload isn't
        // matched for its file and still holds the capture's match, from the old race.
        var failedRematch = Saving(bench => bench.Choose(bench.History[0].Clip, second), Read(header, false, had), Read(rebuilt, false, had));
        check(Id(failedRematch.Shown("after")) == Id(first),
            "a choice made before a save rebuilt the clip for another race doesn't reach the saved file when the reload's rematch failed [Task 3 phase 4, LM5]");
    }

    // Phase 4 Task 12, from phase 3 Task 12's review: (b) a skeleton choice is its clip's actor's, whichever character the listener
    // follows when it is made; (c) a save that wrote the clip's other half too (a new mod takes the loop's startup along) carries that
    // half's own choice to it; (d) an undo's reload says afterUndo only when layers come back, which costs the carry nothing.
    private static void ListenerLeftovers(Action<bool, string> check, SkeletonResolution tie)
    {
        var first = tie.Candidates[0];
        var second = tie.Candidates[1];
        static string Id(SkeletonCandidate? candidate) => candidate == null ? "none" : AnimationSkeletonIndex.SelectionId(candidate);
        var both = new SkeletonResolution(SkeletonResolutionState.Matched, [first, second], first);
        // Every other actor's clips, as the listener's Owner reads them.
        static List<AnimationCapture> Listed(CaptureHistories others)
        {
            var all = new List<AnimationCapture>();
            others.Map(list => { all.AddRange(list); return list; });
            return all;
        }
        ulong Owner(CarryBench bench, AnimationClip clip) => AnimationObserver.OwnerOf(clip, CarryBench.Actor, bench.History, Listed(bench.Others));

        // (b) The listener heard the partner play the clip and matched it, then followed you (Update keeps the partner's list), who plays
        // another file, or the same one.
        CarryBench PartnerHeard(bool youPlayItToo)
        {
            var bench = new CarryBench();
            bench.Publish(CarryBench.Heard("before", actor: CarryBench.Partner));
            bench.Match(both);
            bench.Others.Set(CarryBench.Partner, bench.History.Select(c => c with { Playing = false }).ToImmutableArray());
            bench.History = [];
            bench.Publish(CarryBench.Heard(youPlayItToo ? "before" : "mine"));
            bench.Match(both);
            return bench;
        }
        var heard = PartnerHeard(false);
        var partnerClip = heard.Others.Of(CarryBench.Partner)[0].Clip;
        check(Owner(heard, partnerClip) == CarryBench.Partner && Owner(heard, heard.History[0].Clip) == CarryBench.Actor,
            "a clip heard on a partner is the partner's while the listener follows you, and your own clip is yours [Task 12 phase 4, b]");
        // A caller that holds the clip alone finds its actor through OwnerOf.
        heard.Choose(partnerClip, second, Owner(heard, partnerClip));
        var onPartner = Id(heard.Others.Of(CarryBench.Partner)[0].Clip.Resolution?.Selected);
        var keyed = heard.Choices.ChoiceFor(CarryBench.Key(CarryBench.Partner, partnerClip)) == Id(second) &&
                    heard.Choices.ChoiceFor(CarryBench.Key(partnerClip)) == null;
        // Followed again, the partner plays the clip on: heard and matched, it keeps the skeleton.
        heard.History = heard.Others.Of(CarryBench.Partner);
        heard.Publish(CarryBench.Heard("before", actor: CarryBench.Partner));
        heard.Match(both);
        check(onPartner == Id(second) && keyed && Id(heard.History[0].Clip.Resolution?.Selected) == Id(second),
            "a skeleton chosen in a partner's workspace while the listener follows you is the partner's, in its list and once heard again [Task 12 phase 4, b]");

        var twins = PartnerHeard(true);
        var theirs = twins.Others.Of(CarryBench.Partner)[0].Clip;
        var named = Owner(twins, theirs);
        twins.Choose(theirs, second, CarryBench.Partner);
        check(named == CarryBench.Actor && Id(twins.Others.Of(CarryBench.Partner)[0].Clip.Resolution?.Selected) == Id(second) &&
              Id(twins.History[0].Clip.Resolution?.Selected) == Id(first) && twins.Choices.ChoiceFor(CarryBench.Key(theirs)) == null,
            "chosen with its capture's actor, a partner's clip stays the partner's though you play the same file, which the clip alone names as yours [Task 12 phase 4, b]");

        // The Bones window's choice (BonePosing.ChooseSkeleton) passes the workspace's capture's actor, as the save's carry does.
        var sameFile = PartnerHeard(true);
        var shared = sameFile.Others.Of(CarryBench.Partner)[0].Clip;
        sameFile.Choose(shared, second, sameFile.Others.Of(CarryBench.Partner)[0].ActorId);
        sameFile.Saved(shared, "after", CarryBench.Partner);
        sameFile.History = sameFile.Others.Of(CarryBench.Partner);
        sameFile.Publish(CarryBench.Heard("after", actor: CarryBench.Partner));
        sameFile.Match(both);
        check(Id(sameFile.History[0].Clip.Resolution?.Selected) == Id(second),
            "you and the partner on the same file: the Bones window's choice and the save's carry go under the partner, so the saved file keeps it [Task 12 phase 4, b]");

        // Review F1: you emote, enter GPose (the GPose actor is another actor id; your overworld list, holding the clip, is kept), and
        // the window on the GPose actor chooses a skeleton; Live then plays the preview copy under the same capture, so the GPose actor's
        // list no longer holds the clip. The window's latest match (TimelineSession.LatestMatch) reads the match kept for the clip.
        const ulong gpose = 3;
        var live = new CarryBench();
        live.Publish(CarryBench.Heard("before"));
        live.Match(both);
        live.Others.Set(CarryBench.Actor, live.History.Select(c => c with { Playing = false }).ToImmutableArray());
        live.History = [];
        live.Publish(CarryBench.Heard("before", actor: gpose));
        live.Match(both);
        var posed = live.History[0];
        live.Choose(posed.Clip, second, posed.ActorId);
        live.Publish(CarryBench.Heard("preview", actor: gpose));
        live.Match(both);
        // LatestMatch asks for the match on its capture's actor; the clip alone would name your overworld actor.
        var overworld = AnimationObserver.OwnerOf(posed.Clip, gpose, live.History, Listed(live.Others));
        check(overworld == CarryBench.Actor && Id(live.Choices.Kept(posed.ActorId, posed.Clip)?.Selected) == Id(second),
            "while Live plays the preview copy, the GPose actor's window keeps the skeleton chosen there, not your overworld clip's match [Task 12 phase 4, F1]");

        var own = PartnerHeard(false);
        own.Choose(own.History[0].Clip, second, Owner(own, own.History[0].Clip));
        check(Id(own.History[0].Clip.Resolution?.Selected) == Id(second) && Id(own.Others.Of(CarryBench.Partner)[0].Clip.Resolution?.Selected) == Id(first),
            "a skeleton chosen on your own clip is yours, as before, and the partner's list keeps its match [Task 12 phase 4, b]");

        // The partner's clip, chosen and saved: the listener heard the saved file on the partner before the save's reload, which comes
        // while it follows you.
        var saving = new CarryBench();
        saving.Publish(CarryBench.Heard("before", actor: CarryBench.Partner));
        saving.Match(both);
        var savedClip = saving.History[0].Clip;
        saving.Choose(savedClip, second, CarryBench.Partner);
        saving.Publish(CarryBench.Heard("after", actor: CarryBench.Partner));
        saving.Match(both);
        saving.Others.Set(CarryBench.Partner, saving.History);
        saving.History = [];
        saving.Publish(CarryBench.Heard("mine"));
        saving.Saved(savedClip, "after", CarryBench.Partner);
        check(Id(saving.Others.Of(CarryBench.Partner)[0].Clip.Resolution?.Selected) == Id(second),
            "a save's reload in a partner's workspace gives the partner's capture of the saved file the choice at once [Task 12 phase 4, b]");

        // (c) A save of the loop to a new mod took its startup along unchanged: the journal holds both files, the startup at its old hash.
        AnimationEditJournal Wrote(string state, params (string Path, string Before, string After)[] files) => new()
        {
            Id = Guid.NewGuid(), State = state,
            Files = [.. files.Select(file => new AnimationFileChange(file.Path, "target.pap", "New mod", "root", "sample.pap", file.Before, file.After, "", ""))],
        };
        var halves = new CarryBench();
        halves.Publish(CarryBench.Heard("before", startupHash: "start"));
        halves.Match(both);
        var loop = halves.History[0];
        // The skeleton was chosen on the startup; the loop keeps its own match.
        halves.Choose(loop.Startup!, second);
        // The Timeline window's reload of the half it shows, as Apply reads it.
        AnimationTimelineSource Shown(bool startup, string hash, AnimationCapture? capture = null) => new(capture ?? loop, startup,
            startup ? (capture ?? loop).Startup! : (capture ?? loop).Clip,
            new AnimationResource(startup ? CarryBench.StartupPath : CarryBench.GamePath, "resolved.pap", hash), [], 0, [], null, null);
        var newMod = Wrote("Completed", (CarryBench.GamePath, "before", "after"), (CarryBench.StartupPath, "start", "start"));
        var other = SkeletonChoices.OtherHalfOnReload(true, true, false, false, Shown(false, "after"), newMod);
        check(other is { } found && found.Clip == loop.Startup && found.Hash == "start" &&
              SkeletonChoices.OtherHalfOnReload(true, true, false, false, Shown(true, "start-after"),
                  Wrote("Completed", (CarryBench.StartupPath, "start", "start-after"), (CarryBench.GamePath, "before", "before"))) is { } back &&
              back.Clip == loop.Clip && back.Hash == "before",
            "a save that wrote a loop and its startup reloads with the other half's file to carry to, from the loop or from the startup [Task 12 phase 4, c]");
        halves.Saved(loop.Clip, "after");
        if (other is { } half)
            halves.Saved(half.Clip, half.Hash);
        halves.Publish(CarryBench.Heard("after", startupHash: "start", mod: "New mod/"));
        halves.Match(both);
        check(Id(halves.History[0].Startup?.Resolution?.Selected) == Id(second) && Id(halves.History[0].Clip.Resolution?.Selected) == Id(first),
            "the startup a loop's save took into a new mod keeps the skeleton chosen on it once the game plays it; the loop keeps its own match [Task 12 phase 4, c]");
        // Review F2: only the half as it was captured carries (a companion is copied unchanged); a rebuilt or changed one doesn't, and of
        // several entries at its path the unchanged one is taken.
        var rebuiltHalf = Wrote("Completed", (CarryBench.GamePath, "before", "after"), (CarryBench.StartupPath, "start", "start-rebuilt"));
        var twoEntries = Wrote("Completed", (CarryBench.GamePath, "before", "after"), (CarryBench.StartupPath, "start", "start-rebuilt"),
            (CarryBench.StartupPath, "start", "start"));
        check(SkeletonChoices.OtherHalfOnReload(true, true, false, false, Shown(false, "after"), rebuiltHalf) == null &&
              SkeletonChoices.OtherHalfOnReload(true, true, false, false, Shown(false, "after"), twoEntries) is { Hash: "start" },
            "the other half carries only onto its file as captured: a rebuilt startup keeps its own match [Task 12 phase 4, F2]");
        var oneFile = loop with { Startup = loop.Startup! with { GamePath = CarryBench.GamePath, BindingIndex = 1 } };
        check(SkeletonChoices.OtherHalfOnReload(true, true, false, false, Shown(false, "after"), Wrote("Completed", (CarryBench.GamePath, "before", "after"))) == null &&
              SkeletonChoices.OtherHalfOnReload(true, true, false, false, Shown(false, "after"), Wrote("Undone", (CarryBench.GamePath, "before", "after"),
                  (CarryBench.StartupPath, "start", "start"))) == null &&
              SkeletonChoices.OtherHalfOnReload(true, true, true, false, Shown(false, "after"), newMod) == null &&
              SkeletonChoices.OtherHalfOnReload(true, true, false, true, Shown(false, "after"), newMod) == null &&
              SkeletonChoices.OtherHalfOnReload(false, true, false, false, Shown(false, "after"), newMod) == null &&
              SkeletonChoices.OtherHalfOnReload(true, false, false, false, Shown(false, "after"), newMod) == null &&
              SkeletonChoices.OtherHalfOnReload(true, true, false, false, Shown(false, "before"), newMod) == null &&
              SkeletonChoices.OtherHalfOnReload(true, true, false, false, Shown(false, "after", loop with { Startup = null }), newMod) == null &&
              SkeletonChoices.OtherHalfOnReload(true, true, false, false, Shown(false, "after", oneFile), newMod) == null &&
              SkeletonChoices.OtherHalfOnReload(true, true, false, false, Shown(false, "after"), null) == null,
            "a save that wrote the clip alone, an undone save, Edit again, an undo's, a fresh or another clip's read, a file not the save's, " +
            "a clip without a startup or with both in one file and no save carry no other half [Task 12 phase 4, c]");

        // (d) Undo last save reads the clip again with afterUndo false unless that brings back layers (SaveFooter's undo poll): the carry
        // gate reads the save's journal, Undone once the undo ran; a refused undo leaves the file the save's, whose carry stands already.
        var undo = new CarryBench();
        undo.Publish(CarryBench.Heard("before"));
        undo.Match(both);
        var opened = undo.History[0].Clip;
        undo.Choose(opened, second);
        undo.Saved(opened, "after");
        undo.Publish(CarryBench.Heard("after"));
        undo.Match(both);
        var savedJournal = Wrote("Completed", (CarryBench.GamePath, "before", "after"));
        var undone = Wrote("Undone", (CarryBench.GamePath, "before", "after"));
        bool UndoCarries(AnimationEditJournal journal, string hash) =>
            SkeletonChoices.CarriesOnReload(true, true, false, false, false, false, null, null, false, null, null, journal, CarryBench.GamePath, hash);
        var refused = UndoCarries(savedJournal, "after");
        if (refused)
            undo.Saved(opened, "after");
        undo.Publish(CarryBench.Heard("after"));
        undo.Match(both);
        check(!UndoCarries(undone, "before") && !UndoCarries(undone, "after") && refused &&
              Id(undo.Shown("after")) == Id(second) && undo.Choices.ChoiceFor(undo.KeyOf("after")) == Id(second),
            "an undo's reload without layers coming back starts no carry, its save undone; a refused undo's carries the save's own again, which changes nothing [Task 12 phase 4, d]");
    }

    // The listener as the Timeline window reads it: the recent captures of one clip, published and matched through SkeletonChoices in
    // the order AnimationObserver's PublishAsync, ResolveClip and MatchAsync go.
    private sealed class CarryBench
    {
        public const string CaptureId = "loop";
        public const string GamePath = "chara/human/c0101/animation/a0001/bt_common/emote/sample.pap";
        public const string StartupPath = "chara/human/c0101/animation/a0001/bt_common/emote/sample_start.pap";
        // You, whom the listener follows, and a partner it followed before.
        public const ulong Actor = 1, Partner = 2;
        private static readonly Guid Collection = Guid.NewGuid();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, SkeletonResolution Result)> resolutions = new();
        public readonly SkeletonChoices Choices;
        public ImmutableArray<AnimationCapture> History = [];
        // The other actors' lists, as the listener keeps them while it follows you.
        public readonly CaptureHistories Others = new();

        public CarryBench() => Choices = new(resolutions, new(), Key);

        // A choice key's own parts, but the skeleton revision.
        public static string Key(ulong actor, AnimationClip clip) => $"{actor}:{clip.SourceContext}:{clip.GamePath}:{clip.BindingIndex}:{clip.BindingFingerprint}";

        // Your own clip's key.
        public static string Key(AnimationClip clip) => Key(Actor, clip);

        // The capture id the listener gives the clip on that actor.
        public static string IdOf(ulong actor) => actor == Actor ? CaptureId : $"{actor}:{CaptureId}";

        public static AnimationResource File(string hash, string gamePath = GamePath) => new(gamePath, $"resolved-{hash}.pap", hash);

        // The clip as the listener hears it playing on that actor from the file with that hash, with its startup from the one with
        // startupHash, both resolved in that mod folder.
        public static AnimationCapture Heard(string hash, Guid? collection = null, string? startupHash = null, ulong actor = Actor, string mod = "")
        {
            var heardIn = collection ?? Collection;
            var clip = new AnimationClip(GamePath, "sample", 0, 0, 7, "chara/human/c0101/skeleton/base/b0001/skl_c0101b0001.sklb", "rig",
                Resolution: new(SkeletonResolutionState.Searching, []), BindingFingerprint: "motion",
                SourceContext: $"{heardIn}:{hash}:{mod}resolved-{hash}.pap:mapping:c0101");
            var startup = startupHash == null ? null
                : clip with { GamePath = StartupPath, SourceContext = $"{heardIn}:{startupHash}:{mod}resolved-{startupHash}.pap:mapping:c0101" };
            return new(IdOf(actor), actor, 1, heardIn, "Test", "Sample", clip, startup, [GamePath],
                startupHash == null ? [File(hash)] : [File(hash), File(startupHash, StartupPath)], DateTime.UtcNow, true);
        }

        public string KeyOf(string hash)
        {
            var heard = History.First(c => c.Sources.Any(s => s.Hash == hash));
            return Key(heard.ActorId, heard.Clip);
        }

        // What the window's LatestMatch takes: the capture's match once its sources hold the file the window read.
        public SkeletonCandidate? Shown(string hash) =>
            History.FirstOrDefault(c => c.Id == CaptureId && c.Sources.Any(s => s.GamePath == GamePath && s.Hash == hash))?.Clip.Resolution?.Selected;

        public void Publish(AnimationCapture heard)
        {
            if (Choices.Carrying)
                Choices.Hear([heard]);
            History = AnimationObserver.MergeHistory([heard with { Clip = heard.Clip with { Resolution = Choices.Kept(heard.ActorId, heard.Clip) ?? heard.Clip.Resolution } }], History);
        }

        // The newest capture's clip and startup matched as the skeleton index would (the choice when its candidates hold it, else the
        // file's own match), with `meanwhile` landing after the clip's match read the choices and before its result is written.
        public void Match(SkeletonResolution found, Action? meanwhile = null)
        {
            var capture = History[0];
            SkeletonResolution Ranked(AnimationClip clip) =>
                Choices.ChoiceFor(Key(capture.ActorId, clip)) is { } preferred && SkeletonChoices.WithChoice(found, preferred) is { } chosen ? chosen : found;
            var key = Key(capture.ActorId, capture.Clip);
            var result = Choices.Resolved(key, Ranked(capture.Clip));
            if (meanwhile != null)
            {
                meanwhile();
                resolutions[key] = (DateTime.UtcNow, result);
            }
            var resolved = capture.Clip with { Resolution = result };
            var startup = capture.Startup is { } opening ? opening with { Resolution = Choices.Resolved(Key(capture.ActorId, opening), Ranked(opening)) } : null;
            History = History.Select(c => c.Id == capture.Id && Key(c.ActorId, c.Clip) == key
                ? c with { Clip = Choices.Latest(capture.ActorId, resolved), Startup = startup == null ? null : Choices.Latest(capture.ActorId, startup) }
                : c).ToImmutableArray();
        }

        // As the listener's ChooseSkeleton and CarryChoice: into the followed list and the others'.
        public void Choose(AnimationClip clip, SkeletonCandidate candidate, ulong actor = Actor) =>
            History = AnimationObserver.PatchLists(History, Others, Choices.Choose(actor, clip, candidate).Patch);

        public void Saved(AnimationClip clip, string hash, ulong actor = Actor) =>
            History = AnimationObserver.PatchLists(History, Others, Choices.Register(actor, IdOf(actor), Collection, clip, hash));
    }
}
