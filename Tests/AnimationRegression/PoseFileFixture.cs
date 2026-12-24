using System.Numerics;
using System.Text;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Key pose sources without the game: .pose files as Anamnesis, Ktisis and Brio write them, poses made
/// local on the clip's skeleton with their moved bones and proportions, and keying them into a pose layer.
/// The pose browser's picks replacing each other, and its folders as it reads them.
/// </summary>
internal static class PoseFileFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Files(check, reject);
        Model(check);
        Local(check);
        Keys(check);
        Trial(check);
        Library(check);
        Tiles(check);
        Saving(check, reject);
    }

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;

    private static bool Near(Vector3 a, Vector3 b, float tolerance = 1e-4f) => Vector3.Distance(a, b) < tolerance;

    private static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);

    private static byte[] Json(string text, bool bom = false) => [.. bom ? new byte[] { 0xEF, 0xBB, 0xBF } : [], .. Encoding.UTF8.GetBytes(text)];

    /// <summary>A small body: the root, the body's place at hip height, a spine, an arm with its hand and a tail, with turned rests.</summary>
    private static SkeletonDescription Body(float proportions = 1) => new("body", "body-print",
    [
        new("n_root", -1, 0, T(Vector3.Zero)),
        new("n_hara", 0, 0, T(new Vector3(0, 1, 0))),
        new("j_kosi", 1, 0, T(new Vector3(0, .05f, 0) * proportions, Q(Vector3.UnitZ, 90))),
        new("j_sebo_a", 2, 0, T(new Vector3(.1f, 0, 0) * proportions, Q(Vector3.UnitX, 10))),
        new("j_ude_a_l", 3, 0, T(new Vector3(.2f, .15f, 0) * proportions, Q(Vector3.UnitY, -40))),
        new("j_te_l", 4, 0, T(new Vector3(.25f, 0, 0) * proportions, Q(Vector3.UnitZ, 15))),
        new("n_sippo_a", 2, 0, T(new Vector3(-.1f, 0, -.05f) * proportions)),
    ], [], [], []);

    private static MotionTransform[] Rest(SkeletonDescription skeleton) => [.. skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))];

    private static void Files(Action<bool, string> check, Action<Action, string> reject)
    {
        const string anamnesis = """
            {
              "FileExtension": ".pose",
              "TypeName": "Anamnesis Pose",
              "Position": "26.257, 7.87, 159.815",
              "Bones": {
                "n_root": { "Position": "0, 0, 0", "Rotation": "0, 0, 0, 0.99999994", "Scale": "1, 1, 1" },
                "n_hara": { "Position": "0.032729417, 0.9073141, 0.038458284", "Rotation": "0, 0, 0, 0.9833072", "Scale": "0.9922484, 0.9922484, 0.9922484" },
                "j_kosi": { "Position": "-1.18869714E-07, 0.97, 1.6264205E-07", "Rotation": "0, 0, 0, 0" },
                "j_short": { "Position": "1, 2", "Rotation": "0, 0, 0, 1" },
                "j_nan": { "Position": "NaN, 0, 0", "Rotation": "0, 0, 0, 1" },
                "j_object": { "Position": { "X": 1, "Y": 2, "Z": 3 }, "Rotation": { "X": 0, "Y": 0, "Z": 0, "W": 2 } }
              },
              "MainHand": { "n_root": { "Position": "9, 9, 9", "Rotation": "0, 0, 0, 1", "Scale": "1, 1, 1" } }
            }
            """;
        var file = PoseFiles.Parse(Json(anamnesis, bom: true));
        check(file.Tool == "Anamnesis" && file.Bones.Count == 4 && !file.Bones.ContainsKey("j_short") && !file.Bones.ContainsKey("j_nan"),
            "a .pose file's readable bones are read, byte order mark or not, and the weapons left out");
        check(Math.Abs(file.Bones["n_hara"].Rotation.Length() - 1) < 1e-5f && Degrees(file.Bones["n_hara"].Rotation, Quaternion.Identity) < 1e-3f &&
              file.Bones["j_kosi"].Rotation == Quaternion.Identity && file.Bones["j_kosi"].Scale == Vector3.One &&
              file.Bones["n_hara"].Scale == new Vector3(.9922484f),
            "rotations are normalised, one of no length is none, and a missing scale is one");
        check(Near(file.Bones["n_hara"].Position, new Vector3(.032729417f, .9073141f, .038458284f), 1e-6f) &&
              Near(file.Bones["j_kosi"].Position, new Vector3(0, .97f, 0), 1e-6f) && file.Bones["j_object"].Position == new Vector3(1, 2, 3),
            "numbers are read whatever the system's language, as strings or as objects");
        check(PoseFiles.Parse(Json("""{"TypeName":"Ktisis Pose","Bones":{"j_kao":{"Position":"0, 1, 0","Rotation":"0, 0, 0, 1"}}}""")).Tool == "Ktisis" &&
              PoseFiles.Parse(Json("""{"Bones":{"j_kao":{"Position":"0, 1, 0","Rotation":"0, 0, 0, 1"}}}""")).Tool == "",
            "the tool that wrote the pose is named when the file says");
        var huge = PoseFiles.Parse(Json("""{"Bones":{"j_kao":{"Position":"0, 1, 0","Rotation":"1e20, 0, 0, 0"},"j_far":{"Position":"0, 5000, 0","Rotation":"0, 0, 0, 1"},"j_ok":{"Position":"0, 1, 0","Rotation":"0, 0, 0, 1"}}}"""));
        check(huge.Bones["j_kao"].Rotation == new Quaternion(1, 0, 0, 0) && !huge.Bones.ContainsKey("j_far") && huge.Bones.ContainsKey("j_ok"),
            "a rotation too large to square is still a unit rotation, not a zero quaternion that turns into NaN, and a bone a kilometre away is skipped");
        reject(() => PoseFiles.Parse(Json("not a pose")), "a file that isn't JSON is refused");
        reject(() => PoseFiles.Parse(Json("""{"TypeName":"Brio Pose"}""")), "a file without bones is refused");
        reject(() => PoseFiles.Parse(Json("""{"Bones":{"j_kao":{"Position":"x"}}}""")), "a file with no readable bone is refused");
    }

    /// <summary>A pose on <see cref="Body"/>: the spine bent, the arm raised, the body lowered and moved forward.</summary>
    private static MotionTransform[] Posed(SkeletonDescription skeleton)
    {
        var local = Rest(skeleton);
        local[1] = local[1] with { Position = new Vector3(0, .4f, .2f), Rotation = Q(Vector3.UnitX, -80) };
        local[2] = local[2] with { Rotation = local[2].Rotation * Q(Vector3.UnitY, 25) };
        local[4] = local[4] with { Rotation = local[4].Rotation * Q(Vector3.UnitZ, 70) };
        local[5] = local[5] with { Rotation = local[5].Rotation * Q(Vector3.UnitX, -30) };
        return local;
    }

    private static Dictionary<string, MotionTransform> File(SkeletonDescription skeleton, MotionTransform[] local)
    {
        var model = MotionEvaluator.ModelSpace(skeleton, local);
        return skeleton.Bones.Select((bone, i) => (bone.Name, model[i])).ToDictionary(pair => pair.Name, pair => pair.Item2);
    }

    private static void Model(Action<bool, string> check)
    {
        var body = Body();
        var posed = Posed(body);
        var file = File(body, posed);
        var pose = PoseImports.FromModel(body, file, Rest(body));
        check(body.Bones.Select((bone, i) => (bone.Name, i)).All(pair => pose.Local[pair.Name] is var local &&
                  Degrees(local.Rotation, posed[pair.i].Rotation) < 1e-2f && Near(local.Position, posed[pair.i].Position)),
            "a pose saved in model space comes back as the same local pose on the skeleton");
        check(pose.Moved.SetEquals(["n_hara"]) && !pose.OtherProportions && pose.Missing == 0,
            "only the bone the pose moved counts as moved, on a body of the same proportions");
        // Standing where the body stands at rest is a place too: over a clip that sits, the hips go there.
        check(PoseImports.FromModel(body, File(body, Rest(body)), posed).Moved.SetEquals(["n_hara"]) &&
              PoseImports.FromLocal(body, body.Bones.Select((bone, i) => (bone.Name, Rest(body)[i], bone.Reference.Position))).Moved.SetEquals(["n_hara"]),
            "the body's place counts as moved at its rest height too");

        // The file lacks the spine: it takes the clip's own pose, and the arm below still turns as saved.
        file.Remove("j_sebo_a");
        file["j_extra"] = MotionTransform.Identity;
        var partial = PoseImports.FromModel(body, file, posed);
        check(!partial.Local.ContainsKey("j_sebo_a") && Degrees(partial.Local["j_ude_a_l"].Rotation, posed[4].Rotation) < 1e-2f && partial.Missing == 1,
            "a bone the file lacks is filled in from the clip, and bones the skeleton is missing are counted");

        // A moved hand counts; a tail sitting elsewhere doesn't, since other skeletons put tails elsewhere anyway.
        var reached = posed.ToArray();
        reached[5] = reached[5] with { Position = reached[5].Position + new Vector3(0, .02f, 0) };
        reached[6] = reached[6] with { Position = reached[6].Position + new Vector3(.05f, 0, 0) };
        check(PoseImports.FromModel(body, File(body, reached), Rest(body)).Moved.SetEquals(["n_hara", "j_te_l"]),
            "a moved body bone counts as moved, a tail node elsewhere doesn't");

        // The body saved half round with the hips turned back under it: it faces with the hips again, nothing else moves.
        var flipped = File(body, posed);
        flipped["n_hara"] = flipped["n_hara"] with { Rotation = Quaternion.Normalize(Q(Vector3.UnitY, 171) * flipped["n_hara"].Rotation) };
        var facing = PoseImports.FromModel(body, flipped, Rest(body));
        var back = MotionEvaluator.ModelSpace(body, [.. body.Bones.Select(bone => facing.Local[bone.Name])]);
        check(Degrees(facing.Local["n_hara"].Rotation, posed[1].Rotation) < 1e-2f &&
              body.Bones.Select((bone, i) => (bone.Name, i)).Skip(2).All(pair => Degrees(back[pair.i].Rotation, flipped[pair.Name].Rotation) < 1e-2f &&
                  Near(back[pair.i].Position, flipped[pair.Name].Position)),
            "a body bone saved facing away from its hips faces with them, and the bones below stay where the file puts them");
        var whole = File(body, posed).ToDictionary(pair => pair.Key, pair => pair.Key == "n_root" ? pair.Value : pair.Value with
        {
            Position = Vector3.Transform(pair.Value.Position, Q(Vector3.UnitY, 171)),
            Rotation = Quaternion.Normalize(Q(Vector3.UnitY, 171) * pair.Value.Rotation),
        });
        check(Degrees(PoseImports.FromModel(body, whole, Rest(body)).Local["n_hara"].Rotation, Q(Vector3.UnitY, 171) * posed[1].Rotation) < 1e-2f,
            "a pose turned round as a whole keeps its turn on the body");

        // Saved on a body a quarter larger: every bone sits elsewhere, so the pose's positions don't fit.
        var larger = Body(1.25f);
        check(PoseImports.FromModel(body, File(larger, Posed(larger)), Rest(body)).OtherProportions &&
              !PoseImports.FromModel(larger, File(larger, Posed(larger)), Rest(larger)).OtherProportions,
            "a pose made on a body of other proportions is told apart");
    }

    private static void Local(Action<bool, string> check)
    {
        var body = Body();
        var posed = Posed(body);
        var same = PoseImports.FromLocal(body, body.Bones.Select((bone, i) => (bone.Name, posed[i], bone.Reference.Position)).Append(("iv_extra", MotionTransform.Identity, Vector3.Zero)));
        check(same.Moved.SetEquals(["n_hara"]) && !same.OtherProportions && same.Missing == 1 && Degrees(same.Local["j_te_l"].Rotation, posed[5].Rotation) < 1e-3f,
            "another clip's frame keeps its rotations, and its moves are judged against its own rest pose");
        var larger = Body(1.25f);
        var rest = Rest(larger);
        var other = PoseImports.FromLocal(body, larger.Bones.Select((bone, i) => (bone.Name, rest[i], bone.Reference.Position)));
        check(other.Moved.SetEquals(["n_hara"]) && other.OtherProportions, "a frame of a clip on another body moves only the body's place at rest, and its proportions differ");
    }

    private static void Keys(Action<bool, string> check)
    {
        var body = Body();
        var pose = PoseImports.FromModel(body, File(body, Posed(body)), Rest(body));
        var doc = new TimelineDocument(30, 30, null, [], 1)
        {
            Motion = [new("m1", MotionLayerKind.Pose, "P", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, [], [])],
            NextMotionKey = 2,
        };
        var rest = Rest(body);
        var index = MotionEvaluator.Index(body);
        MotionTransform? Own(string bone) => index.TryGetValue(bone, out var at) ? rest[at] with { Scale = new Vector3(1.1f) } : null;
        var keyed = PoseEdits.KeyPose(doc, "m1", 12, pose, ["n_hara", "j_ude_a_l", "j_nowhere"], true, Own);
        var key = keyed.Motion[0].Keys.Single();
        check(key.Frame == 12 && key.Bones.Count == 2 && key.Moved.SequenceEqual(["n_hara"]) &&
              Near(key.Bones["n_hara"].Position, pose.Local["n_hara"].Position) && Near(key.Bones["j_ude_a_l"].Position, rest[4].Position) &&
              Degrees(key.Bones["j_ude_a_l"].Rotation, pose.Local["j_ude_a_l"].Rotation) < 1e-3f && key.Bones["j_ude_a_l"].Scale == new Vector3(1.1f),
            "a pose keys its rotations, its positions where it moves bones, and leaves scale to the clip");
        var turned = PoseEdits.KeyPose(doc, "m1", 12, pose, ["n_hara"], false, Own).Motion[0].Keys.Single();
        check(turned.Moved.IsEmpty && Near(turned.Bones["n_hara"].Position, rest[1].Position), "without positions a pose only turns bones");

        string[] available = ["n_root", "n_hara", "j_kosi", "j_f_mayu_l", "j_sk_f_a_l", "j_kami_a", "j_te_l"];
        var leftOut = PoseMap.Groups.Where(group => group.Name is "Hair" or "Skirt");
        check(PoseEdits.PoseBones(available, null, leftOut).SequenceEqual(["n_hara", "j_kosi", "j_te_l"]) &&
              PoseEdits.PoseBones(available, ["j_te_l", "j_sk_f_a_l", "j_gone"], leftOut).SequenceEqual(["j_sk_f_a_l", "j_te_l"]),
            "the whole body leaves out the root nodes, the face and the chosen groups; selected bones are keyed as chosen");
    }

    private static void Trial(Action<bool, string> check)
    {
        var body = Body();
        var rest = Rest(body);
        var bent = PoseImports.FromModel(body, File(body, Posed(body)), rest);
        var standing = PoseImports.FromLocal(body, body.Bones.Select((bone, i) => (bone.Name, rest[i], bone.Reference.Position)));
        var doc = new TimelineDocument(30, 30, null, [], 1)
        {
            Motion = [new("m1", MotionLayerKind.Pose, "P", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, [], [])],
            NextMotionKey = 2,
        };
        var index = MotionEvaluator.Index(body);
        MotionTransform? Own(string bone) => index.TryGetValue(bone, out var at) ? rest[at] : null;
        var editor = new TimelineEditor(doc);
        var trial = new PoseTrial();
        // As the browser keys a click: over the document from before the last pick while it still shows that pick.
        void Pick(PoseImport pose, string path, string[] bones, int frame = 12)
        {
            var before = trial.Base(editor.Document, "m1", frame, out var replaces);
            var next = PoseEdits.KeyPose(before, "m1", frame, pose, bones, true, Own);
            if (replaces)
                editor.Amend(next);
            else
                editor.Commit(next);
            trial.Keyed(before, editor.Document, "m1", frame, path);
        }

        Pick(bent, "bent.pose", ["n_hara", "j_ude_a_l"]);
        Pick(standing, "standing.pose", ["n_hara"]);
        var key = editor.Document.Motion[0].Keys.Single();
        check(key.Bones.Count == 1 && Degrees(key.Bones["n_hara"].Rotation, rest[1].Rotation) < 1e-3f,
            "a second pick replaces the first, the bones only the first keyed included");
        check(trial.Replacing(editor.Document, "m1", 12) == "standing.pose" && trial.Replacing(editor.Document, "m1", 13) == null &&
              trial.Replacing(editor.Document, "m2", 12) == null, "a pick can be replaced only in its layer at its frame");
        check(editor.History.UndoCount == 1 && editor.Undo() && ReferenceEquals(editor.Document, doc),
            "picks replacing each other are one undo step, back to before the first");

        editor.Redo();
        editor.Commit(PoseEdits.KeyPose(editor.Document, "m1", 20, bent, ["j_kosi"], false, Own));
        Pick(bent, "bent.pose", ["j_ude_a_l"]);
        var kept = editor.Document.Motion[0].Keys.Single(k => k.Frame == 12);
        check(kept.Bones.ContainsKey("n_hara") && kept.Bones.ContainsKey("j_ude_a_l") && editor.History.UndoCount == 3,
            "after another edit the next pick keys over the last one, as an undo step of its own");

        var clicked = new TimelineEditor(doc);
        clicked.SelectLayer("m1");
        clicked.Playhead = 20;
        check(PoseTrial.Place(clicked, null) is { Frame: 20 } && PoseTrial.Place(clicked, ("m1", 12)) is { Frame: 12 },
            "a pose is keyed at the frame it was clicked at, wherever the playhead went while it was read");
        clicked.ClearSelection();
        check(PoseTrial.Place(clicked, null) == null && PoseTrial.Place(clicked, ("m1", 12)) is { Layer.Key: "m1" },
            "and in the layer it was clicked for, whatever is selected since");
        clicked.Commit(MotionEdits.Remove(clicked.Document, "m1"));
        check(PoseTrial.Place(clicked, ("m1", 12)) == null, "a pick whose layer is gone keys nowhere");

        var history = new TimelineHistory(doc);
        var keyed = PoseEdits.KeyPose(doc, "m1", 12, bent, ["n_hara"], true, Own);
        history.Amend(keyed);
        check(history.UndoCount == 1 && history.Undo() && ReferenceEquals(history.Current, doc), "amending with no step to fold into makes one");
    }

    private static void Library(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "InstantEditPoseLibrary-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Make(string relative, string text = "{}")
            {
                var path = Path.Combine(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                System.IO.File.WriteAllText(path, text);
            }
            Make("Pack A/Pack A.png");
            Make("Pack A/x.pose");
            Make("Pack A/y.pose");
            Make("Pack A/y.jpg");
            Make("Lone/only.png");
            Make("Lone/p.pose");
            Make("solo/z.pose");
            Make("[Tag] Last/w.pose");
            Make("top.pose");
            Make("notes.txt");

            var top = PoseLibrary.List(root, CancellationToken.None);
            check(top.Select(entry => entry.Name).SequenceEqual(["Lone", "Pack A", "solo", "[Tag] Last", "top"]) &&
                  top.Take(4).All(entry => entry.Folder) && !top[4].Folder,
                "a folder lists its folders, then its poses, each in name order and brackets last");
            check(top[0].Own?.EndsWith("only.png") == true && top[1].Own?.EndsWith("Pack A.png") == true && top[2].Own == null,
                "a folder's picture is the image named like it, or the only one in it");
            var pack = PoseLibrary.List(Path.Combine(root, "Pack A"), CancellationToken.None);
            check(pack.Count == 2 && pack[0].Own == null && pack[0].Shared?.EndsWith("Pack A.png") == true && pack[1].Own?.EndsWith("y.jpg") == true,
                "a pose shows the image named like it, else its folder's");
            check(pack[1].Files.SequenceEqual([pack[1].Path, pack[1].Own!]) && pack[0].Files.SequenceEqual([pack[0].Path]) &&
                  top[1].Files.SequenceEqual([top[1].Path]) &&
                  (pack[1] with { Path = Path.Combine(root, "Pack A", "Pack A.pose"), Name = "Pack A", Own = pack[1].Shared }).Files.Count == 1,
                "a pose's own picture goes to the Recycle Bin with it, its folder's stays");
            check(PoseLibrary.Search(root, "Y", 10, CancellationToken.None).Select(entry => entry.Name).SequenceEqual(["y"]) &&
                  PoseLibrary.Search(root, "pack", 10, CancellationToken.None) is [{ Folder: true, Name: "Pack A" }] &&
                  PoseLibrary.Search(root, ".pose", 10, CancellationToken.None).Count == 0 &&
                  PoseLibrary.Search(root, "o", 2, CancellationToken.None).Count == 2,
                "a search finds folders and poses below by name, up to its limit");
            var packA = Path.Combine(root, "Pack A");
            check(PoseLibrary.SearchAll([root, packA.ToUpperInvariant(), Path.Combine(root, "gone")], "y", 10, CancellationToken.None)
                      .Select(entry => entry.Name).SequenceEqual(["y"]) &&
                  PoseLibrary.SearchAll([Path.Combine(root, "Lone"), root], "p", 3, CancellationToken.None).Select(entry => entry.Path.ToLowerInvariant()).Distinct().Count() == 3,
                "a search over every library folder lists a pose once when one folder is inside another, and repeats take no places");
            check(PoseLibrary.Roots([root, Path.Combine(root, "gone")], CancellationToken.None) is [{ Folder: true }, { Name: "gone", Own: null }],
                "a library folder that is gone stays listed");

            // A copy keeps its old write time but is made when it arrives: that counts.
            void Dated(string relative, int made, int written)
            {
                var path = Path.Combine(root, relative);
                System.IO.File.SetCreationTimeUtc(path, new DateTime(made, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                System.IO.File.SetLastWriteTimeUtc(path, new DateTime(written, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            }
            Make("Pack A/q.pose");
            Dated("Pack A/x.pose", 2020, 2020);
            Dated("Pack A/y.pose", 2021, 2024);
            Dated("Pack A/q.pose", 2025, 2019);
            var dated = PoseLibrary.List(Path.Combine(root, "Pack A"), CancellationToken.None);
            check(PoseLibrary.Sorted(dated, true).Select(entry => entry.Name).SequenceEqual(["q", "y", "x"]) &&
                  PoseLibrary.Sorted(dated, false).Select(entry => entry.Name).SequenceEqual(["q", "x", "y"]),
                "newest first goes by when a pose was made or written, whichever is later; by name otherwise");
            var mixed = PoseLibrary.Sorted(PoseLibrary.List(root, CancellationToken.None), true);
            check(mixed.Take(4).All(entry => entry.Folder) && !mixed[4].Folder, "folders come before poses in either order");
        }
        finally
        {
            Directory.Delete(root, true);
        }
        // Moving a real file would leave it in your Recycle Bin, so only the refusal is checked here.
        var gone = InstantEdit.Services.RecycleBin.MoveAsync(Path.Combine(root, "gone.pose"));
        check(((IAsyncResult)gone).AsyncWaitHandle.WaitOne(5000) && gone.Exception?.InnerException is FileNotFoundException,
            "a pose that is gone can't be moved to the Recycle Bin, and says so");
        check(PoseLibrary.EmbeddedImage(Json("""{"Base64Image":"AQID","Bones":{}}""", bom: true)) is [1, 2, 3] &&
              PoseLibrary.EmbeddedImage(Json("""{"Base64Image":""}""")) == null &&
              PoseLibrary.EmbeddedImage(Json("""{"Base64Image":"not base64!"}""")) == null &&
              PoseLibrary.EmbeddedImage(Json("not a pose")) == null,
            "a pose file's own picture is read, and none is found in one without");
    }

    private sealed class Tile : IDisposable
    {
        public bool Gone;
        public void Dispose() => Gone = true;
    }

    /// <summary>The pose browser's tile pictures: how many load at once, tiles scrolled away meanwhile, what is let go, and huge pictures.</summary>
    private static void Tiles(Action<bool, string> check)
    {
        var loads = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<Tile?>>();
        var cache = new TileCache<Tile>((path, _) => loads.GetOrAdd(path, _ => new()).Task, 2, 2, 10);
        // A load starts on another thread, and is seen done a moment after its picture is there.
        static bool Soon(Func<bool> done) => SpinWait.SpinUntil(done, 5000);
        foreach (var path in new[] { "a", "b", "c" })
            cache.Get(path, false, 1);
        check(Soon(() => loads.Count == 2) && !loads.ContainsKey("c"), "tile pictures load two at a time");
        Tile first = new(), second = new(), third = new();
        loads["a"].SetResult(first);
        loads["b"].SetResult(second);
        check(Soon(() => cache.Get("c", false, 2) == null && loads.ContainsKey("c")), "tiles scrolled away while they load don't stop the others");
        loads["c"].SetResult(third);
        check(Soon(() => cache.Get("c", false, 3) == third) && cache.Get("a", false, 3) == first, "a picture shows once loaded, also one loaded out of view");
        cache.Get("d", true, 20);
        check(second.Gone && !first.Gone && !third.Gone, "past the kept pictures the one drawn longest ago goes");
        cache.Clear();
        var late = new Tile();
        check(Soon(() => loads.ContainsKey("d")) && first.Gone && third.Gone, "clearing lets go of every picture");
        loads["d"].SetResult(late);
        check(Soon(() => late.Gone), "a picture still loading at a clear goes once it is made");

        static byte[] Png(int width, int height)
        {
            using var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.L8>(width, height);
            using var file = new MemoryStream();
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, file);
            return file.ToArray();
        }
        check(!PoseLibrary.TooLarge(Png(PoseLibrary.MaximumImageSide, 2)) && PoseLibrary.TooLarge(Png(PoseLibrary.MaximumImageSide + 1, 1)) &&
              PoseLibrary.TooLarge(Png(1, PoseLibrary.MaximumImageSide + 1)) && PoseLibrary.TooLarge([1, 2, 3]),
            "a picture too large, or of a size that can't be read, is refused by its header");
    }

    /// <summary>Saving the pose at the playhead: the file Anamnesis writes, read back the same, under any language, written whole.</summary>
    private static void Saving(Action<bool, string> check, Action<Action, string> reject)
    {
        var body = Body();
        var model = MotionEvaluator.ModelSpace(body, Posed(body));
        model[3] = model[3] with { Scale = new Vector3(1.05f, .95f, 1) };
        var bones = body.Bones.Select((bone, i) => (bone.Name, model[i])).ToList();
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        byte[] bytes;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            bytes = PoseFiles.Write(bones);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
        var text = Encoding.UTF8.GetString(bytes);
        var back = PoseFiles.Parse(bytes);
        check(back.Bones.Count == body.Bones.Length && bones.All(pair => back.Bones[pair.Name] is var read &&
                  Near(read.Position, pair.Item2.Position, 1e-6f) && Degrees(read.Rotation, pair.Item2.Rotation) < 1e-3f &&
                  Near(read.Scale, pair.Item2.Scale, 1e-6f)),
            "a saved pose reads back as the same bones in model space");
        check(!System.Text.RegularExpressions.Regex.IsMatch(text, @"\d,\d") && text.Contains("0.4"),
            "a saved pose's numbers don't follow the system's language");
        using (var document = System.Text.Json.JsonDocument.Parse(bytes))
        {
            var root = document.RootElement;
            check(bytes[0] == (byte)'{' && root.GetProperty("FileExtension").GetString() == ".pose" &&
                  root.GetProperty("TypeName").GetString() == "Anamnesis Pose" && !root.TryGetProperty("FileVersion", out _) &&
                  root.GetProperty("Position").GetString() == "0, 0, 0" && root.GetProperty("Rotation").GetString() == "0, 0, 0, 1" &&
                  root.GetProperty("Scale").GetString() == "1, 1, 1" &&
                  root.EnumerateObject().Select(property => property.Name).SequenceEqual(["FileExtension", "TypeName", "Position", "Rotation", "Scale", "Bones"]),
                "a saved pose has Anamnesis's header, without a byte order mark");
        }
        reject(() => PoseFiles.Write([]), "a pose without bones is refused");

        check(PoseFiles.NameProblem("Sitting 2") == null && PoseFiles.NameProblem(" [Tag] bow ") == null,
            "an ordinary name is taken");
        check(new[] { "", "  ", "a/b", "a\\b", "what?", "a:b", "x*", "<x>", "a|b", "\"q\"", "end.", "CON", "nul", "com1" }
                .All(name => PoseFiles.NameProblem(name) != null),
            "a name with characters files can't have, or a device's name, is refused");

        var root2 = Path.Combine(Path.GetTempPath(), "InstantEditPoseSave-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root2);
        try
        {
            var path = PoseFiles.PathFor(root2, " Bow ");
            check(Path.GetFileName(path) == "Bow.pose", "a pose is named as typed, without the spaces around it");
            PoseFiles.Save(path, bytes);
            check(System.IO.File.ReadAllBytes(path).SequenceEqual(bytes) && Directory.GetFiles(root2).Length == 1,
                "a pose is written whole and leaves no other file");
            var other = PoseFiles.Write(bones.Take(2));
            PoseFiles.Save(path, other);
            check(System.IO.File.ReadAllBytes(path).SequenceEqual(other) && Directory.GetFiles(root2).Length == 1,
                "saving over a pose replaces it and leaves no other file");
            reject(() => PoseFiles.Save(Path.Combine(root2, "gone", "x.pose"), bytes), "a pose can't be saved into a folder that is gone");
            check(Directory.GetFiles(root2, "*", SearchOption.AllDirectories).Length == 1, "a failed save leaves nothing behind");
        }
        finally
        {
            Directory.Delete(root2, true);
        }
    }
}
