using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The expression mix layer's math and filters: the changes read from an expression clip, their play onto a pose at a
/// weight (the exact inverse of the game's hint-1 encode), the face parts and side, and the payload's edits and checks.
/// </summary>
internal static class ExpressionMixFixture
{
    private const string SmileKey = "facial/pose/smile", SurprisedKey = "facial/pose/surprised";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var rig = Rig();
        var smile = Clip(rig, Smile);
        var surprised = Clip(rig, Surprised);
        Play(check, rig, smile, surprised);
        Filters(check, rig, smile);
        Chips(check);
        Edits(check, smile, surprised);
        Checks(check, reject, smile);
        LayerEdits(check, smile);
        Evaluator(check, reject, rig, smile, surprised);
        Journal(check, rig, smile, surprised);
        Reading(check);
        Views(check, smile, surprised);
    }

    /// <summary>Which face an expression plays, and which expressions stand on their own.</summary>
    private static void Reading(Action<bool, string> check)
    {
        static TimelineEvent Face(string magic, int start, string path, string? pack = null) =>
            new($"t{start}{path}", magic, TimelineLane.Expression, start, 0, false, path, TimelineAccess.Editable, null, false,
                ImmutableDictionary<string, double>.Empty, Pack: pack);
        static TimelineDocument Doc(string? pack, params TimelineEvent[] events) => new(150, 150, pack, [.. events], 1);
        check(ExpressionFaces.Pick(Doc("smile", Face("C010", 0, "cfxf_smile"))) == ("cfxf_smile", "smile"),
            "an expression plays its face event's face from its own library");
        check(ExpressionFaces.Pick(Doc("smile", Face("C009", 0, "cfxf_smile_st"))) == ("cfxf_smile_st", "smile"),
            "a face played by a C009 event counts");
        check(ExpressionFaces.Pick(Doc("smile", Face("C010", 30, "cfxf_late"), Face("C010", 0, "cfxf_upset", "emot/upset"))) ==
              ("cfxf_upset", "emot/upset"),
            "the earliest face event is taken, with its own library");
        check(ExpressionFaces.Pick(Doc("smile", Face("C010", 0, "cfxl_nor1"), Face("C009", 0, "emote/smile"))) == null,
            "lips and body motions are no face");
        AnimationLibraryItem Item(AnimationLibraryGroup group, string name, string key, bool face) => new(group, 1, name, key, key, face);
        var standalone = ExpressionFaces.Standalone([
            Item(AnimationLibraryGroup.Expressions, "Smile", "facial/pose/smile", true),
            Item(AnimationLibraryGroup.Emotes, "Wave", "emote/wave", true),
            Item(AnimationLibraryGroup.Expressions, "Blush", "facial/pose/blush", false),
            Item(AnimationLibraryGroup.Expressions, "Smile again", "facial/pose/smile", true),
            Item(AnimationLibraryGroup.Expressions, "alert", "facial/pose/alert", true),
        ]);
        check(standalone.SequenceEqual([("facial/pose/alert", "alert"), ("facial/pose/smile", "Smile")]),
            "the standalone expressions are the face expressions, one per key, by name");
    }

    /// <summary>The layer in the Timeline's edits and on a face.</summary>
    private static void LayerEdits(Action<bool, string> check, MotionClip smile)
    {
        var mix = MotionExpressionMixes.Default with { Expressions = [new(SmileKey, "Smile", 1, MotionExpressionMixes.Changes(smile))] };
        var layer = Layer(mix);
        var doc = new TimelineDocument(150, 150, null, [], 1) with { Motion = [layer] };
        var rebuilt = mix with { Expressions = [.. mix.Expressions.Select(e => e with { Changes = e.Changes.ToImmutableDictionary(StringComparer.Ordinal) })], Parts = [.. mix.Parts] };
        check(MotionEdits.KindName(MotionLayerKind.ExpressionMix) == "Expression mix", "the layer is called Expression mix");
        check(MotionEdits.MaxAmount(MotionLayerKind.ExpressionMix) == 2, "Strength goes to 200%");
        var face = TimelineFace.Open(new TimelineDocument(150, 150, null, [], 1), 0, 1, 150);
        var added = MotionEdits.Find(MotionEdits.Add(face, MotionLayerKind.ExpressionMix, 0, 150, out var key, out _), key);
        check(added is { Name: "Expression mix 1", Amount: 1, Components: PoseComponents.All } && added.Mix == MotionExpressionMixes.Default,
            "a new mix starts empty, every part on, both sides");
        check(MotionEdits.SetKey(doc, layer.Key, 10, "j_f_ago", new BoneTransform(Vector3.Zero, Quaternion.Identity, Vector3.One)) == doc, "a mix takes no keys");
        check(MotionEdits.Same(layer, layer with { Mix = rebuilt }) && !MotionEdits.Same(layer, layer with { Mix = mix with { Side = MotionSide.Left } }) &&
              !MotionEdits.Same(layer, layer with { Mix = null }),
            "mixes compare by what they hold");
        check(TimelineFace.Allows(MotionLayerKind.ExpressionMix, null) && TimelineFace.ToFace([layer], 30).Single().Mix == layer.Mix,
            "a face takes the mix and keeps it in its own frames");

        var offset = new MotionLayer("m2", MotionLayerKind.Offset, "Offset 1", 0, 60, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear);
        var body = new TimelineDocument(150, 150, null, [], 1);
        var refused = MotionEdits.Paste(body, [layer], 150, out var none, out var bodyError);
        check(ReferenceEquals(refused, body) && none.IsEmpty && bodyError != null, "a body clip refuses a paste of only an expression mix");
        var mixed = MotionEdits.Paste(body, [layer, offset], 150, out var bodyCreated, out var mixedError);
        check(mixedError == null && bodyCreated.Length == 1 && mixed.Motion is [{ Kind: MotionLayerKind.Offset }],
            "a body clip takes the other pasted layers and leaves the expression mix out");
        var onFace = MotionEdits.Paste(face, [layer], 150, out var faceCreated, out var faceError);
        check(faceError == null && faceCreated.Length == 1 && MotionEdits.Find(onFace, faceCreated[0]) is { Kind: MotionLayerKind.ExpressionMix, Mix: { } pasted } &&
              pasted.Expressions is [{ Key: SmileKey, Name: "Smile", Weight: 1, Changes.IsEmpty: true }] && pasted.Parts.SequenceEqual(mix.Parts) &&
              MotionExpressionMixes.Waiting(pasted) && !MotionExpressionMixes.Waiting(mix),
            "a face takes a pasted expression mix with its expressions and weights, their changes left to read for that face");
        PasteRead(check, onFace, faceCreated[0]);
    }

    /// <summary>A pasted mix's expressions take the changes read for the face it landed on; one that face can't play keeps none.</summary>
    private static void PasteRead(Action<bool, string> check, TimelineDocument doc, string key)
    {
        ImmutableDictionary<string, ImmutableArray<float>> theirs = ImmutableDictionary<string, ImmutableArray<float>>.Empty
            .Add("j_f_ago", [0, 0, .1f, .995f, 0, -.002f, 0, 1, 1, 1]);
        var withSurprised = MotionEdits.Replace(doc, MotionEdits.Find(doc, key)! with
        {
            Mix = MotionExpressionMixes.Unread(MotionEdits.Find(doc, key)!.Mix! with
            {
                Expressions = [.. MotionEdits.Find(doc, key)!.Mix!.Expressions, new(SurprisedKey, "Surprised", .5f, theirs)],
            }),
        });
        ImmutableArray<ExpressionFace> read = [new(SmileKey, "Smile", theirs, null), new(SurprisedKey, "Surprised", null, "This face has no Surprised.")];
        var filled = MotionEdits.FillMixes(withSurprised, read);
        check(MotionEdits.Find(filled, key)?.Mix is { } mix && mix.Expressions is [{ Key: SmileKey, Weight: 1 } smile, { Key: SurprisedKey, Weight: .5f } surprised] &&
              ReferenceEquals(smile.Changes, theirs) && surprised.Changes.IsEmpty,
            "a pasted mix's expressions take the changes read for this face; one it can't play keeps none");
        check(ReferenceEquals(MotionEdits.FillMixes(filled, read), filled), "a mix with nothing left to read is left as it is");

        // The workspace's update fills it, whether the layer panel shows or not: within the paste's step, never while read-only or with a redo waiting.
        var editor = new TimelineEditor(doc);
        editor.Commit(withSurprised);
        var asked = 0;
        Task<ImmutableArray<ExpressionFace>>? Faces() { asked++; return Task.FromResult(read); }
        var waits = !LayerPanel.FillMixes(editor, true, Faces) && ReferenceEquals(editor.Document, withSurprised);
        var filledNow = LayerPanel.FillMixes(editor, false, Faces) && MotionEdits.Find(editor.Document, key)?.Mix?.Expressions[0].Changes == theirs &&
                        editor.History.UndoCount == 1;
        var again = !LayerPanel.FillMixes(editor, false, Faces);
        check(waits && filledNow && again && asked == 2, "the workspace fills a pasted mix once its face is read, as part of the paste's step");
        var redo = new TimelineEditor(doc);
        redo.Commit(withSurprised);
        redo.Commit(MotionEdits.Replace(redo.Document, MotionEdits.Find(redo.Document, key)! with { Amount = .5f }));
        redo.Undo();
        check(!LayerPanel.FillMixes(redo, false, Faces) && ReferenceEquals(redo.Document, withSurprised), "a pasted mix waits while there is something to redo");
        // A clip read with a mix still waiting (saved before its read): filling it is an unsaved edit of its own.
        var read0 = new TimelineEditor(withSurprised);
        check(LayerPanel.FillMixes(read0, false, Faces) && read0.History.UndoCount == 1 && read0.Dirty &&
              MotionEdits.Find(read0.Document, key)?.Mix?.Expressions[0].Changes == theirs,
            "a clip read with a waiting mix fills it as one unsaved step");
    }

    /// <summary>The panel's status line, rows and greyed rows, from the read's state and the layer's mix.</summary>
    private static void Views(Action<bool, string> check, MotionClip smile, MotionClip surprised)
    {
        var smileChanges = MotionExpressionMixes.Changes(smile);
        var surprisedChanges = MotionExpressionMixes.Changes(surprised);
        check(ExpressionMixViews.State(null) == ExpressionReadState.Missing &&
              ExpressionMixViews.State(new TaskCompletionSource<ImmutableArray<ExpressionFace>>().Task) == ExpressionReadState.Reading &&
              ExpressionMixViews.State(Task.FromResult(ImmutableArray<ExpressionFace>.Empty)) == ExpressionReadState.Read &&
              ExpressionMixViews.State(Task.FromException<ImmutableArray<ExpressionFace>>(new InvalidDataException("x"))) == ExpressionReadState.Failed &&
              ExpressionMixViews.State(Task.FromCanceled<ImmutableArray<ExpressionFace>>(new CancellationToken(true))) == ExpressionReadState.Failed,
            "the read is missing, running, read, or failed when faulted or cancelled");

        var used = MotionExpressionMixes.Default with { Expressions = [new(SmileKey, "Smile", 1, smileChanges), new(SurprisedKey, "Surprised", .5f, surprisedChanges)] };
        var empty = MotionExpressionMixes.Default;
        var reading = ExpressionMixViews.Status(ExpressionReadState.Reading, null, used);
        var failed = ExpressionMixViews.Status(ExpressionReadState.Failed, "The face folder is gone.", used);
        var idle = ExpressionMixViews.Status(ExpressionReadState.Read, null, empty);
        var mixedLine = ExpressionMixViews.Status(ExpressionReadState.Read, null, used);
        check(ExpressionMixViews.Status(ExpressionReadState.Missing, null, used) == reading && reading != idle && reading != mixedLine && idle != mixedLine &&
              failed.EndsWith(" The face folder is gone.", StringComparison.Ordinal) && failed != reading &&
              mixedLine.StartsWith("2 ", StringComparison.Ordinal) && mixedLine.EndsWith(MotionExpressionMixes.Summary(used), StringComparison.Ordinal),
            "the status line says reading (with or without a read), failed with its reason, nothing mixed, or how many and which are mixed");

        // The read: alert it can't read, Smile and Surprised. The layer has used alert and Angry (from another face) before.
        var alert = new ExpressionFace("facial/pose/alert", "alert", null, "This face has no alert.");
        var smileFace = new ExpressionFace(SmileKey, "Smile", smileChanges, null);
        var surprisedFace = new ExpressionFace(SurprisedKey, "Surprised", surprisedChanges, null);
        ImmutableArray<ExpressionFace> read = [alert, smileFace, surprisedFace];
        var saved = MotionExpressionMixes.Default with
        {
            Expressions = [new("facial/pose/alert", "alert", 1, surprisedChanges), new("facial/pose/angry", "Angry", 1, smileChanges)],
        };
        var kept = new List<ExpressionFace>();
        ExpressionMixViews.Keep(kept, saved);
        check(kept.Count == 2 && kept.All(face => face.Problem == null) && kept[1] is { Key: "facial/pose/angry" } angryKept && angryKept.Changes == smileChanges,
            "a used expression is kept with its saved changes");
        var rows = ExpressionMixViews.Rows(read, kept, "").ToList();
        check(rows.Select(face => face.Name).SequenceEqual(["alert", "Smile", "Surprised", "Angry"]) && rows[0] is { Problem: not null } alertRow &&
              alertRow.Changes == surprisedChanges && rows[1] == smileFace,
            "the rows are the read's in its order, a row it can't read with the saved changes, then the kept ones it doesn't return");
        check(ExpressionMixViews.Rows(read, kept, "SMI").Select(face => face.Name).SequenceEqual(["Smile"]) &&
              ExpressionMixViews.Rows(read, kept, "ang").Select(face => face.Name).SequenceEqual(["Angry"]) &&
              !ExpressionMixViews.Rows(read, kept, "zzz").Any(),
            "the filter keeps the rows whose name holds it, ignoring case");
        check(ExpressionMixViews.Rows(default, kept, "").Select(face => face.Name).SequenceEqual(["alert", "Angry"]), "before the read the rows are the layer's own");

        check(rows.All(face => ExpressionMixViews.Disabled(face, ExpressionReadState.Reading, saved, kept)) &&
              rows.All(face => ExpressionMixViews.Disabled(face, ExpressionReadState.Missing, saved, kept)),
            "every row waits while the expressions are read");
        check(!ExpressionMixViews.Disabled(rows[0], ExpressionReadState.Read, saved, kept) && !ExpressionMixViews.Disabled(smileFace, ExpressionReadState.Read, saved, kept) &&
              ExpressionMixViews.Disabled(alert, ExpressionReadState.Read, empty, []) && !ExpressionMixViews.Disabled(smileFace, ExpressionReadState.Read, empty, []),
            "a row that can't be read is greyed unless the layer uses it");
        check(!ExpressionMixViews.Disabled(kept[1], ExpressionReadState.Failed, saved, kept), "after a failed read the layer's own rows stay editable");

        // A drag on the kept Angry row from 100% down to 0 and back up to 50%.
        var angry = rows[3];
        var down = MotionExpressionMixes.WithWeight(saved, angry, 0);
        ExpressionMixViews.Keep(kept, down);
        var again = ExpressionMixViews.Rows(read, kept, "").Single(face => face.Key == "facial/pose/angry");
        var back = MotionExpressionMixes.WithWeight(down, again, .5f);
        check(!down.Expressions.Any(e => e.Key == "facial/pose/angry") && !ExpressionMixViews.Disabled(again, ExpressionReadState.Read, down, kept) &&
              back.Expressions.Single(e => e.Key == "facial/pose/angry") is { Weight: .5f } returned && returned.Changes == smileChanges,
            "a kept row dragged to 0 keeps its row, and back up brings its expression back with its saved changes");
        var alertDown = MotionExpressionMixes.WithWeight(saved, rows[0], 0);
        check(!ExpressionMixViews.Disabled(ExpressionMixViews.Rows(read, kept, "").First(), ExpressionReadState.Read, alertDown, kept),
            "a used row that can't be read stays editable at 0 while shown");

        ExpressionMixViews.Keep(kept, saved with { Expressions = [saved.Expressions[1] with { Changes = surprisedChanges }] });
        check(kept.Single(face => face.Key == "facial/pose/angry").Changes == surprisedChanges, "a kept row follows the layer's current saved changes");
    }

    /// <summary>The layer over a clip and at one frame, its activity and the checks a saved layer passes.</summary>
    private static void Evaluator(Action<bool, string> check, Action<Action, string> reject, SkeletonDescription rig, MotionClip smile, MotionClip surprised)
    {
        var changes = MotionExpressionMixes.Changes(smile);
        var mix = MotionExpressionMixes.Default with { Expressions = [new(SmileKey, "Smile", 1, changes)] };
        // Smile over a held Surprised face, at 150% after a 10-frame fade in.
        var layer = Layer(mix) with { End = 30, FadeIn = 10, Amount = 1.5f };
        var clip = Held(rig, Surprised, 31);
        var baked = clip.Clone();
        MotionEvaluator.Apply(baked, [layer]);
        check(Enumerable.Range(0, 31).All(f => Same(baked.Pose(f), Mixed(rig, mix, MotionEvaluator.Weight(layer, f, 30), clip.Pose(f)))),
            "the save plays the mix at the layer's weight on every frame");
        check(MotionEvaluator.Weight(layer, 20, 30) == 1.5f && Same(baked.Pose(20), Mixed(rig, mix, 1.5f, clip.Pose(20))) &&
              MotionEvaluator.Weight(layer, 5, 30) is > 0 and < 1.5f && Same(baked.Pose(0), clip.Pose(0)) && !Same(baked.Pose(5), baked.Pose(20)),
            "Strength and fades multiply in");
        check(Enumerable.Range(0, 31).All(f => Same(MotionEvaluator.ApplyAt(rig, clip.Pose(f), [layer], f, 0, 30), baked.Pose(f))),
            "the pose at a frame is the save's");
        check(MotionEvaluator.Active(layer) && !MotionEvaluator.Active(layer with { Mix = MotionExpressionMixes.Default }) &&
              !MotionEvaluator.Active(layer with { Mix = mix with { Parts = [FacePart.Tongue] } }) && !MotionEvaluator.Active(layer with { Amount = 0 }) &&
              !MotionEvaluator.Active(layer with { Components = PoseComponents.None }) && !MotionEvaluator.Active(layer with { Mix = null }),
            "an empty mix, one changing nothing it allows, Strength 0 or nothing ticked does nothing");

        MotionEvaluator.Validate(layer);
        MotionEvaluator.Validate(layer with { Mix = MotionExpressionMixes.Default });
        var smileEntry = mix.Expressions[0];
        reject(() => MotionEvaluator.Validate(layer with { Mix = mix with { Expressions = [smileEntry with { Changes = changes.SetItem("j_f_ago", [0, 0, 0, 1, float.NaN, 0, 0, 1, 1, 1]) }] } }),
            "a mix layer with a change that isn't a number is refused");
        reject(() => MotionEvaluator.Validate(layer with { Mix = mix with { Expressions = [smileEntry with { Changes = changes.SetItem("j_f_ago", [0, 0, 0, 1, 0, 0, 0, 1, 1]) }] } }),
            "a mix layer with a change of 9 values is refused");
        reject(() => MotionEvaluator.Validate(layer with { Mix = mix with { Expressions = [smileEntry with { Weight = 3 }] } }), "a mix layer with an expression at 300% is refused");
        reject(() => MotionEvaluator.Validate(layer with { Mix = mix with { Expressions = [smileEntry, smileEntry with { Name = "Smile again" }] } }),
            "a mix layer with an expression twice is refused");
        reject(() => MotionEvaluator.Validate(layer with { Mix = mix with { Parts = [(FacePart)9] } }), "a mix layer with an unknown face part is refused");
        reject(() => MotionEvaluator.Validate(layer with
        {
            Mix = mix with { Expressions = [.. Enumerable.Range(0, MotionExpressionMixes.MaxExpressions + 1).Select(i => new MotionExpression($"facial/pose/e{i}", $"E{i}", 1, changes))] },
        }), "a mix layer with more expressions than a mix holds is refused");
        var pose = new MotionLayer("p1", MotionLayerKind.Pose, "Pose 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, Mix: mix);
        reject(() => MotionEvaluator.Validate(pose), "a pose layer can't hold a mix");
        reject(() => MotionEvaluator.Validate(layer with { Mix = null }), "a mix layer without its mix is refused");
        reject(() => MotionEvaluator.Validate(layer with { Keys = [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty)] }), "a mix layer has no keys");
        check(Message(() => MotionEvaluator.Validate(pose)) == "The bone layer Pose 1 can't have expressions." &&
              Message(() => MotionEvaluator.Validate(layer with { Mix = null })) == "The bone layer Expression mix has no expressions.",
            "a misplaced or missing mix says which");
    }

    /// <summary>Edit again reads the layer back from the journal: its mix plays as saved, with nothing read from the game.</summary>
    private static void Journal(Action<bool, string> check, SkeletonDescription rig, MotionClip smile, MotionClip surprised)
    {
        // Three expressions, each changing as many bones as a face has (the rig's own plus stand-ins it lacks).
        const int Bones = 80;
        var random = new Random(11);
        ImmutableDictionary<string, ImmutableArray<float>> Padded(ImmutableDictionary<string, ImmutableArray<float>> changes)
        {
            var padded = changes.ToBuilder();
            for (var i = 0; padded.Count < Bones; i++)
            {
                var q = Quaternion.Normalize(new Quaternion(Next(.1f), Next(.1f), Next(.1f), 1));
                padded[$"j_f_test_{i:00}"] = [q.X, q.Y, q.Z, q.W, Next(.005f), Next(.005f), Next(.005f), 1 + Next(.05f), 1 + Next(.05f), 1 + Next(.05f)];
            }
            return padded.ToImmutable();
        }
        float Next(float most) => (float)(random.NextDouble() * 2 - 1) * most;
        var mix = MotionExpressionMixes.Default with
        {
            Expressions = [new("facial/pose/angry", "Angry", .7f, Padded(MotionExpressionMixes.Changes(surprised))), new(SmileKey, "Smile", 1.25f, Padded(MotionExpressionMixes.Changes(smile))),
                new(SurprisedKey, "Surprised", .5f, Padded(MotionExpressionMixes.Changes(surprised)))],
            Parts = [FacePart.Brows, FacePart.Mouth, FacePart.Jaw, FacePart.Other], Side = MotionSide.Left,
        };
        var layer = Layer(mix) with { End = 30 };
        var temp = Path.Combine(Path.GetTempPath(), "ie-expression-mix-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/f0001/nonresident/smile.pap", "smile.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "smile", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Smile", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false, AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(false, 0, null, [layer]));
            var store = new AnimationJournalStore(temp);
            store.Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var size = new FileInfo(Path.Combine(store.DirectoryFor(request.Id), "journal.json")).Length;
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            MotionEvaluator.Validate(loaded);
            check(loaded is [{ Kind: MotionLayerKind.ExpressionMix, Mix: { } back }] && MotionExpressionMixes.Same(back, mix),
                "a journal keeps a mix layer's expressions, weights, changes, parts and side");
            var saved = Held(rig, Surprised, 31);
            var played = saved.Clone();
            MotionEvaluator.Apply(saved, loaded);
            MotionEvaluator.Apply(played, [layer]);
            check(Enumerable.Range(0, 31).All(f => Same(saved.Pose(f), played.Pose(f))) && !Same(saved.Pose(10), Held(rig, Surprised, 31).Pose(10)),
                "the loaded mix plays as the saved layer did");
            check(size < 200 * 1024, $"a journal of three expressions on {Bones} bones each is {(size / 1024.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} KB, under 200 KB");
        }
        finally { Directory.Delete(temp, true); }
    }

    private static string? Message(Action action)
    {
        try { action(); return null; }
        catch (InvalidDataException e) { return e.Message; }
    }

    /// <summary>A clip of <paramref name="samples"/> frames holding one face.</summary>
    private static MotionClip Held(SkeletonDescription rig, Func<SkeletonBone, BoneTransform> pose, int samples)
    {
        var frame = rig.Bones.Select(pose).ToArray();
        return MotionClip.FromPoses(rig, (samples - 1) / (float)TimelineDocument.Fps, [.. Enumerable.Repeat(frame, samples)]);
    }

    /// <summary>The weighted changes played onto the neutral face and onto another face.</summary>
    private static void Play(Action<bool, string> check, SkeletonDescription rig, MotionClip smile, MotionClip surprised)
    {
        var changes = MotionExpressionMixes.Changes(smile);
        var mix = MotionExpressionMixes.Default with { Expressions = [new(SmileKey, "Smile", 1, changes)] };
        var pose = Rest(rig);
        MotionExpressionMixes.Apply(pose, Layer(mix), Index(rig), 1);
        check(SameAs(pose, smile, 0), "one expression at 100% on the neutral face is that expression");
        check(!changes.ContainsKey("j_f_mayu_r") && changes.ContainsKey("j_f_ago") && changes.Count == 5 && changes.Values.All(c => c.Length == 10),
            "only moved bones are stored, ten values each");

        var still = MotionExpressionMixes.Default with { Expressions = [new(SmileKey, "Smile", 0, changes)] };
        check(Same(Mixed(rig, still), Rest(rig)) && Same(Mixed(rig, mix, 0), Rest(rig)), "an expression at 0% or a layer at 0 leaves the face as it is");

        // Over another face: the game's hint-1 play of each bone's encoded change, computed here from the encode itself.
        var face = Other(rig);
        var deltas = rig.Bones.Select((bone, b) => AnimationRetarget.Encode(smile.Get(0, b), MotionTransform.From(bone.Reference), 1)).ToArray();
        check(Same(Mixed(rig, mix, 1, face), [.. deltas.Select((d, b) => Played(d, d.Rotation, 1, face[b]))]),
            "100% over another face turns after it and moves by the turned position");
        var half = MotionExpressionMixes.Default with { Expressions = [new(SmileKey, "Smile", .5f, changes)] };
        check(Same(Mixed(rig, half, 1, face), [.. deltas.Select((d, b) => Played(d, Quaternion.Normalize(MotionEvaluator.Pow(d.Rotation, .5f)), .5f, face[b]))]),
            "50% applies half the turn and half the move");
        var twice = MotionExpressionMixes.Default with { Expressions = [new(SmileKey, "Smile", 2, changes)] };
        check(Same(Mixed(rig, twice, 1, face), [.. deltas.Select((d, b) => Played(d, Quaternion.Normalize(d.Rotation * d.Rotation), 2, face[b]))]),
            "200% applies the turn twice and twice the move");
        var jaw = Index(rig)["j_f_ago"];
        var halfTwice = Mixed(rig, half, 1, Mixed(rig, half));
        check(Degrees(halfTwice[jaw].Rotation, Mixed(rig, mix)[jaw].Rotation) < .01f, "two halves of a turn are the whole turn");

        var flipped = changes.SetItem("j_f_ago", [.. changes["j_f_ago"].Select((v, i) => i < 4 ? -v : v)]);
        var flippedHalf = MotionExpressionMixes.Default with { Expressions = [new(SmileKey, "Smile", .5f, flipped)] };
        check(Same(Mixed(rig, flippedHalf, 1, face), Mixed(rig, half, 1, face)), "a change stored as -q turns the short way, as q does");

        var surprise = MotionExpressionMixes.Changes(surprised);
        var both = MotionExpressionMixes.Default with { Expressions = [new(SmileKey, "Smile", 1, changes), new(SurprisedKey, "Surprised", 1, surprise)] };
        var surprisedOnly = MotionExpressionMixes.Default with { Expressions = [new(SurprisedKey, "Surprised", 1, surprise)] };
        var reversed = both with { Expressions = [.. Enumerable.Reverse(both.Expressions)] };
        check(Same(Mixed(rig, both, 1, face), Mixed(rig, surprisedOnly, 1, Mixed(rig, mix, 1, face))) &&
              Degrees(Mixed(rig, both, 1, face)[jaw].Rotation, Mixed(rig, reversed, 1, face)[jaw].Rotation) > .01f,
            "two expressions compose in their list order");
        check(Same(Mixed(rig, mix, .5f, face), Mixed(rig, half, 1, face)), "the layer's weight multiplies the expression's");

        var missing = MotionExpressionMixes.Default with { Expressions = [new(SmileKey, "Smile", 1, changes.Add("j_f_bero_01", [0, 0, .5f, .866f, .01f, 0, 0, 1, 1, 1]))] };
        check(Same(Mixed(rig, missing, 1, face), Mixed(rig, mix, 1, face)), "a change on a bone the face lacks is skipped");
    }

    /// <summary>The face parts and the side limit the bones a mix changes.</summary>
    private static void Filters(Action<bool, string> check, SkeletonDescription rig, MotionClip smile)
    {
        var mix = MotionExpressionMixes.Default with { Expressions = [new(SmileKey, "Smile", 1, MotionExpressionMixes.Changes(smile))] };
        var rest = Rest(rig);
        var index = Index(rig);
        bool Moved(MotionTransform[] pose, string bone) => !Close(pose[index[bone]], rest[index[bone]]);

        var mouth = Mixed(rig, mix with { Parts = [FacePart.Mouth] });
        check(Moved(mouth, "j_f_ulip_01_l") && Moved(mouth, "j_f_ulip_01_r") && !Moved(mouth, "j_f_ago") && !Moved(mouth, "j_f_mayu_l") && !Moved(mouth, "j_f_face"),
            "only the mouth on changes only the lips");
        var all = Mixed(rig, mix);
        var seven = Mixed(rig, mix with { Parts = [.. MotionExpressionMixes.AllParts.Where(part => part != FacePart.Other)] });
        check(Moved(all, "j_f_face") && !Moved(seven, "j_f_face") && Moved(seven, "j_f_ago"), "every part on changes the bones in no part too");

        var left = Mixed(rig, mix with { Side = MotionSide.Left });
        check(Moved(left, "j_f_ulip_01_l") && Moved(left, "j_f_mayu_l") && Moved(left, "j_f_ago") && Moved(left, "j_f_face") && !Moved(left, "j_f_ulip_01_r"),
            "the left side changes left and middle bones, not right ones");
        var right = Mixed(rig, mix with { Side = MotionSide.Right });
        check(Moved(right, "j_f_ulip_01_r") && Moved(right, "j_f_ago") && !Moved(right, "j_f_ulip_01_l") && !Moved(right, "j_f_mayu_l"),
            "the right side changes right and middle bones, not left ones");

        check(MotionExpressionMixes.Moved(Layer(mix with { Parts = [FacePart.Mouth] })).Order(StringComparer.Ordinal).SequenceEqual(["j_f_ulip_01_l", "j_f_ulip_01_r"]) &&
              MotionExpressionMixes.Moved(Layer(mix)).Count() == 5 && !MotionExpressionMixes.Moved(Layer(MotionExpressionMixes.Default)).Any() &&
              !MotionExpressionMixes.Moved(Layer(mix) with { Mix = null }).Any(),
            "a mix's moved bones are its used changes that pass the filter");
        check(!MotionExpressionMixes.Moves(MotionExpressionMixes.Default) && MotionExpressionMixes.Moves(mix) &&
              !MotionExpressionMixes.Moves(mix with { Parts = [FacePart.Tongue] }),
            "a mix moves once an expression changes an allowed bone");
    }

    /// <summary>Which part a bone is in, and the part chips.</summary>
    private static void Chips(Action<bool, string> check)
    {
        check(MotionExpressionMixes.PartOf("j_f_mayu_l") == FacePart.Brows && MotionExpressionMixes.PartOf("j_f_mab_l") == FacePart.Eyes &&
              MotionExpressionMixes.PartOf("j_f_ulip_01_r") == FacePart.Mouth && MotionExpressionMixes.PartOf("j_f_ago") == FacePart.Jaw &&
              MotionExpressionMixes.PartOf("j_f_bero_01") == FacePart.Tongue && MotionExpressionMixes.PartOf("j_f_hoho_l") == FacePart.Cheeks &&
              MotionExpressionMixes.PartOf("j_f_hana_l") == FacePart.Nose && MotionExpressionMixes.PartOf("j_f_face") == FacePart.Other,
            "each face bone is in its part");
        check(MotionExpressionMixes.AllParts.Length == 8 && MotionExpressionMixes.Default.Expressions.IsEmpty &&
              MotionExpressionMixes.Default.Parts.SequenceEqual(MotionExpressionMixes.AllParts) && MotionExpressionMixes.Default.Side == null,
            "a new mix has no expressions, every part and both sides");
        FacePart[] present = [FacePart.Brows, FacePart.Mouth, FacePart.Jaw];
        var off = MotionExpressionMixes.Toggle(MotionExpressionMixes.AllParts, FacePart.Mouth, present);
        check(!off.Contains(FacePart.Mouth) && !off.Contains(FacePart.Other) && off.Contains(FacePart.Brows), "a part off takes the bones in no part off too");
        var on = MotionExpressionMixes.Toggle(off, FacePart.Mouth, present);
        check(on.SequenceEqual(MotionExpressionMixes.AllParts), "every present part on brings the bones in no part back");
        check(new MotionExpressionMix(default, default).Expressions.IsEmpty && new MotionExpressionMix(default, default).Parts.IsEmpty,
            "unset arrays read as empty");
    }

    /// <summary>Slider edits, the summary and the payload compare.</summary>
    private static void Edits(Action<bool, string> check, MotionClip smile, MotionClip surprised)
    {
        var smileFace = new ExpressionFace(SmileKey, "Smile", MotionExpressionMixes.Changes(smile), null);
        var surprisedFace = new ExpressionFace(SurprisedKey, "Surprised", MotionExpressionMixes.Changes(surprised), null);
        var angryFace = new ExpressionFace("facial/pose/angry", "angry", MotionExpressionMixes.Changes(smile), null);
        var unread = new ExpressionFace("facial/pose/sad", "Sad", null, "This face has no Sad.");

        var one = MotionExpressionMixes.WithWeight(MotionExpressionMixes.Default, surprisedFace, .4f);
        check(one.Expressions is [{ Key: SurprisedKey, Weight: .4f }] && one.Expressions[0].Changes == surprisedFace.Changes, "a slider up from 0 adds its expression");
        var three = MotionExpressionMixes.WithWeight(MotionExpressionMixes.WithWeight(one, smileFace, .4f), angryFace, .4f);
        check(three.Expressions.Select(e => e.Name).SequenceEqual(["angry", "Smile", "Surprised"]), "expressions keep name order, ignoring case");
        var changed = MotionExpressionMixes.WithWeight(three, smileFace, 1.2f);
        check(changed.Expressions.Length == 3 && changed.Expressions[1] is { Key: SmileKey, Weight: 1.2f }, "a slider moves its expression's weight");
        var removed = MotionExpressionMixes.WithWeight(changed, smileFace, 0);
        check(removed.Expressions.Select(e => e.Key).SequenceEqual(["facial/pose/angry", SurprisedKey]), "a slider at 0 removes its expression");
        check(MotionExpressionMixes.WithWeight(MotionExpressionMixes.Default, smileFace, 5).Expressions is [{ Weight: MotionExpressionMixes.MaxWeight }] &&
              MotionExpressionMixes.WithWeight(MotionExpressionMixes.Default, smileFace, -1).Expressions.IsEmpty &&
              MotionExpressionMixes.WithWeight(MotionExpressionMixes.Default, smileFace, float.NaN).Expressions.IsEmpty,
            "a weight is kept within 0 to 200%");
        check(MotionExpressionMixes.Same(MotionExpressionMixes.WithWeight(three, unread, 1), three), "a new face that can't be read changes nothing");
        var unreadSmile = new ExpressionFace(SmileKey, "Smile", null, "This face has no Smile.");
        var saved = three.Expressions.Single(e => e.Key == SmileKey).Changes;
        check(MotionExpressionMixes.WithWeight(three, unreadSmile, 1.5f).Expressions is [_, { Key: SmileKey, Weight: 1.5f } kept, _] && kept.Changes == saved,
            "a saved expression whose face can't be read now changes weight from its own changes");
        check(MotionExpressionMixes.WithWeight(three, unreadSmile, 0).Expressions.Select(e => e.Key).SequenceEqual(["facial/pose/angry", SurprisedKey]),
            "a saved expression whose face can't be read now is removed at 0");
        var replaced = new ExpressionFace(SmileKey, "Smile", MotionExpressionMixes.Changes(surprised), null);
        check(MotionExpressionMixes.WithWeight(three, replaced, .8f).Expressions is [_, { Key: SmileKey, Weight: .8f } current, _] && current.Changes == replaced.Changes,
            "a saved expression moved with its face read now takes the current changes");
        var full = MotionExpressionMixes.Default with
        {
            Expressions = [.. Enumerable.Range(0, MotionExpressionMixes.MaxExpressions).Select(i => new MotionExpression($"facial/pose/e{i:00}", $"E{i:00}", 1, smileFace.Changes!))],
        };
        check(MotionExpressionMixes.WithWeight(full, smileFace, 1).Expressions.Length == MotionExpressionMixes.MaxExpressions, "a full mix takes no more expressions");

        check(MotionExpressionMixes.Summary(MotionExpressionMixes.Default) == "No expressions" && MotionExpressionMixes.Summary(null) == "No expressions" &&
              MotionExpressionMixes.Summary(MotionExpressionMixes.WithWeight(one, smileFace, 1)) == "Smile, Surprised",
            "the summary names the mixed expressions");

        var copy = three with { Expressions = [.. three.Expressions.Select(e => e with { Changes = e.Changes.ToImmutableDictionary(StringComparer.Ordinal) })], Parts = [.. three.Parts] };
        check(MotionExpressionMixes.Same(three, copy) && MotionExpressionMixes.Same(null, null) && !MotionExpressionMixes.Same(three, null) &&
              !MotionExpressionMixes.Same(three, changed) && !MotionExpressionMixes.Same(three, three with { Side = MotionSide.Left }) &&
              !MotionExpressionMixes.Same(three, three with { Parts = [FacePart.Mouth] }) &&
              !MotionExpressionMixes.Same(three, three with { Expressions = three.Expressions.SetItem(0, three.Expressions[0] with { Changes = surprisedFace.Changes! }) }),
            "mixes compare by value");
    }

    /// <summary>The checks a saved mix passes before it plays, and the layer's kind and payload.</summary>
    private static void Checks(Action<bool, string> check, Action<Action, string> reject, MotionClip smile)
    {
        var changes = MotionExpressionMixes.Changes(smile);
        var mix = MotionExpressionMixes.Default with { Expressions = [new(SmileKey, "Smile", 1, changes)], Side = MotionSide.Right };
        check(Passes(() => MotionExpressionMixes.Validate(MotionExpressionMixes.Default, "Mix")) && Passes(() => MotionExpressionMixes.Validate(mix, "Mix")),
            "a readable mix passes its checks");
        reject(() => MotionExpressionMixes.Validate(mix with { Expressions = [mix.Expressions[0] with { Weight = 2.5f }] }, "Mix"), "a weight above 200% is refused");
        reject(() => MotionExpressionMixes.Validate(mix with { Expressions = [mix.Expressions[0] with { Weight = float.NaN }] }, "Mix"), "a weight that isn't a number is refused");
        reject(() => MotionExpressionMixes.Validate(mix with { Expressions = [mix.Expressions[0] with { Changes = changes.SetItem("j_f_ago", [0, 0, 0, 1, 0, 0, 0, 1, 1]) }] }, "Mix"),
            "a change without ten values is refused");
        reject(() => MotionExpressionMixes.Validate(mix with { Expressions = [mix.Expressions[0] with { Changes = changes.SetItem("j_f_ago", [0, 0, 0, 1, float.NaN, 0, 0, 1, 1, 1]) }] }, "Mix"),
            "a change that isn't a number is refused");
        foreach (var hidden in new[] { new Vector3(0, 1, 1), new Vector3(1, -1, 1) })
            reject(() => MotionExpressionMixes.Changes(Clip(smile.Skeleton, bone => bone.Name == "j_f_mayu_l" ? bone.Reference with { Scale = hidden } : bone.Reference)),
                $"an expression scaling a bone by {hidden} can't be read into a mix");
        foreach (var scale in new[] { 0f, -1f, float.PositiveInfinity, float.NaN })
            reject(() => MotionExpressionMixes.Validate(mix with { Expressions = [mix.Expressions[0] with { Changes = changes.SetItem("j_f_ago", [0, 0, 0, 1, 0, 0, 0, 1, scale, 1]) }] }, "Mix"),
                $"a change scaling by {scale} is refused");
        reject(() => MotionExpressionMixes.Validate(mix with { Expressions = [mix.Expressions[0] with { Changes = null! }] }, "Mix"), "an expression without changes is refused");
        reject(() => MotionExpressionMixes.Validate(mix with { Expressions = [mix.Expressions[0], mix.Expressions[0]] }, "Mix"), "an expression twice is refused");
        reject(() => MotionExpressionMixes.Validate(mix with
        {
            Expressions = [.. Enumerable.Range(0, MotionExpressionMixes.MaxExpressions + 1).Select(i => new MotionExpression($"facial/pose/e{i}", $"E{i}", 1, changes))],
        }, "Mix"), "more expressions than a mix holds are refused");
        reject(() => MotionExpressionMixes.Validate(mix with { Parts = [(FacePart)9] }, "Mix"), "an unknown face part is refused");
        reject(() => MotionExpressionMixes.Validate(mix with { Side = (MotionSide)5 }, "Mix"), "an unknown side is refused");
        check((byte)MotionLayerKind.ExpressionMix == 17 && Layer(mix).Mix == mix &&
              new MotionLayer("m2", MotionLayerKind.Offset, "Offset 1", 0, 60, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear).Mix == null,
            "an expression mix layer is kind 17 and carries its mix");
    }

    private static bool Passes(Action action)
    {
        try { action(); return true; }
        catch (InvalidDataException) { return false; }
    }

    /// <summary>A face: its root, the jaw (turned at rest, so the order of turns shows), both upper lips and both brows.</summary>
    private static SkeletonDescription Rig() => new("expression-rig", "expression-rig-fingerprint",
    [
        new("j_f_face", -1, 0, new BoneTransform(new Vector3(0, .06f, .01f), Quaternion.Identity, Vector3.One)),
        new("j_f_ago", 0, 0, new BoneTransform(new Vector3(.004f, -.05f, .02f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(30)), Vector3.One)),
        new("j_f_ulip_01_l", 0, 0, new BoneTransform(new Vector3(.01f, -.03f, .04f), Quaternion.Identity, Vector3.One)),
        new("j_f_ulip_01_r", 0, 0, new BoneTransform(new Vector3(-.01f, -.03f, .04f), Quaternion.Identity, Vector3.One)),
        new("j_f_mayu_l", 0, 0, new BoneTransform(new Vector3(.02f, .04f, .05f), Quaternion.Identity, Vector3.One)),
        new("j_f_mayu_r", 0, 0, new BoneTransform(new Vector3(-.02f, .04f, .05f), Quaternion.Identity, Vector3.One)),
    ], [], [], []);

    /// <summary>Smile: the face forward a millimetre, the jaw turned 20 degrees about X and moved, both lips turned (the left one scaled), the left brow up 2 mm.</summary>
    private static BoneTransform Smile(SkeletonBone bone)
    {
        var r = bone.Reference;
        return bone.Name switch
        {
            "j_f_face" => r with { Position = r.Position + new Vector3(0, 0, .001f) },
            "j_f_ago" => r with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(20)) * r.Rotation, Position = r.Position + new Vector3(0, -.004f, .002f) },
            "j_f_ulip_01_l" => r with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(10)) * r.Rotation, Scale = new Vector3(1.05f, 1, .98f) },
            "j_f_ulip_01_r" => r with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(-10)) * r.Rotation },
            "j_f_mayu_l" => r with { Position = r.Position + new Vector3(0, .002f, 0) },
            _ => r,
        };
    }

    /// <summary>Surprised: the jaw turned 15 degrees about Y and dropped, both brows up 4 mm, the left one wider.</summary>
    private static BoneTransform Surprised(SkeletonBone bone)
    {
        var r = bone.Reference;
        return bone.Name switch
        {
            "j_f_ago" => r with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Radians(15)) * r.Rotation, Position = r.Position + new Vector3(0, -.01f, 0) },
            "j_f_mayu_l" => r with { Position = r.Position + new Vector3(0, .004f, 0), Scale = new Vector3(1.02f, 1, 1) },
            "j_f_mayu_r" => r with { Position = r.Position + new Vector3(0, .004f, 0) },
            _ => r,
        };
    }

    /// <summary>A face that isn't neutral: every bone turned and moved away from its reference.</summary>
    private static MotionTransform[] Other(SkeletonDescription rig) =>
    [
        .. rig.Bones.Select((bone, b) => new MotionTransform(
            bone.Reference.Position + new Vector3(.001f * b, -.002f, .003f),
            Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1, b + 1, 2)), Radians(-8)) * bone.Reference.Rotation),
            new Vector3(1, 1.01f, .99f))),
    ];

    private static MotionClip Clip(SkeletonDescription rig, Func<SkeletonBone, BoneTransform> pose)
    {
        var frame = rig.Bones.Select(pose).ToArray();
        return MotionClip.FromPoses(rig, 1 / 30f, [frame, frame]);
    }

    private static MotionTransform[] Rest(SkeletonDescription rig) => [.. rig.Bones.Select(bone => MotionTransform.From(bone.Reference))];

    private static Dictionary<string, int> Index(SkeletonDescription rig) =>
        rig.Bones.Select((bone, b) => (bone.Name, b)).ToDictionary(pair => pair.Name, pair => pair.b, StringComparer.Ordinal);

    private static MotionLayer Layer(MotionExpressionMix mix) =>
        new("m1", MotionLayerKind.ExpressionMix, "Expression mix", 0, 60, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, Mix: mix);

    /// <summary><paramref name="mix"/> played at <paramref name="weight"/> onto a copy of <paramref name="start"/> (the neutral face by default).</summary>
    private static MotionTransform[] Mixed(SkeletonDescription rig, MotionExpressionMix mix, float weight = 1, MotionTransform[]? start = null)
    {
        var pose = start == null ? Rest(rig) : [.. start];
        MotionExpressionMixes.Apply(pose, Layer(mix), Index(rig), weight);
        return pose;
    }

    /// <summary>The game's hint-1 play of <paramref name="delta"/> at <paramref name="k"/>, turned by <paramref name="turn"/>, onto <paramref name="under"/>.</summary>
    private static MotionTransform Played(MotionTransform delta, Quaternion turn, float k, MotionTransform under) => new(
        delta.Position * k + Vector3.Transform(under.Position, turn),
        Quaternion.Normalize(turn * under.Rotation),
        new Vector3(MathF.Pow(delta.Scale.X, k), MathF.Pow(delta.Scale.Y, k), MathF.Pow(delta.Scale.Z, k)) * under.Scale);

    private static bool SameAs(MotionTransform[] pose, MotionClip clip, int sample) =>
        pose.Length == clip.Bones && pose.Select((value, b) => Close(value, clip.Get(sample, b))).All(close => close);

    private static bool Same(MotionTransform[] a, MotionTransform[] b) => a.Length == b.Length && a.Zip(b).All(pair => Close(pair.First, pair.Second));

    private static bool Close(MotionTransform a, MotionTransform b) =>
        Degrees(a.Rotation, b.Rotation) < .01f && Vector3.Distance(a.Position, b.Position) < 1e-5f && Vector3.Distance(a.Scale, b.Scale) < 1e-5f;

    private static float Degrees(Quaternion a, Quaternion b)
    {
        var d = Quaternion.Normalize(a) * Quaternion.Inverse(Quaternion.Normalize(b));
        return 2 * MathF.Atan2(new Vector3(d.X, d.Y, d.Z).Length(), MathF.Abs(d.W)) * 180 / MathF.PI;
    }

    private static float Radians(float degrees) => degrees * MathF.PI / 180;
}
