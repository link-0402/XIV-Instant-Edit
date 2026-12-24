using System.Numerics;
using InstantEdit.Services.ModelParts;
using InstantEdit.Services.Previews;
using InstantEdit.Ui.ModelParts;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Model parts, on made-up models: writing a model with parts retagged, split and removed, finding the same parts in another size, the
/// window's state, and the option groups and files each save makes.
/// </summary>
internal static partial class ModelPartsScenarios
{
    private const string Cloth = "/mt_c0201e0123_top_a.mtrl", Metal = "/mt_c0201e0123_top_b.mtrl";
    private const string GamePath = "chara/equipment/e0123/model/c0201e0123_top.mdl";

    public static void Run(string testRoot)
    {
        CheckReading();
        CheckRetagged();
        CheckRemoved();
        CheckSplit();
        CheckShapes();
        CheckRefused();
        CheckPieces();
        CheckOtherFiles();
        CheckDraft();
        CheckDraftToggles();
        CheckDraftPreview();
        CheckDraftRevisions();
        CheckOutline();
        CheckPick();
        CheckTexts();
        CheckSaves(Path.Combine(testRoot, "model-parts"));
    }

    // ── The model file ───────────────────────────────────────────────────────

    private static void CheckReading()
    {
        var file = new ModelPartsFile(Coat());
        Require(file.Parts.Select(part => (part.Mesh, part.Number, part.Triangles)).SequenceEqual([(0, 0, 4), (0, 1, 8), (1, 0, 4), (1, 1, 0)]),
            "model parts: every submesh of LOD 0 is a part, one without triangles too");
        Require(file.Parts[0].Material == Cloth && file.Parts[2].Material == Metal && file.Parts[1].Attributes.SequenceEqual(["atr_hij", "atr_tv_a"]),
            "model parts: a part knows its material and all its attributes");
    }

    private static void CheckRetagged()
    {
        var bytes = Coat(lods: 3);
        var file = new ModelPartsFile(bytes);
        var after = new ModelPartsFile(file.Write([.. file.Parts.Select(part => part.Number == 0
            ? All(part) with { Attributes = [.. part.Attributes, "atrx_belt"] } : All(part))]));
        Require(after.Parts.Select(part => string.Join('+', part.Attributes)).SequenceEqual(["atrx_belt", "atr_hij+atr_tv_a", "atrx_belt", ""]),
            "model parts: a new tag joins the ones a part has");
        Require(after.Attributes.SequenceEqual(["heels_offset_a", "atr_hij", "atr_tv_a", "atrx_belt"]), "model parts: attributes keep their order, new ones go last");
        Require(Drawn(after).SequenceEqual(Drawn(file)), "model parts: tagging leaves the geometry alone");
        Require(after.Geometry(0).Positions.SequenceEqual(file.Geometry(0).Positions), "model parts: a mesh that keeps its parts keeps all its vertices");
        Require(ModelInfoOf(after) == (1, 1), "model parts: the written model has one level of detail");
        var again = file.Write([.. file.Parts.Select(All)]);
        Require(new ModelPartsFile(again).Write([.. file.Parts.Select(All)]).AsSpan().SequenceEqual(again), "model parts: writing a written model again changes nothing");
        // The bones a part follows, its box and the material stay readable by the other readers.
        Require(InstantEdit.Services.NeckSeam.SkinModel.Read(again) is { Meshes.Count: 2 } && new InstantEdit.Services.BodyParts.BodyPartModel(again).Bones.SequenceEqual(["j_kosi", "j_mune_l"]),
            "model parts: the other model readers read a written model");
    }

    private static void CheckRemoved()
    {
        var file = new ModelPartsFile(Coat());
        var part = new ModelPartsFile(file.Write([All(file.Parts[0]), All(file.Parts[2]), All(file.Parts[3])]));
        Require(Drawn(part).SequenceEqual(Drawn(file, file.Parts[0], file.Parts[2])) && part.Geometry(0).Positions.Length == 4,
            "model parts: a removed part goes with the vertices only it used");
        Require(part.Attributes.SequenceEqual(["heels_offset_a"]), "model parts: a toggle only removed parts had goes, a heels offset stays");
        var mesh = new ModelPartsFile(file.Write([All(file.Parts[0]), All(file.Parts[1])]));
        Require(mesh.Mesh.Materials.SequenceEqual([Cloth]) && mesh.Parts.Count == 2, "model parts: a mesh without parts goes, and its material");
        var second = new ModelPartsFile(file.Write([All(file.Parts[2])]));
        Require(second.Mesh.Materials.SequenceEqual([Metal]) && second.Parts.Single().Material == Metal && Drawn(second).SequenceEqual(Drawn(file, file.Parts[2])),
            "model parts: the mesh after a removed one keeps its own material");
        Require(Refuses(() => file.Write([])) && Refuses(() => file.Write([All(file.Parts[3])])), "model parts: a model without any triangles isn't written");
    }

    private static void CheckSplit()
    {
        var file = new ModelPartsFile(Coat());
        var pieces = ModelPieces.Split(file.Geometry(0), file.Parts[1].Corners);
        Require(pieces.Count == 2 && pieces.All(piece => piece.Length == 4), "model parts: a part splits into its loose pieces");
        var split = new ModelPartsFile(file.Write([All(file.Parts[0]), .. pieces.Select((piece, i) =>
            new ModelPartWrite(0, 1, piece, i == 0 ? file.Parts[1].Attributes : [])), All(file.Parts[2])]));
        Require(split.Parts.Select(part => (part.Mesh, part.Number, part.Triangles, part.Attributes.Count)).SequenceEqual([(0, 0, 4, 0), (0, 1, 4, 2), (0, 2, 4, 0), (1, 0, 4, 0)]),
            "model parts: each piece is a part of its own, with its own tags");
        Require(Drawn(split).SequenceEqual(Drawn(file)), "model parts: splitting moves nothing");
    }

    private static void CheckShapes()
    {
        // The shape draws the second belt piece's first corner at another of its vertices, and one corner of the part before it.
        var file = new ModelPartsFile(Coat(shapes: [("shpx_waist", 0, [(1, 3), (24, 11)]), ("shpx_metal", 1, [(0, 2)])]));
        var pieces = ModelPieces.Split(file.Geometry(0), file.Parts[1].Corners);
        var second = pieces.First(piece => file.Parts[1].Corners[piece[0] * 3] == 8);
        var turned = new ModelPartsFile(file.Write([new ModelPartWrite(0, 1, second, []), All(file.Parts[0])]));
        var waist = turned.Mesh.Shapes[0].Meshes.Single();
        Require(waist.Indices.SequenceEqual([0, 13]) && turned.Geometry(0).Positions[waist.Vertices[0]] == file.Geometry(0).Positions[11] &&
                turned.Geometry(0).Positions[waist.Vertices[1]] == file.Geometry(0).Positions[3],
            "model parts: a shape follows its corners when parts move");
        Require(turned.Mesh.Shapes.Select(shape => (shape.Name, shape.Meshes.Count)).SequenceEqual([("shpx_waist", 1), ("shpx_metal", 0)]),
            "model parts: a shape whose mesh is gone keeps its name and changes nothing");
        var kept = new ModelPartsFile(file.Write([.. file.Parts.Select(All)]));
        Require(kept.Mesh.Shapes.SelectMany(shape => shape.Meshes).Select(mesh => string.Join(',', mesh.Indices.Concat(mesh.Vertices))).SequenceEqual(["1,24,3,11", "0,2"]),
            "model parts: shapes of a model that keeps its parts stay as they are");
    }

    private static void CheckRefused()
    {
        string? Problem(Action<byte[]> change)
        {
            var bytes = Coat();
            change(bytes);
            try { _ = new ModelPartsFile(bytes); }
            catch (NotSupportedException e) { return e.Message; }
            return null;
        }
        var strings = 68 + 2 * 136;
        var header = strings + 8 + BitConverter.ToInt32(Coat(), strings + 4);
        Require(Problem(_ => { }) is null, "model parts: the test model itself is read");
        Require(Problem(bytes => bytes[0] = 5) is not null, "model parts: a model from before Dawntrail is refused");
        Require(Problem(bytes => bytes[66] = 1) is not null, "model parts: edge geometry is refused");
        Require(Problem(bytes => bytes[header + 43] = 1) is not null, "model parts: neck morphs are refused");
        Require(Problem(bytes => bytes[header + 56 + 18] = 1) is not null, "model parts: meshes outside the usual range are refused");
        Require(Refuses(() => _ = new ModelPartsFile(Coat()[..^40])), "model parts: a cut-off model is refused");
        var file = new ModelPartsFile(Coat());
        Require(Refuses(() => file.Write([new ModelPartWrite(0, 0, null, [.. Enumerable.Range(0, 32).Select(i => $"atrx_{i}")])])),
            "model parts: more than 32 attributes are refused");
    }

    // ── Pieces and other files ───────────────────────────────────────────────

    private static void CheckPieces()
    {
        var many = new ModelPartsFile(BodyPartScenarios.Build([Blocks(Cloth, [.. Enumerable.Range(0, 30).Select(i => new Vector3(i, 0, 0))])]));
        var pieces = ModelPieces.Split(many.Geometry(0), many.Parts[0].Corners);
        Require(pieces.Count == ModelPieces.MaxPieces && pieces.Sum(piece => piece.Length) == 120 && pieces.SelectMany(piece => piece).Distinct().Count() == 120,
            "model parts: a split makes 24 parts at most and loses no triangle");
        Require(pieces.Count(piece => piece.Length == 28) == 1, "model parts: pieces past that stay with the nearest one");
    }

    private static void CheckOtherFiles()
    {
        var file = new ModelPartsFile(Coat());
        // Another race's file of a larger size, with its parts cut differently: the belt's two pieces and the coat are one submesh.
        var other = new ModelPartsFile(BodyPartScenarios.Build([
            Merged("/mt_c0101e0123_top_a.mtrl", 1.1f, new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(2, 0, 0)),
            Blocks("/mt_c0101e0123_top_b.mtrl", 1.1f, [new Vector3(0, 1, 0)])]));
        var writes = file.Parts.Select(All).ToList();
        Require(ModelPieces.Same(file, writes, other) is null, "model parts: nothing changes in other files without an edit");

        // Only the belt piece at x = 2 goes, and the metal gets a toggle.
        var pieces = ModelPieces.Split(file.Geometry(0), file.Parts[1].Corners);
        var near = pieces.First(piece => file.Parts[1].Corners[piece[0] * 3] == 4);
        writes = [writes[0], new ModelPartWrite(0, 1, near, file.Parts[1].Attributes), writes[2] with { Attributes = ["atrx_metal"] }, writes[3]];
        var same = ModelPieces.Same(file, writes, other);
        Require(same is not null, "model parts: the same pieces are found in another race's larger file");
        var after = new ModelPartsFile(other.Write(same!));
        Require(after.Parts.Select(part => part.Triangles).SequenceEqual([8, 4]) && after.Geometry(0).Positions.Max(position => position.X) < 2 &&
                after.Parts[1].Attributes.SequenceEqual(["atrx_metal"]),
            "model parts: of two alike pieces, the one at the same place goes, and the toggle is there");
        var without = new ModelPartsFile(BodyPartScenarios.Build([Blocks(Cloth, [new Vector3(0, 0, 0), new Vector3(1, 0, 0)]), Blocks(Metal, [new Vector3(0, 1, 0)])]));
        Require(ModelPieces.Same(file, [writes[0], writes[2], writes[3]], without) is null, "model parts: a file without a piece the edit removes is left alone");
    }

    // ── The window's state ───────────────────────────────────────────────────

    private static ModelPartsDraft Draft(string? regular = "atr_tv_", string? problem = null, params string[] taken)
        => new(new ModelPartsFile(Coat()), [new ModelToggle("atr_tv_a", "Sleeves", true, true)], regular, problem, taken);

    private static void CheckDraft()
    {
        var draft = Draft();
        Require(draft.Parts.Select(part => part.Id).SequenceEqual(["0.0", "0.1", "1.0"]) && !draft.Changed, "model parts window: parts without triangles aren't listed");
        var parts = draft.Parts.ToList();
        draft.Click(parts[0], add: false);
        draft.Click(parts[1], add: true);
        Require(draft.Selection.Count == 2, "model parts window: Ctrl+click adds to the selection");
        draft.Click(parts[1], add: false);
        Require(draft.Selection.Single().Id == "0.1" && draft.CanSplit && draft.Pieces(parts[1]) == 2, "model parts window: a click selects one part");
        draft.Split();
        Require(draft.Parts.Select(part => part.Id).SequenceEqual(["0.0", "0.1a", "0.1b", "1.0"]) && draft.Selection.Count == 2 && !draft.CanSplit,
            "model parts window: a split part becomes lettered pieces, which stay selected");
        Require(draft.Changed && draft.Writes().Count == 5 && draft.Corners(draft.Selection[0]).Length == 12, "model parts window: a split is something to save");
        draft.Click(draft.Selection[0], add: false);
        draft.Remove();
        Require(draft.SelectionRemoved && draft.Writes().Count == 4, "model parts window: a removed part isn't written");
        draft.Undo();
        Require(!draft.SelectionRemoved && draft.CanRedo && draft.Writes().Count == 5, "model parts window: undo brings it back");
        draft.Redo();
        draft.Restore();
        Require(draft.Writes().Count == 5 && !draft.CanRedo, "model parts window: Restore brings it back too, and ends redo");
        draft.Select(draft.Parts);
        Require(draft.RemoveProblem is not null, "model parts window: the last part can't go");
        while (draft.CanUndo)
            draft.Undo();
        Require(!draft.Changed && draft.Selection.Count == 2, "model parts window: undoing everything leaves nothing to save");
    }

    private static void CheckDraftToggles()
    {
        var draft = Draft(taken: ["atrx_belt", "atr_tv_c"]);
        Require(draft.Toggles.Single() is { Name: "Sleeves", New: false } && draft.AutoHides(draft.Parts.ElementAt(1)) is not null &&
                draft.AutoHides(draft.Parts.First()) is null, "model parts window: toggles and the game's own tags are told apart");
        Require(draft.ToggleProblem is not null, "model parts window: a toggle needs a selected part");
        Require(string.Concat(draft.FreeLetters) == "bdefghij", "model parts window: a letter the model or the mod uses isn't offered");
        Require(draft.CustomTag(" Big Belt! ") == "atrx_big_belt" && draft.CustomTag("Belt") == "atrx_belt_2" && draft.CustomTag("帯") == "atrx_toggle" &&
                draft.CustomTag(new string('x', 50)).Length == 30, "model parts window: a name gives a tag the game takes, and none twice");
        Require(draft.NameProblem(" ") is not null && draft.NameProblem("sleeves") is not null && draft.NameProblem("Belt") is null,
            "model parts window: a toggle needs a name of its own");
        draft.Select([draft.Parts.First()]);
        draft.AddToggle("Belt", null, on: false);
        draft.AddToggle("Collar", 'b', on: true);
        Require(draft.Parts.First().Attributes.SequenceEqual(["atrx_belt_2", "atr_tv_b"]) && draft.SavedToggles.Select(toggle => (toggle.Tag, toggle.On, toggle.New))
            .SequenceEqual([("atr_tv_a", true, false), ("atrx_belt_2", false, true), ("atr_tv_b", true, true)]), "model parts window: new toggles tag the selected parts");
        draft.UseToggle(draft.Toggles[0]);
        Require(draft.PartsOf(draft.Toggles[0]).Count() == 2, "model parts window: a part can join a toggle the model has");
        draft.TakeOff(draft.Parts.First(), draft.Toggles[2]);
        Require(draft.Toggles.Select(toggle => toggle.Tag).SequenceEqual(["atr_tv_a", "atrx_belt_2"]), "model parts window: a toggle without parts goes");
        draft.SetOn(draft.Toggles[1], true);
        Require(draft.Toggles[1].On, "model parts window: a toggle's default can change");
        draft.DeleteToggle(draft.Toggles[0]);
        Require(draft.Parts.All(part => !part.Attributes.Contains("atr_tv_a")) && draft.Parts.ElementAt(1).Attributes.SequenceEqual(["atr_hij"]),
            "model parts window: a deleted toggle leaves its parts always on, and the game's tags alone");
        Require(Draft(regular: null).FreeLetters.Count == 0 && Draft(regular: null).RegularProblem is not null && Draft(problem: "No").FreeLetters.Count == 0,
            "model parts window: hair, and a mod with toggles of its own, get custom toggles only");
    }

    private static void CheckDraftPreview()
    {
        var draft = Draft();
        Require(draft.PreviewWrites() is null, "model parts window: nothing is previewed without a change");
        draft.Select([draft.Parts.First()]);
        draft.AddToggle("Belt", null, on: true);
        Require(draft.PreviewWrites() is null, "model parts window: a toggle alone changes nothing on the character");
        draft.SetHidden(draft.Parts.Last(), true);
        Require(draft.PreviewWrites() is { Count: 3 } shown && shown[0].Attributes.Count == 0 && draft.Writes().Count == 4,
            "model parts window: a hidden part is missing from the preview only, and a new toggle isn't in it");
        draft.SetHidden(draft.Parts.Last(), false);
        draft.DeleteToggle(draft.Toggles[0]);
        Require(draft.PreviewWrites() is { Count: 4 }, "model parts window: a deleted toggle shows its parts");

        // Every part hidden, and one removed with the rest hidden.
        int Triangles(ModelPartsDraft open) => open.PreviewWrites() is { } writes ? new ModelPartsFile(open.File.Write(writes)).Parts.Sum(part => part.Triangles) : -1;
        draft = Draft();
        foreach (var part in draft.Parts.ToList())
            draft.SetHidden(part, true);
        Require(Triangles(draft) == 1, "model parts window: with every part hidden the preview isn't the whole model");
        draft.SetHidden(draft.Parts.First(), false);
        draft.Select([draft.Parts.First()]);
        draft.Remove();
        Require(Triangles(draft) == 1, "model parts window: a removed part doesn't come back when the rest is hidden");

        // A toggle taken off one of its two parts.
        draft = Draft();
        draft.Select([draft.Parts.ElementAt(1)]);
        draft.Split();
        Require(draft.PreviewWrites() is null, "model parts window: a split alone changes nothing on the character");
        draft.TakeOff(draft.Parts.ElementAt(1), draft.Toggles[0]);
        Require(draft.PreviewWrites() is { Count: 5 } split && split[1].Attributes.SequenceEqual(["atr_hij"]) && split[2].Attributes.Contains("atr_tv_a"),
            "model parts window: a part taken out of a toggle shows, the toggle's other part keeps it");
    }

    private static void CheckDraftRevisions()
    {
        var draft = Draft();
        var (shown, edited) = (draft.Revision, draft.EditRevision);
        draft.SetHidden(draft.Parts.First(), true);
        Require(draft.Revision > shown && draft.EditRevision == edited, "model parts window: hiding a part changes what is shown, not what is saved");
        draft.Select([draft.Parts.Last()]);
        draft.Remove();
        var removed = draft.EditRevision;
        draft.Undo();
        var undone = draft.EditRevision;
        draft.Redo();
        Require(removed > edited && undone > removed && draft.EditRevision > undone, "model parts window: an edit, its undo and its redo each change what is saved");
    }

    // ── On the character ─────────────────────────────────────────────────────

    private static void CheckOutline()
    {
        // A square of two triangles that share no vertex, as at a UV seam.
        Vector3[] square = [new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 0, 0), new(1, 1, 0), new(0, 1, 0)];
        var outline = new ModelPartsOutline(square, [0, 1, 2, 3, 4, 5]);
        var lines = outline.Lines(square, new Vector3(0.5f, 0.5f, 5));
        Require(lines.Count == 4 && !lines.Any(line => (line.To - line.From).Length() > 1.1f), "model parts outline: the edge two triangles share isn't a border, across a UV seam too");
        Vector3[] folded = [.. square];
        folded[5] = new Vector3(0.6f, 0.4f, -1);
        Require(outline.Lines(folded, new Vector3(3, -2, 0.5f)).Count == 5, "model parts outline: a fold that turns away from the camera is drawn, in the pose's shape");
        folded[5] = new Vector3(float.NaN);
        Require(outline.Lines(folded, new Vector3(0.5f, 0.5f, 5)).Count is 2 or 3, "model parts outline: a vertex without a place draws nothing");

        // A closed box has no border: only its silhouette shows, six edges from a corner.
        Vector3[] box = [.. Enumerable.Range(0, 8).Select(i => new Vector3(i & 1, i >> 1 & 1, i >> 2))];
        int[] faces = [0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4, 2, 6, 7, 2, 7, 3, 0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5];
        Require(new ModelPartsOutline(box, faces).Lines(box, new Vector3(9, 9, 9)).Count == 6, "model parts outline: a closed part shows its silhouette");

        // Single triangles, each with three borders.
        var many = Enumerable.Range(0, 2000).SelectMany(i => new[] { new Vector3(i, 0, 0), new Vector3(i + 0.5f, 0, 0), new Vector3(i, 1, 0) }).ToArray();
        lines = new ModelPartsOutline(many, [.. Enumerable.Range(0, many.Length)]).Lines(many, Vector3.UnitZ);
        Require(lines.Count == ModelPartsOutline.MaxLines && lines[^1].From.X > 1990, "model parts outline: a long outline is thinned out over the whole part");
    }

    private static void CheckPick()
    {
        var draft = Draft();
        var parts = draft.Parts.Select(part => (part, draft.Corners(part))).ToList();
        Vector3[]? Posed(DraftPart part) => draft.File.Geometry(part.Mesh).Positions;
        // From the side, through the second belt piece, the first, and the body.
        var (origin, direction) = (new Vector3(5, 0.02f, 0.02f), -Vector3.UnitX);
        Require(ModelPartsOutline.Hit(parts, Posed, origin, direction)?.Id == "0.1" && ModelPartsOutline.Hit(parts.Where(part => part.part.Id != "0.1"), Posed, origin, direction)?.Id == "0.0",
            "model parts pick: the nearest part under the mouse is hit, and one that isn't drawn never");
        Require(ModelPartsOutline.Hit(parts, Posed, origin with { Y = 3 }, direction) is null && ModelPartsOutline.Hit(parts, _ => null, origin, direction) is null,
            "model parts pick: beside the model there is nothing");
    }

    private static void CheckTexts()
    {
        var problems = new[] { ModelPartsViews.SaveProblem(false, true, false), ModelPartsViews.SaveProblem(true, true, false), ModelPartsViews.SaveProblem(true, false, false) };
        Require(problems.All(problem => problem is not null) && ModelPartsViews.SaveProblem(true, false, true) is null,
            "model parts window: a save waits for a change and for the other models, and stops when they can't be read");
        Require(ModelPartsViews.NewGroupName("Coat", ["coat variants", "Coat variants 2"]) == "Coat variants 3", "model parts window: a new group gets a name no group has");
    }

    // ── The models ───────────────────────────────────────────────────────────

    /// <summary> A coat: its body and a two-piece belt in one mesh, metal and a part without triangles in another. </summary>
    private static byte[] Coat(int lods = 1, IReadOnlyList<(string, int, (int, int)[])>? shapes = null, float size = 1)
        => BodyPartScenarios.Build([
            Blocks(Cloth, size, [new Vector3(0, 0, 0)], [new Vector3(1, 0, 0), new Vector3(2, 0, 0)]) with { Masks = [0, 0b110] },
            Blocks(Metal, size, [new Vector3(0, 1, 0)], []) with { Masks = [0, 0] },
        ], ["heels_offset_a", "atr_hij", "atr_tv_a"], lods, ["j_kosi", "j_mune_l"], shapes);

    private static BodyPartScenarios.Mesh Blocks(string material, params Vector3[][] submeshes) => Blocks(material, 1, submeshes);

    /// <summary> A tetrahedron at each place, all with the same UVs; a submesh per list. </summary>
    private static BodyPartScenarios.Mesh Blocks(string material, float size, params Vector3[][] submeshes)
    {
        var vertices = new List<BodyPartScenarios.Vertex>();
        var parts = new List<int[]>();
        foreach (var places in submeshes)
        {
            var indices = new List<int>();
            foreach (var place in places)
            {
                var at = vertices.Count;
                foreach (var corner in new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
                    vertices.Add(new BodyPartScenarios.Vertex((place + corner * 0.1f) * size, new Vector2(corner.X, corner.Y), place.X > 0 ? "j_mune_l" : "j_kosi"));
                indices.AddRange([at, at + 1, at + 2, at, at + 1, at + 3, at, at + 2, at + 3, at + 1, at + 2, at + 3]);
            }
            parts.Add([.. indices]);
        }
        return new BodyPartScenarios.Mesh(material, vertices, parts);
    }

    private static BodyPartScenarios.Mesh Merged(string material, float size, params Vector3[] places) => Blocks(material, size, [places]);

    private static ModelPartWrite All(ModelPart part) => new(part.Mesh, part.Number, null, part.Attributes);

    /// <summary> Where each corner of the parts is, in order. </summary>
    private static List<Vector3> Drawn(ModelPartsFile file, params ModelPart[] parts)
        => [.. (parts.Length == 0 ? file.Parts : parts).Where(part => part.Triangles > 0)
            .SelectMany(part => part.Corners.Select(vertex => file.Geometry(part.Mesh).Positions[vertex])).OrderBy(p => p.X).ThenBy(p => p.Y).ThenBy(p => p.Z)];

    private static (int Lods, int Meshes) ModelInfoOf(ModelPartsFile file)
    {
        var bytes = file.Write([.. file.Parts.Select(All)]);
        return (bytes[64], BitConverter.ToInt32(bytes, 44) == 0 && BitConverter.ToInt32(bytes, 20) == 0 ? 1 : 0);
    }

    private static bool Refuses(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or InvalidOperationException or ArgumentException) { return true; }
        return false;
    }
}
