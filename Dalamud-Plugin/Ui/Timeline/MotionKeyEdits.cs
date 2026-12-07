using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The Motion keys layer's own edits: retiming, deleting and adding keys and key poses, the keys posing adds, and copy and paste.
/// Each takes the document and the layer's plan before the edit (<see cref="MotionKeyPlans.Resolve"/>) and returns a new
/// document, or the same one, with an error when refused. Keys never change order and the ends never move. No ImGui or
/// Dalamud dependencies.
/// </summary>
internal static class MotionKeyEdits
{
    /// <summary>How far, in frames, a change's source may be from a key's and still be that key's, as the plan matches them.</summary>
    private const float Reach = 2;

    internal const string TooMany = "This layer has too many key changes.";

    private static readonly BoneTransform Unchanged = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    /// <summary>
    /// Moves each picked key pose and bone key to <paramref name="to"/> of its frame (drags, nudges and Scale timing), stopped one
    /// frame short of the unpicked keys either side: key poses by the key poses, a bone key by that bone's keys. The values go with
    /// their keys, and a key pose's drag takes the keys inside the spans either side with the stretch (bone keys the user moved
    /// or added by the stretch of their frames, rounded; two of a bone's own keys landing on one frame merge into the later source's,
    /// change and value). Unchanged, without
    /// an error, when nothing can move. <paramref name="landed"/> is where the picks end up.
    /// </summary>
    public static TimelineDocument Retime(TimelineDocument doc, string layer, MotionKeyPlan plan, IReadOnlyCollection<KeyPick> picks, Func<int, int> to,
        out ImmutableArray<KeyPick> landed, out string? error)
    {
        error = null;
        landed = [];
        if (Find(doc, layer) is not (var index, var keysLayer, var timing))
            return doc;
        var (posePicks, bonePicks) = Valid(plan, picks);
        landed = Ordered(posePicks.Select(frame => new KeyPick(frame)).Concat(bonePicks));
        if (landed.IsEmpty)
            return doc;

        // 1. The key poses.
        var poses = plan.Poses;
        var oldPoses = poses.Select(pose => pose.Frame).ToArray();
        var poseFrames = (int[])oldPoses.Clone();
        Clamp(poseFrames, [.. oldPoses.Select(posePicks.Contains)], at => to(oldPoses[at]));
        ImmutableArray<(int Old, int New)> stretch = [.. oldPoses.Select((frame, at) => (frame, poseFrames[at]))];
        int Stretched(int frame) => MotionKeyPlans.Round(MotionKeyPlans.Through(stretch, static p => p.Old, static p => p.New, frame));
        ImmutableArray<PlannedPose> newPoses = [.. poses.Select((pose, at) => pose with { Frame = poseFrames[at] })];
        var posesMoved = !poseFrames.SequenceEqual(oldPoses);

        // Where a bone's key goes with the key poses: a key pose's with it, a key the user moved or added by the stretch of its frame,
        // a found key where its source now plays (as the plan places it), a key its value made by the stretch. A pinned key is a found
        // key: key poses moved either side of it drop its pin; otherwise it stays.
        var given = timing.Moves.Where(move => move.Change != MotionKeyChange.Pinned || !Shifts(poses, newPoses, move.Source)).ToList();
        int Follow(string bone, PlannedKey key)
        {
            if (key.Pose && Array.IndexOf(oldPoses, key.Frame) is var pose and >= 0)
                return poseFrames[pose];
            if (Entry(given, bone, key.Source) is var entry and >= 0)
                return Stretched(given[entry].Frame);
            if (Pin(given, bone, key.Source) >= 0)
                return key.Frame;
            return key.Found
                ? Math.Clamp(MotionKeyPlans.Round(MotionKeyPlans.Through(newPoses, static p => p.Source, static p => p.Frame, key.Source)), 0, plan.Length)
                : Stretched(key.Frame);
        }

        // 2. The bone keys, each bone's between its own keys where the key poses left them.
        var boneFrames = new Dictionary<(string Bone, int Frame), int>();
        var boneMoves = new List<(string Bone, float Source, int Frame, MotionKeyChange Change)>();
        foreach (var group in bonePicks.GroupBy(pick => pick.Bone!, StringComparer.Ordinal))
        {
            var keys = plan.Of(group.Key);
            var followed = keys.Select(key => Follow(group.Key, key)).ToArray();
            var frames = (int[])followed.Clone();
            Clamp(frames, [.. keys.Select(key => group.Any(pick => pick.Frame == key.Frame))], at => to(keys[at].Frame));
            for (var at = 0; at < keys.Length; at++)
                if (group.Any(pick => pick.Frame == keys[at].Frame))
                {
                    boneFrames[(group.Key, keys[at].Frame)] = frames[at];
                    // A key the plan matches a move to (a key pose's or a found one) is moved; one its value alone made isn't there
                    // when the plan matches moves, so a move would take a neighbour within reach: it is added at its new frame instead.
                    if (frames[at] != followed[at])
                        boneMoves.Add((group.Key, keys[at].Source, frames[at],
                            keys[at].Pose || keys[at].Found ? MotionKeyChange.Moved : MotionKeyChange.Added));
                }
        }
        if (!posesMoved && boneMoves.Count == 0)
            return doc;

        // 3. The changes: bone keys the user moved or added follow the stretch, then the picks' own.
        var moves = given.ToList();
        if (posesMoved)
            for (var at = 0; at < moves.Count; at++)
                if (moves[at] is { Bone: not null, Change: MotionKeyChange.Moved or MotionKeyChange.Added } move)
                    moves[at] = move with { Frame = Stretched(move.Frame) };
        for (var at = 0; at < poses.Length; at++)
            if (poseFrames[at] != oldPoses[at])
                Put(moves, null, poses[at].Source, poseFrames[at]);
        foreach (var (bone, source, frame, change) in boneMoves)
            Put(moves, bone, source, frame, change);
        // A bone's own key stretched onto a key pose's frame (an end's too) where the bone has its key from that pose merges into it,
        // which keeps its value; the bone's key from that very pose, moved off it, rejoins it instead. Two of a bone's own keys stretched
        // onto one frame merge, the later source's change and value staying. The key that goes takes its value along; a moved one is
        // deleted at its source, or the key it moved would come back where it was found.
        int PoseOn(int frame) => Array.IndexOf(poseFrames, frame);
        // A key pose's key of the bone: one in the plan, or one that rejoins it in this edit.
        var rejoined = new HashSet<(string Bone, int Pose)>();
        bool PoseKey(string bone, int pose) => rejoined.Contains((bone, pose)) || plan.Of(bone).Any(key => key.Pose && key.Frame == oldPoses[pose]);
        var merged = new HashSet<(string Bone, int Frame)>();
        if (posesMoved)
        {
            var dropped = new HashSet<int>();
            bool Lands(MotionKeyMove move, int at, out int pose) =>
                (pose = PoseOn(move.Frame)) >= 0 && (move.Frame != given[at].Frame || poseFrames[pose] != oldPoses[pose]);
            // A moved key from a key pose stretched back onto it rejoins it first, so the bone's other keys landing there merge into it.
            for (var at = 0; at < given.Count; at++)
                if (moves[at] is { Bone: not null, Change: MotionKeyChange.Moved } move && Lands(move, at, out var pose) && move.Source == poses[pose].Source)
                {
                    dropped.Add(at);
                    rejoined.Add((move.Bone!, pose));
                }
            void MergeAway(MotionKeyMove move, int at)
            {
                if (move.Change == MotionKeyChange.Moved)
                    moves[at] = new MotionKeyMove(move.Bone, move.Source, 0, MotionKeyChange.Deleted);
                else
                    dropped.Add(at);
                foreach (var key in plan.Of(move.Bone!).Where(key => key.Source == move.Source))
                    merged.Add((move.Bone!, key.Frame));
            }
            for (var at = 0; at < given.Count; at++)
                if (!dropped.Contains(at) && moves[at] is { Bone: not null, Change: not MotionKeyChange.Deleted } move && Lands(move, at, out var pose) &&
                    PoseKey(move.Bone!, pose))
                    MergeAway(move, at);
            foreach (var group in moves.Select((move, at) => (Move: move, At: at))
                         .Where(m => m.Move is { Bone: not null, Change: not MotionKeyChange.Deleted } && !dropped.Contains(m.At))
                         .GroupBy(m => (m.Move.Bone!, m.Move.Frame)).Where(group => group.Count() > 1).ToArray())
                foreach (var (move, at) in group.OrderByDescending(m => m.Move.Source).Skip(1))
                    MergeAway(move, at);
            moves = [.. moves.Where((_, at) => !dropped.Contains(at))];
        }
        if (moves.Count > MotionKeyTiming.MaxMoves)
        {
            error = TooMany;
            return doc;
        }

        // 4. The values go with their keys. The ends keep their own values: one squeezed onto an end goes (only posing an end changes it).
        // A key placed onto a key pose's frame where the bone has its key from that pose merged into it: that key keeps its value.
        int? ValueFrame(string bone, int frame)
        {
            if (merged.Contains((bone, frame)))
                return null;
            var key = plan.KeyAt(bone, frame);
            var at = boneFrames.TryGetValue((bone, frame), out var picked) ? picked : key is { } found ? Follow(bone, found) : Stretched(frame);
            if (at != frame && (at == 0 || at == plan.Length))
                return null;
            return key is not { Pose: true } && PoseOn(at) is var pose and >= 0 && (at != frame || poseFrames[pose] != oldPoses[pose]) && PoseKey(bone, pose) &&
                   key?.Source != poses[pose].Source ? null : at;
        }
        var next = With(doc, index, keysLayer, moves, Moved(keysLayer.Keys, ValueFrame));

        // Where the picks landed, as the new plan has them.
        var resolved = Resolved(plan, next, index);
        landed = Ordered(landed.Select(pick =>
        {
            int? now;
            int planned;
            if (pick.Bone == null)
            {
                var at = Array.IndexOf(oldPoses, pick.Frame);
                (now, planned) = (resolved?.Poses.Where(p => p.Source == poses[at].Source).Select(p => (int?)p.Frame).FirstOrDefault(), poseFrames[at]);
            }
            else
            {
                var source = plan.KeyAt(pick.Bone, pick.Frame)!.Value.Source;
                (now, planned) = (resolved?.Of(pick.Bone).Where(k => k.Source == source).Select(k => (int?)k.Frame).FirstOrDefault(), boneFrames[(pick.Bone, pick.Frame)]);
            }
            return pick with { Frame = now ?? planned };
        }));
        return next;
    }

    /// <summary>
    /// Deletes the picked key poses and bone keys with their values. A key the user added goes, a found or moved one is deleted at
    /// its source, and a key its value alone made just loses the value; a found key a deleted one took the place of is deleted too.
    /// Refused for the first and last key poses (on a loop one key).
    /// </summary>
    public static TimelineDocument Delete(TimelineDocument doc, string layer, MotionKeyPlan plan, IReadOnlyCollection<KeyPick> picks, out string? error)
    {
        error = null;
        if (Find(doc, layer) is not (var index, var keysLayer, var timing))
            return doc;
        var (posePicks, bonePicks) = Valid(plan, picks);
        if (posePicks.Count == 0 && bonePicks.Count == 0)
            return doc;
        if (posePicks.Concat(bonePicks.Select(pick => pick.Frame)).Any(frame => frame == 0 || frame == plan.Length))
        {
            error = "The first and last key poses can't be deleted.";
            return doc;
        }
        var moves = timing.Moves.ToList();
        // Key poses that go move the found keys around them, the pinned ones too: their pins go.
        if (posePicks.Count > 0)
        {
            ImmutableArray<PlannedPose> left = [.. plan.Poses.Where(pose => !posePicks.Contains(pose.Frame))];
            moves.RemoveAll(move => move.Change == MotionKeyChange.Pinned && Shifts(plan.Poses, left, move.Source));
        }
        var next = doc;
        var gone = new List<(string? Bone, float Source)>();
        foreach (var frame in posePicks.Order())
        {
            var source = plan.PoseAt(frame)!.Value.Source;
            Drop(moves, null, source);
            gone.Add((null, source));
            next = MotionEdits.DeleteKey(next, layer, frame);
        }
        // A bone key the user didn't change is found or made by its value: once the value is gone, the new plan tells which.
        var unchanged = new HashSet<(string Bone, float Source)>();
        foreach (var pick in bonePicks)
        {
            var source = plan.KeyAt(pick.Bone!, pick.Frame)!.Value.Source;
            if (Entry(moves, pick.Bone, source) >= 0 || Pin(moves, pick.Bone!, source) >= 0)
                Drop(moves, pick.Bone, source);
            else
                unchanged.Add((pick.Bone!, source));
            gone.Add((pick.Bone, source));
            next = MotionEdits.SetKey(next, layer, pick.Frame, pick.Bone!, null);
        }
        // Once they are gone, the new plan shows what is still there: an unchanged bone key that was found, and the found keys and key
        // poses a deleted key stood in for (it took their place), which come back. Those are deleted too, so the keys shown are gone.
        var resolved = Resolved(plan, With(next, index, MotionEdits.Find(next, layer)!, moves, null), index);
        void Remove(string? bone, float source)
        {
            if (!moves.Any(move => move.Bone == bone && move.Source == source && move.Change == MotionKeyChange.Deleted))
                moves.Add(new MotionKeyMove(bone, source, 0, MotionKeyChange.Deleted));
        }
        // Still there or back: within reach of the deleted key's source and none of the other keys there were.
        static bool Back(float source, float at, IEnumerable<float> others) => MathF.Abs(at - source) <= Reach && others.All(other => other != at);
        if (resolved == null)
            foreach (var (bone, source) in unchanged)
                Remove(bone, source);
        else
            foreach (var (bone, source) in gone)
            {
                if (bone != null)
                {
                    var others = plan.Of(bone).Where(k => k.Source != source).Select(k => k.Source).ToArray();
                    foreach (var key in resolved.Of(bone))
                        if (Back(source, key.Source, others))
                            Remove(bone, key.Source);
                    continue;
                }
                var otherPoses = plan.Poses.Where(p => p.Source != source).Select(p => p.Source).ToArray();
                foreach (var pose in resolved.Poses)
                    if (pose.Frame > 0 && pose.Frame < plan.Length && Back(source, pose.Source, otherPoses))
                        Remove(null, pose.Source);
                foreach (var other in resolved.Bones)
                {
                    var others = plan.Of(other).Where(k => !(k.Pose && k.Source == source)).Select(k => k.Source).ToArray();
                    foreach (var key in resolved.Of(other))
                        if (!key.Pose && Back(source, key.Source, others))
                            Remove(other, key.Source);
                }
            }
        if (moves.Count > MotionKeyTiming.MaxMoves)
        {
            error = TooMany;
            return doc;
        }
        next = With(next, index, MotionEdits.Find(next, layer)!, moves, null);
        // A deleted key pose changes where the found keys around it play: their values go with them. The plan they go by is worked out
        // without those values, which at their old frames would make keys of their own. A value whose found key lands on a key pose's
        // key or a key with its own value merged into that key, which keeps its value.
        if (posePicks.Count > 0 && plan.Markers is { } markers)
        {
            var kept = next.Motion[index];
            PlannedKey? Follower(string bone, int frame) =>
                plan.KeyAt(bone, frame) is { Found: true } key && Entry(moves, bone, key.Source) < 0 ? key : null;
            var after = MotionKeyPlans.Resolve(markers, kept.Timing!, Moved(kept.Keys, (bone, frame) => Follower(bone, frame) == null ? frame : null));
            int? FrameOf(string bone, int frame)
            {
                if (Follower(bone, frame) is not { } key)
                    return frame;
                var keys = after.Of(bone);
                foreach (var now in keys)
                    if (now.Source == key.Source)
                        return now.Frame;
                var mapped = Math.Clamp(MotionKeyPlans.Round(MotionKeyPlans.Through(after.Poses, static p => p.Source, static p => p.Frame, key.Source)), 0, plan.Length);
                return keys.Any(k => k.Frame == mapped && (k.Pose || !k.Found)) ? null : mapped;
            }
            next = With(next, index, kept, moves, Moved(kept.Keys, FrameOf));
        }
        return next;
    }

    /// <summary>
    /// Adds a key pose at <paramref name="frame"/>, at the source the key poses play there and with each bone's eased value change
    /// there, so nothing changes at that frame: a key for every bone, bones deleted next to it keyed again. Refused where a key pose
    /// already is.
    /// </summary>
    public static TimelineDocument AddKeyPose(TimelineDocument doc, string layer, MotionKeyPlan plan, int frame, out string? error)
    {
        error = null;
        if (Find(doc, layer) is not (var index, var keysLayer, var timing))
            return doc;
        if (plan.PoseAt(frame) != null)
        {
            error = "There's already a key pose here.";
            return doc;
        }
        if (frame <= 0 || frame >= plan.Length)
        {
            error = "Add key poses inside the clip.";
            return doc;
        }
        var moves = timing.Moves.ToList();
        AddPose(moves, plan, frame);
        if (moves.Count > MotionKeyTiming.MaxMoves)
        {
            error = TooMany;
            return doc;
        }
        var next = With(doc, index, keysLayer, moves, null);
        if (Resolved(plan, next, index) is { } resolved)
        {
            // One within reach of a found key pose would take its place.
            if (LostPose(plan, resolved))
            {
                error = "Too close to a key pose.";
                return doc;
            }
            if (resolved.PoseAt(frame) == null)
            {
                error = "No room for a key pose here.";
                return doc;
            }
        }
        foreach (var (bone, value) in EasedAt(MotionKeyPlans.AsOffset(keysLayer, plan), frame))
            next = MotionEdits.SetKey(next, layer, frame, bone, value);
        return next;
    }

    /// <summary>
    /// The posing hook: <paramref name="after"/> once posing changed the Motion keys layer's values in <paramref name="before"/>
    /// (<paramref name="plan"/> its plan). A value where its bone has no key adds a key there, at the source the bone plays; a bone
    /// whose values changed gets no change at its other keys that have none, so its change eases back by its keys either side.
    /// On a loop a change at the first frame goes to the last and the other way round. <paramref name="after"/> itself for another
    /// layer's edit or when there is nothing to add; <paramref name="before"/> with an <paramref name="error"/> when the layer has no
    /// room for another key change, so the posing step is refused.
    /// </summary>
    public static TimelineDocument Keyed(TimelineDocument before, TimelineDocument after, MotionKeyPlan plan, out string? error) =>
        Keyed(before, after, plan, [], out error);

    private static TimelineDocument Keyed(TimelineDocument before, TimelineDocument after, MotionKeyPlan plan, IReadOnlyCollection<int> newPoses, out string? error)
    {
        error = null;
        if (MotionEdits.MotionKeysLayer(after) is not { } layer || MotionEdits.Find(before, layer.Key) is not { } old || old.Keys == layer.Keys)
            return after;
        var (was, now) = (Values(old), Values(layer));
        var changed = new HashSet<(string Bone, int Frame)>();
        foreach (var at in was.Keys.Concat(now.Keys))
            if (!SameValue(was, now, at))
                changed.Add(at);
        if (changed.Count == 0)
            return after;
        var key = layer.Key;
        var doc = after;
        var bones = changed.Select(at => at.Bone).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        // On a loop the first and last frames are one key.
        if (plan.Loops && plan.Length > 0)
            foreach (var bone in bones)
            {
                var (first, last) = (changed.Contains((bone, 0)), changed.Contains((bone, plan.Length)));
                if (first == last)
                    continue;
                var (from, to) = first ? (0, plan.Length) : (plan.Length, 0);
                doc = MotionEdits.SetKey(doc, key, to, bone, now.TryGetValue((bone, from), out var value) ? value : null);
            }

        var moves = layer.Timing!.Moves.ToList();
        // A pinned key posed back to no change is a found key again.
        var unpinned = false;
        foreach (var (bone, frame) in changed)
            if (!(now.TryGetValue((bone, frame), out var held) && !MotionKeyPlans.IsIdentity(held)) && plan.KeyAt(bone, frame) is { } pinned &&
                Pin(moves, bone, pinned.Source) is var pin and >= 0)
            {
                moves.RemoveAt(pin);
                unpinned = true;
            }
        var count = moves.Count;
        foreach (var (bone, frame) in changed.OrderBy(at => at.Frame).ThenBy(at => at.Bone, StringComparer.Ordinal))
            if (frame > 0 && frame < plan.Length && !newPoses.Contains(frame) && plan.KeyAt(bone, frame) == null &&
                now.TryGetValue((bone, frame), out var value) && !MotionKeyPlans.IsIdentity(value) &&
                !moves.Any(move => move.Bone == bone && move.Frame == frame && move.Change == MotionKeyChange.Added))
            {
                if (moves.Count >= MotionKeyTiming.MaxMoves)
                {
                    error = TooMany;
                    return before;
                }
                moves.Add(new MotionKeyMove(bone, plan.SourceAt(bone, frame), frame, MotionKeyChange.Added));
            }

        // No change at the changed bones' other keys; a bone without keys gets its keys at the key poses.
        foreach (var bone in bones)
        {
            var keys = plan.Of(bone) is { IsEmpty: false } own ? own.Select(k => k.Frame) : plan.Poses.Select(p => p.Frame);
            foreach (var frame in keys.Concat(newPoses))
                if (!Has(MotionEdits.Find(doc, key)!, frame, bone))
                    doc = MotionEdits.SetKey(doc, key, frame, bone, Unchanged);
        }
        if (unpinned || moves.Count != count)
        {
            var index = MotionEdits.IndexOf(doc, key);
            doc = With(doc, index, doc.Motion[index], moves, null);
        }
        return doc;
    }

    /// <summary>
    /// The picked keys' value changes, frames counted from the first: a key pose with every bone keyed there, no change for the
    /// bones it doesn't change, and its ease; a bone key alone. Key poses only paste as key poses. Null when nothing is picked.
    /// </summary>
    public static KeyCopy? Copy(TimelineDocument doc, string layer, MotionKeyPlan plan, IReadOnlyCollection<KeyPick> picks)
    {
        if (Find(doc, layer) is not (_, var keysLayer, _))
            return null;
        var (posePicks, bonePicks) = Valid(plan, picks);
        var frames = posePicks.Concat(bonePicks.Select(pick => pick.Frame)).Distinct().Order().ToArray();
        if (frames.Length == 0)
            return null;
        var keys = ImmutableArray.CreateBuilder<MotionKey>(frames.Length);
        foreach (var frame in frames)
        {
            var own = MotionEdits.KeyIndex(keysLayer, frame) is var at and >= 0 ? keysLayer.Keys[at] : null;
            var pose = posePicks.Contains(frame);
            var bones = pose ? plan.Bones.Where(bone => plan.KeyAt(bone, frame) != null) : bonePicks.Where(pick => pick.Frame == frame).Select(pick => pick.Bone!);
            var values = bones.ToImmutableDictionary(bone => bone, bone => own != null && own.Bones.TryGetValue(bone, out var value) ? value : Unchanged, StringComparer.Ordinal);
            keys.Add(pose ? new MotionKey(frame - frames[0], values, Ease: own?.Ease, Curve: own?.Curve) : new MotionKey(frame - frames[0], values));
        }
        return new KeyCopy(MotionLayerKind.Offset, keys.MoveToImmutable(), bonePicks.Count == 0);
    }

    /// <summary>
    /// Pastes <paramref name="copy"/> from <paramref name="frame"/> on, as value changes: copied key poses add key poses there
    /// (<see cref="AddKeyPose"/>), copied bone keys add keys as posing does (<see cref="Keyed"/>); a key already there takes the
    /// values. <paramref name="landed"/> picks what was pasted. Refused for keys from a layer that holds no changes, or when none
    /// lands on the clip.
    /// </summary>
    public static TimelineDocument Paste(TimelineDocument doc, string layer, MotionKeyPlan plan, int frame, KeyCopy copy,
        out ImmutableArray<KeyPick> landed, out string? error)
    {
        landed = [];
        error = null;
        if (Find(doc, layer) is not (var index, var keysLayer, var timing))
            return doc;
        if (copy.Kind != MotionLayerKind.Offset)
        {
            error = "Only offset keys can be pasted here.";
            return doc;
        }
        var moves = timing.Moves.ToList();
        var next = doc;
        var poses = new List<int>();
        var picks = new List<KeyPick>();
        // A key pose the paste adds first takes the eased change there, as an added one does; the copied values go on top. A bone key
        // the paste adds holds the copied value.
        var offset = MotionKeyPlans.AsOffset(keysLayer, plan);
        foreach (var item in copy.Keys)
        {
            var at = frame + item.Frame;
            if (at < 0 || at > plan.Length || item.Bones.IsEmpty)
                continue;
            var started = MotionEdits.KeyIndex(MotionEdits.Find(next, layer)!, at) < 0;
            if (copy.KeyPoses)
            {
                if (plan.PoseAt(at) == null)
                {
                    AddPose(moves, plan, at);
                    poses.Add(at);
                    foreach (var (bone, value) in EasedAt(offset, at))
                        next = MotionEdits.SetKey(next, layer, at, bone, value);
                }
                picks.Add(new KeyPick(at));
            }
            foreach (var (bone, value) in item.Bones.OrderBy(bone => bone.Key, StringComparer.Ordinal))
            {
                next = MotionEdits.SetKey(next, layer, at, bone, value);
                if (!copy.KeyPoses)
                    picks.Add(new KeyPick(at, bone));
            }
            if (started && item.Ease is { } ease)
                next = MotionEdits.SetEase(next, layer, at, ease, item.Curve);
        }
        if (picks.Count == 0)
        {
            error = "The keys would land outside the clip.";
            return doc;
        }
        if (moves.Count > MotionKeyTiming.MaxMoves)
        {
            error = TooMany;
            return doc;
        }
        next = Keyed(doc, With(next, index, MotionEdits.Find(next, layer)!, moves, null), plan, poses, out error);
        if (error != null)
            return doc;
        var resolved = Resolved(plan, next, index);
        // A key pose pasted within reach of a found one would take its place.
        if (resolved != null && LostPose(plan, resolved))
        {
            error = "Too close to a key pose.";
            return doc;
        }
        landed =Ordered(picks.Where(pick => resolved == null || (pick.Bone == null ? resolved.PoseAt(pick.Frame) != null : resolved.KeyAt(pick.Bone, pick.Frame) != null)));
        return next;
    }

    /// <summary>
    /// <paramref name="timing"/> once frames are removed, added or stretched (cuts, repeats, a scaled length): each change's source
    /// and frame through <paramref name="map"/> (a fractional source between its frames' new places), a delete's frame as it is, and
    /// the changes whose source frame is <paramref name="removed"/> gone. The same instance when nothing changes.
    /// </summary>
    public static MotionKeyTiming Moved(MotionKeyTiming timing, Func<int, int> map, Func<int, bool> removed)
    {
        var moves = ImmutableArray.CreateBuilder<MotionKeyMove>(timing.Moves.Length);
        var changed = false;
        foreach (var move in timing.Moves)
        {
            var floor = (int)MathF.Floor(move.Source);
            if (removed(floor))
            {
                changed = true;
                continue;
            }
            var source = Through(map, move.Source);
            var frame = move.Change == MotionKeyChange.Deleted ? move.Frame : map(move.Frame);
            var next = source == move.Source && frame == move.Frame ? move : move with { Source = source, Frame = frame };
            changed |= !ReferenceEquals(next, move);
            moves.Add(next);
        }
        return changed ? timing with { Moves = moves.ToImmutable() } : timing;
    }

    /// <summary>
    /// <paramref name="timing"/> once frames of the motion the layer plays are cut out or come in: each change's source through
    /// <paramref name="map"/>, its frame moved as far as its source and then placed by <paramref name="place"/> (its old frame, the frame
    /// it moved to: where it lands, kept inside the clip), a delete's frame as it is, and the changes whose source frame is
    /// <paramref name="removed"/> gone. The same instance when nothing changes.
    /// </summary>
    public static MotionKeyTiming Shifted(MotionKeyTiming timing, Func<float, float> map, Func<int, bool> removed, Func<int, int, int> place)
    {
        var moves = ImmutableArray.CreateBuilder<MotionKeyMove>(timing.Moves.Length);
        var changed = false;
        foreach (var move in timing.Moves)
        {
            if (removed((int)MathF.Floor(move.Source)))
            {
                changed = true;
                continue;
            }
            var source = map(move.Source);
            var frame = move.Change == MotionKeyChange.Deleted ? move.Frame : place(move.Frame, move.Frame + MotionKeyPlans.Round(source - move.Source));
            var next = source == move.Source && frame == move.Frame ? move : move with { Source = source, Frame = frame };
            changed |= !ReferenceEquals(next, move);
            moves.Add(next);
        }
        return changed ? timing with { Moves = moves.ToImmutable() } : timing;
    }

    /// <summary><paramref name="frame"/> kept off the ends of a clip <paramref name="length"/> frames long: frames 1 to <paramref name="length"/> - 1.</summary>
    public static int Inside(int frame, int length) => Math.Clamp(frame, 1, Math.Max(1, length - 1));

    /// <summary>
    /// <paramref name="layer"/>, the Motion keys layer, with each found key that holds a value (a change, not the no change posing writes
    /// at a bone's other keys) and no change of its own pinned where it plays: a move to its own frame, so the value and its key go
    /// together through a cut or a retime, rather than the key going where its marker is found again. The same layer when there is none
    /// to pin; null with <paramref name="error"/> when the pins would pass <see cref="MotionKeyTiming.MaxMoves"/>.
    /// </summary>
    public static MotionLayer? Pinned(MotionLayer layer, MotionKeyPlan plan, out string? error)
    {
        error = null;
        var timing = layer.Timing!;
        var moves = timing.Moves.ToList();
        foreach (var item in layer.Keys)
            foreach (var (bone, value) in item.Bones.OrderBy(bone => bone.Key, StringComparer.Ordinal))
                if (!MotionKeyPlans.IsIdentity(value) && plan.KeyAt(bone, item.Frame) is { Found: true } key && Entry(moves, bone, key.Source) < 0 &&
                    Pin(moves, bone, key.Source) < 0)
                    moves.Add(new MotionKeyMove(bone, key.Source, key.Frame, MotionKeyChange.Pinned));
        if (moves.Count == timing.Moves.Length)
            return layer;
        if (moves.Count > MotionKeyTiming.MaxMoves)
        {
            error = TooMany;
            return null;
        }
        return layer with { Timing = timing with { Moves = [.. moves] } };
    }

    /// <summary><paramref name="source"/> through <paramref name="map"/>: a whole frame's own place, a fraction between its frames' new places.</summary>
    public static float Through(Func<int, int> map, float source)
    {
        var floor = (int)MathF.Floor(source);
        return source == floor ? map(floor) : map(floor) + (source - floor) * (map(floor + 1) - map(floor));
    }

    /// <summary>The Motion keys layer <paramref name="layer"/>, where it is and its timing; null for another layer or none.</summary>
    private static (int Index, MotionLayer Layer, MotionKeyTiming Timing)? Find(TimelineDocument doc, string layer) =>
        MotionEdits.IndexOf(doc, layer) is var index and >= 0 && doc.Motion[index] is { Timing: { } timing } found && MotionEdits.IsMotionKeys(found)
            ? (index, found, timing)
            : null;

    /// <summary>
    /// The picks that name a key of <paramref name="plan"/>: the key poses' frames, and the bone keys, less those at a picked key pose,
    /// which go with it.
    /// </summary>
    private static (HashSet<int> Poses, List<KeyPick> Bones) Valid(MotionKeyPlan plan, IEnumerable<KeyPick> picks)
    {
        var poses = picks.Where(pick => pick.Bone == null && plan.PoseAt(pick.Frame) != null).Select(pick => pick.Frame).ToHashSet();
        var bones = picks.Where(pick => pick.Bone != null && plan.KeyAt(pick.Bone, pick.Frame) is { } key && !(key.Pose && poses.Contains(pick.Frame))).Distinct().ToList();
        return (poses, bones);
    }

    private static ImmutableArray<KeyPick> Ordered(IEnumerable<KeyPick> picks) =>
        [.. picks.OrderBy(pick => pick.Frame).ThenBy(pick => pick.Bone, StringComparer.Ordinal)];

    /// <summary>
    /// Puts each picked one of <paramref name="frames"/> (in order) at <paramref name="target"/> of its place, between the unpicked
    /// ones either side with a frame left for each: order never changes. The first and last never move.
    /// </summary>
    private static void Clamp(int[] frames, bool[] picked, Func<int, int> target)
    {
        for (var at = 1; at < frames.Length - 1; at++)
        {
            if (!picked[at])
                continue;
            var start = at;
            while (at < frames.Length - 1 && picked[at])
                at++;
            var (count, previous, next) = (at - start, frames[start - 1], frames[at]);
            for (var k = 0; k < count; k++)
            {
                var low = previous + 1;
                frames[start + k] = Math.Clamp(target(start + k), low, Math.Max(low, next - (count - k)));
                previous = frames[start + k];
            }
        }
    }

    /// <summary>The user's change of the key from <paramref name="source"/> (moved or added, not deleted nor pinned), or -1.</summary>
    private static int Entry(List<MotionKeyMove> moves, string? bone, float source) =>
        moves.FindLastIndex(move => move.Bone == bone && move.Change is MotionKeyChange.Moved or MotionKeyChange.Added && move.Source == source);

    /// <summary>
    /// Whether the unedited motion's <paramref name="source"/> plays at another frame once the key poses go from <paramref name="before"/>
    /// to <paramref name="after"/>: a key pose either side of it moved or went.
    /// </summary>
    private static bool Shifts(ImmutableArray<PlannedPose> before, ImmutableArray<PlannedPose> after, float source) =>
        MotionKeyPlans.Through(before, static p => p.Source, static p => p.Frame, source) != MotionKeyPlans.Through(after, static p => p.Source, static p => p.Frame, source);

    /// <summary>The pin of <paramref name="bone"/>'s found key from <paramref name="source"/> (<see cref="Pinned"/>), or -1.</summary>
    private static int Pin(List<MotionKeyMove> moves, string bone, float source) =>
        moves.FindIndex(move => move.Bone == bone && move.Change == MotionKeyChange.Pinned && move.Source == source);

    /// <summary>Whether a key pose of <paramref name="plan"/> is gone from <paramref name="resolved"/>.</summary>
    private static bool LostPose(MotionKeyPlan plan, MotionKeyPlan resolved) =>
        plan.Poses.Any(pose => resolved.Poses.All(other => other.Source != pose.Source));

    /// <summary>
    /// Sets the key from <paramref name="source"/> at <paramref name="frame"/>: its change moved there (an added key stays added), or a
    /// new change of <paramref name="change"/>.
    /// </summary>
    private static void Put(List<MotionKeyMove> moves, string? bone, float source, int frame, MotionKeyChange change = MotionKeyChange.Moved)
    {
        var at = Entry(moves, bone, source);
        if (at >= 0)
            moves[at] = moves[at] with { Frame = frame };
        // A pinned key moved by the user: its pin becomes the move, in its place.
        else if (bone != null && Pin(moves, bone, source) is var pin and >= 0)
            moves[pin] = new MotionKeyMove(bone, source, frame, change);
        else
            moves.Add(new MotionKeyMove(bone, source, frame, change));
    }

    /// <summary>Deletes the key from <paramref name="source"/>: an added key's change goes, a moved key's becomes a delete at its source.</summary>
    private static void Drop(List<MotionKeyMove> moves, string? bone, float source)
    {
        var at = Entry(moves, bone, source);
        if (at < 0 && bone != null)
            at = Pin(moves, bone, source);
        if (at >= 0 && moves[at].Change == MotionKeyChange.Added)
            moves.RemoveAt(at);
        else if (at >= 0)
            moves[at] = new MotionKeyMove(bone, source, 0, MotionKeyChange.Deleted);
        else
            moves.Add(new MotionKeyMove(bone, source, 0, MotionKeyChange.Deleted));
    }

    /// <summary>Adds a key pose at <paramref name="frame"/>, at the source the key poses play there; it keys again the bones deleted next to it.</summary>
    private static void AddPose(List<MotionKeyMove> moves, MotionKeyPlan plan, int frame)
    {
        var source = plan.PoseSourceAt(frame);
        moves.RemoveAll(move => move is { Bone: not null, Change: MotionKeyChange.Deleted } && MathF.Abs(move.Source - source) <= Reach);
        moves.Add(new MotionKeyMove(null, source, frame, MotionKeyChange.Added));
    }

    /// <summary>The layer at <paramref name="index"/> with <paramref name="moves"/>, and <paramref name="keys"/> when given.</summary>
    private static TimelineDocument With(TimelineDocument doc, int index, MotionLayer layer, List<MotionKeyMove> moves, ImmutableArray<MotionKey>? keys) =>
        doc with { Motion = doc.Motion.SetItem(index, layer with { Timing = layer.Timing! with { Moves = [.. moves] }, Keys = keys ?? layer.Keys }) };

    /// <summary>The plan the edited layer at <paramref name="index"/> gives; null when <paramref name="plan"/> doesn't know its markers.</summary>
    private static MotionKeyPlan? Resolved(MotionKeyPlan plan, TimelineDocument doc, int index) =>
        plan.Markers is { } markers && doc.Motion[index] is { Timing: { } timing } layer ? MotionKeyPlans.Resolve(markers, timing, layer.Keys) : null;

    /// <summary>
    /// Each bone's eased value change at <paramref name="frame"/> in <paramref name="offset"/> (the layer as a plain offset,
    /// <see cref="MotionKeyPlans.AsOffset"/>), where it changes anything: what a key added there takes, so nothing changes as it is added.
    /// </summary>
    private static Dictionary<string, BoneTransform> EasedAt(MotionLayer offset, int frame)
    {
        var eased = new Dictionary<string, BoneTransform>(StringComparer.Ordinal);
        foreach (var bone in MotionEdits.KeyBones(offset))
            if (MotionEvaluator.KeyValue(offset, bone, frame)?.ToBone() is { } value && !MotionKeyPlans.IsIdentity(value))
                eased[bone] = value;
        return eased;
    }

    /// <summary>
    /// <paramref name="keys"/> with each bone's value at <paramref name="frameOf"/> of its frame (null drops it). Where values land
    /// together, the later key's win for a bone; a key that stays keeps its ease, else the latest that lands there gives it.
    /// </summary>
    private static ImmutableArray<MotionKey> Moved(ImmutableArray<MotionKey> keys, Func<string, int, int?> frameOf)
    {
        var placed = new SortedDictionary<int, Placed>();
        foreach (var item in keys)
            foreach (var (bone, value) in item.Bones.OrderBy(bone => bone.Key, StringComparer.Ordinal))
            {
                if (frameOf(bone, item.Frame) is not { } at)
                    continue;
                if (!placed.TryGetValue(at, out var key))
                    placed[at] = key = new Placed(item.Frame, item.Ease, item.Curve);
                else if (key.Owner != at)
                    (key.Owner, key.Ease, key.Curve) = (item.Frame, item.Ease, item.Curve);
                key.Bones[bone] = value;
                if (item.Moved.Contains(bone) && !key.Moved.Contains(bone))
                    key.Moved.Add(bone);
            }
        return [.. placed.Select(pair => new MotionKey(pair.Key, pair.Value.Bones.ToImmutableDictionary(StringComparer.Ordinal), [.. pair.Value.Moved], pair.Value.Ease, pair.Value.Curve))];
    }

    /// <summary>A key being put together: its values, and the frame of the key whose ease it has.</summary>
    private sealed class Placed(int owner, MotionInterpolation? ease, MotionCurve? curve)
    {
        public int Owner = owner;
        public MotionInterpolation? Ease = ease;
        public MotionCurve? Curve = curve;
        public readonly Dictionary<string, BoneTransform> Bones = new(StringComparer.Ordinal);
        public readonly List<string> Moved = [];
    }

    private static Dictionary<(string Bone, int Frame), BoneTransform> Values(MotionLayer layer)
    {
        var values = new Dictionary<(string Bone, int Frame), BoneTransform>();
        foreach (var item in layer.Keys)
            foreach (var (bone, value) in item.Bones)
                values[(bone, item.Frame)] = value;
        return values;
    }

    /// <summary>Whether a bone's value at a frame is the same in both, no value counting as no change.</summary>
    private static bool SameValue(Dictionary<(string Bone, int Frame), BoneTransform> a, Dictionary<(string Bone, int Frame), BoneTransform> b, (string Bone, int Frame) at)
    {
        var (first, second) = (a.TryGetValue(at, out var x) ? x : Unchanged, b.TryGetValue(at, out var y) ? y : Unchanged);
        return first == second || MotionKeyPlans.IsIdentity(first) && MotionKeyPlans.IsIdentity(second);
    }

    private static bool Has(MotionLayer layer, int frame, string bone) => MotionEdits.KeyIndex(layer, frame) is var at and >= 0 && layer.Keys[at].Bones.ContainsKey(bone);
}
