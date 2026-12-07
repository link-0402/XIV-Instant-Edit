using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;

/// <summary>
/// A penetration layer's stroke sounds: one hit at the deepest point of each stroke of at least 1 cm, read from the clip and the
/// partner track, placed on the sound lane as the layer's own sounds that don't move, copy or delete on their own.
/// </summary>
internal static class StrokeSoundsFixture
{
    private static readonly Guid Partner = new("8b1f0d64-5c2e-4a97-b3d1-2e6f9c07a4b8");
    private const string Clip = "chara/human/c0101/animation/a0001/bt_common/emote/pose01_loop.pap";
    private const string Ring = "sound/test/ring.scd";
    private const string Bell = "sound/test/bell.scd";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Peaks(check);
        Placing(check);
        Depths(check);
        Hits(check);
        Editing(check);
        Records(check, reject);
    }

    private static void Peaks(Action<bool, string> check)
    {
        float[] Frames(int count) => [.. Enumerable.Range(0, count).Select(i => (float)i)];
        float[] Wave(int count, float middle, float swing, float phase = 0) =>
            [.. Enumerable.Range(0, count).Select(i => middle + swing * MathF.Sin(2 * MathF.PI * i / 30 + phase))];

        // Shallowest on the first sample, deepest 15 samples on.
        const float rising = -MathF.PI / 2;
        var inside = PenetrationStrokes.Peaks(Frames(91), Wave(91, .03f, .02f, rising), false, false);
        check(inside is [15, 45, 75], $"strokes that never come out count once each, on their deepest sample ({string.Join(",", inside)})");
        check(PenetrationStrokes.Peaks(Frames(91), Wave(91, .03f, .004f, rising), false, false).IsEmpty, "moves under 1 cm make no stroke");
        var ranged = Wave(91, .03f, .02f, rising);
        for (var i = 0; i < ranged.Length; i++)
            if (i is < 30 or > 60)
                ranged[i] = float.NaN;
        check(PenetrationStrokes.Peaks(Frames(91), ranged, false, false) is [45], "only strokes inside the layer count");
        check(PenetrationStrokes.Peaks(Frames(7), [0, .02f, .03f, .03f, .03f, .01f, 0], false, false) is [2], "a held deepest point plays where it is first reached");
        check(PenetrationStrokes.Peaks(Frames(7), [0, 0, .005f, .03f, .045f, .03f, .045f], false, false) is [4],
            "a dip under 1 cm doesn't start a new stroke");
        check(PenetrationStrokes.Peaks(Frames(9), [.05f, .02f, 0, .04f, .01f, .03f, 0, 0, 0], false, false) is [3, 5],
            "a stroke out to nothing and back counts, also from a shallow start");
        var seam = Wave(31, .03f, .02f, MathF.PI / 2);
        check(PenetrationStrokes.Peaks(Frames(31), seam, true, false).IsEmpty, "a stroke over a loop's seam doesn't count when the layer doesn't wrap");
        check(PenetrationStrokes.Peaks(Frames(31), seam, true, true) is [0], "a stroke over the seam of a layer that wraps counts once");
        var twice = PenetrationStrokes.Peaks(Frames(61), Wave(61, .03f, .02f, rising), true, true);
        check(twice is [15, 45],$"a wrapped loop counts each stroke once and doesn't read its last sample ({string.Join(",", twice)})");
    }

    private static void Placing(Action<bool, string> check)
    {
        check(PenetrationStrokes.Placed([5, 29], 3, 30, true) is [2, 8], "hits played later wrap round a looping clip");
        check(PenetrationStrokes.Placed([2, 20], -4, 30, true) is [16, 28], "hits played earlier wrap back round a looping clip");
        check(PenetrationStrokes.Placed([29, 30], 3, 30, false) is [30], "on a clip that doesn't loop they stay on it, once per frame");
        check(PenetrationStrokes.Placed([1, 10], -2, 30, false) is [0, 8], "earlier hits stop at the start");
    }

    private static void Depths(Action<bool, string> check)
    {
        // Receiving: his shaft straight along her canal, the tip a set depth past her opening.
        float Depth(int i) => .02f - .02f * MathF.Cos(2 * MathF.PI * i / 30);
        var her = Her(new Vector3(0, 1, .1f), new Vector3(0, .6f, .8f));
        var herClip = Still(her, 31);
        var track = Entering(herClip, 5, Depth);
        var receiving = Layer(new MotionPenetration(PenetrationRole.Receiving, PenetrationTarget.Vagina, Partner, Clip, 1), end: 20);
        var read = PenetrationStrokes.Depths(herClip, receiving, track, CancellationToken.None);
        check(read != null && Enumerable.Range(0, 21).All(i => MathF.Abs(read[i] - Depth(i)) < .001f) && float.IsNaN(read[25]),
            "a receiving layer reads how deep his shaft is past her opening, nothing outside the layer");
        check(PenetrationStrokes.Depths(herClip, receiving, Still1(), CancellationToken.None) == null, "a receiving layer can't read a giving side's track");

        // Giving: his straight shaft, its tip 20 cm in front of the body, and her opening moving along it.
        var his = His();
        var hisClip = Still(his, 31);
        var giving = Layer(new MotionPenetration(PenetrationRole.Giving, PenetrationTarget.Vagina, Partner, Clip, 1));
        var openings = Openings(31, 1, i => new Vector3(0, .95f, .2f - Depth(i)));
        var given = PenetrationStrokes.Depths(hisClip, giving, openings, CancellationToken.None);
        check(given != null && Enumerable.Range(0, 31).All(i => MathF.Abs(given[i] - Depth(i)) < .001f), "a giving layer reads how deep his shaft is past her opening");
        check(PenetrationStrokes.Depths(hisClip, giving, track, CancellationToken.None) == null, "a giving layer can't read a receiving side's track");
        var peaks = PenetrationStrokes.Peaks([.. Enumerable.Range(0, 31).Select(i => hisClip.Frame(i))], given!, false, false);
        check(peaks is [15], $"the strokes are where the shaft is deepest ({string.Join(",", peaks)})");
    }

    private static void Hits(Action<bool, string> check)
    {
        var doc = Doc(Sounded(Ring), Sound("t1", 40));
        var placed = StrokeHits.Place(doc, "m1", [10, 20, 30]);
        var hits = StrokeHits.Of(placed, "m1").ToList();
        check(hits.Count == 3 && hits.Select(ev => ev.Start).SequenceEqual([10, 20, 30]) && hits.All(ev => ev.Path == Ring && ev.HitsOf == "m1" && ev.Lane == TimelineLane.Sound),
            "a layer's hits go on the sound lane where its strokes are, playing its sound");
        check(ReferenceEquals(StrokeHits.Place(placed, "m1", [10, 20, 30]), placed), "hits already where they belong change nothing");
        var moved = StrokeHits.Place(placed, "m1", [12, 22]);
        check(StrokeHits.Of(moved, "m1").Select(ev => (ev.Key, ev.Start)).SequenceEqual(hits.Take(2).Select(ev => (ev.Key, ev.Start + 2))) && moved.Events.Length == 3,
            "hits placed again keep their keys in order; extra ones go and the user's sound stays");
        var unsounded = Doc(Sounded(null));
        check(ReferenceEquals(StrokeHits.Place(unsounded, "m1", [10]), unsounded), "a layer without a sound places nothing");

        var rung = MotionEdits.SetPenetration(placed, "m1", Penetration(new StrokeSound(Bell, 1)));
        var settled = StrokeHits.Settle(placed, rung);
        check(StrokeHits.Of(settled, "m1").All(ev => ev.Path == Bell && TimelineSoundKey.Of(ev)?.Sound == 1), "hits take the layer's new sound");
        var later = StrokeHits.Settle(placed, MotionEdits.SetPenetration(placed, "m1", Penetration(new StrokeSound(Ring, Timing: 3))));
        check(StrokeHits.Of(later, "m1").Select(ev => ev.Start).SequenceEqual([13, 23, 33]), "a later timing moves the hits by as much");
        var silent = StrokeHits.Settle(placed, MotionEdits.SetPenetration(placed, "m1", Penetration(null)));
        check(StrokeHits.Of(silent, "m1").Count() == 0 && silent.Events.Length == 1, "taking the sound off takes the hits off");
        check(StrokeHits.Settle(placed, placed with { Motion = [] }).Events.Length == 1, "hits go with their layer");
        check(ReferenceEquals(StrokeHits.Settle(doc, doc), doc), "a timeline without hits stays as it is");
    }

    private static void Editing(Action<bool, string> check)
    {
        var start = StrokeHits.Place(Doc(Sounded(Ring), Sound("t1", 40)), "m1", [10, 20]);
        var hit = StrokeHits.Of(start, "m1").First();
        check(!TimelineEdits.CanMove(hit) && TimelineEdits.CanEdit(hit) && !LipSyncLinks.CanAdd(start, hit), "a hit doesn't move on its own or get lips, but its sound can be edited");
        check(ReferenceEquals(TimelineEdits.Move(start, [hit.Key], 5), start) && ReferenceEquals(TimelineEdits.Delete(start, [hit.Key]), start),
            "a hit isn't moved or deleted on its own");
        TimelineEdits.Duplicate(start, [hit.Key], 3, out var copies);
        check(copies.IsEmpty, "a hit isn't duplicated");
        var replaced = TimelineEdits.Replace(start, hit with { Start = 15 });
        check(TimelineEdits.Find(replaced, hit.Key) is { Start: 10, HitsOf: "m1" }, "a hit's start stays where its layer put it");

        var editor = new TimelineEditor(start);
        editor.Select(hit.Key);
        check(!editor.CanDuplicateSelection && !editor.Copy(), "a hit can't be duplicated or copied");
        check(editor.DeleteSelection() && StrokeHits.Of(editor.Document, "m1").Count() == 0 && StrokeHits.SoundOf(editor.Document.Motion[0]) == null &&
              editor.Document.Events.Length == 1 && editor.History.UndoCount == 1, "deleting a hit takes every hit and the layer's sound off, as one undo step");
        editor.Undo();
        check(StrokeHits.Of(editor.Document, "m1").Count() == 2 && StrokeHits.SoundOf(editor.Document.Motion[0]) != null, "undo brings them back");

        // Hits placed on their strokes go in without an undo step, and redo stays.
        var picked = new TimelineEditor(Doc(Sounded(null)));
        picked.Commit(MotionEdits.SetPenetration(picked.Document, "m1", Penetration(new StrokeSound(Ring))));
        picked.Refresh(StrokeHits.Place(picked.Document, "m1", [5, 15]));
        check(StrokeHits.Of(picked.Document, "m1").Count() == 2 && picked.History.UndoCount == 1, "hits found after a sound is picked join the pick's undo step");
        picked.Undo();
        check(picked.Document.Events.IsDefaultOrEmpty && picked.History.RedoCount == 1, "undo takes the pick and its hits");
        picked.Refresh(picked.Document with { Length = picked.Document.Length });
        check(picked.History.RedoCount == 1, "a refresh keeps redo");
        picked.Redo();
        check(StrokeHits.Of(picked.Document, "m1").Count() == 2, "redo brings the pick back with the hits it had");
    }

    private static void Records(Action<bool, string> check, Action<Action, string> reject)
    {
        reject(() => MotionPenetrations.Validate(Penetration(new StrokeSound(Ring, Timing: PenetrationStrokes.MaxTiming + 1)), "Layer"),
            "a stroke sound timed further than 0.2 s doesn't read");
        reject(() => MotionPenetrations.Validate(Penetration(new StrokeSound("")), "Layer"), "a stroke sound without a file doesn't read");
        MotionPenetrations.Validate(Penetration(new StrokeSound(Ring, 2, Timing: -PenetrationStrokes.MaxTiming)), "Layer");
        var clamped = MotionEdits.SetPenetration(Doc(Sounded(null)), "m1", Penetration(new StrokeSound(Ring, Timing: 40)));
        check(StrokeHits.SoundOf(clamped.Motion[0])?.Timing == PenetrationStrokes.MaxTiming, "an edit keeps the timing in range");
        var withSound = Doc(Sounded(Ring));
        check(!ReferenceEquals(MotionEdits.SetPenetration(withSound, "m1", Penetration(new StrokeSound(Bell))), withSound), "a new sound is an edit");
        var pasted = LayerShare.Paste(Doc(), Sounded(Ring), 300, new WorkspaceKey(Guid.NewGuid()), out var created, out _);
        check(created.Length == 1 && MotionEdits.Find(pasted, created[0])?.Penetration is { Sound: null }, "a layer copied to another actor's clip leaves its sound behind");
        check(MotionPenetrations.Sounds(Sounded(Ring)) && !MotionPenetrations.Sounds(Sounded(null)) && !MotionPenetrations.Sounds(Sounded(Ring) with { Amount = 0 }),
            "a layer with a sound wants its partner's track, also without spread");

        // Edit again: the file holds plain sounds; the journal's frames make them the layer's again, with the file the save wrote.
        const string saved = "sound/instant_edit/ring_0a1b2c3d.scd";
        var read = Doc(Sounded(Ring), Sound("t1", 10, saved), Sound("t2", 20, saved), Sound("t3", 25, Ring));
        var relinked = StrokeHits.Relink(read, ImmutableDictionary<string, ImmutableArray<int>>.Empty.Add("m1", [10, 20]));
        check(StrokeHits.Of(relinked, "m1").Select(ev => ev.Key).SequenceEqual(["t1", "t2"]) && StrokeHits.SoundOf(relinked.Motion[0])?.Path == saved &&
              TimelineEdits.Find(relinked, "t3")!.HitsOf == null, "Edit again links the saved hits to their layer, with the file the save wrote");
        check(ReferenceEquals(StrokeHits.Relink(read, null), read), "without saved frames nothing links");
        check(ReferenceEquals(StrokeHits.Place(relinked, "m1", [10, 20]), relinked),
            "the strokes found again on a reopened clip land on its linked hits: no second set");
        check(ReferenceEquals(StrokeHits.Relink(relinked, ImmutableDictionary<string, ImmutableArray<int>>.Empty.Add("m1", [10, 20, 25])), relinked),
            "a layer that has its hits already takes no more");
        var shared = Doc(Sounded(Ring), Sound("t0", 10, Bell), Sound("t1", 10, saved), Sound("t2", 20, saved));
        var sharedLinked = StrokeHits.Relink(shared, ImmutableDictionary<string, ImmutableArray<int>>.Empty.Add("m1", [10, 20]));
        check(StrokeHits.Of(sharedLinked, "m1").Select(ev => ev.Key).SequenceEqual(["t1", "t2"]) && TimelineEdits.Find(sharedLinked, "t0")!.HitsOf == null &&
              StrokeHits.SoundOf(sharedLinked.Motion[0])?.Path == saved, "a sound of the user's own on a hit's frame stays theirs");

        // A save's own reload carries the layers onto the file read back, whose hits are plain sounds: they are the layer's again.
        var savedDoc = StrokeHits.Place(Doc(Sounded(Ring)), "m1", [10, 20]);
        var carry = SaveFooter.Carry("clip", savedDoc, false);
        var readBack = Doc(Sound("t1", 10), Sound("t2", 20));
        var landed = SaveFooter.WithCarried(readBack, carry)!;
        check(StrokeHits.Of(landed, "m1").Count() == 2 && ReferenceEquals(StrokeHits.Place(landed, "m1", [10, 20]), landed),
            "a save's reload links the hits it wrote, so placing them again adds no second set");
        var copies = TimelineCopies.Relink(StrokeHits.Relink(Doc(Sounded(Ring), Sound("t1", 10), Sound("t2", 30)),
            ImmutableDictionary<string, ImmutableArray<int>>.Empty.Add("m1", [10])));
        check(copies.Events.All(ev => ev.Follows == null), "a sound of the user's own never follows a hit");

        // A layer turned off plays no hits; turned on again, they come back with the next placing (or an undo).
        var off = StrokeHits.Settle(savedDoc, savedDoc with { Motion = [savedDoc.Motion[0] with { Enabled = false }] });
        check(StrokeHits.Of(off, "m1").Count() == 0 && StrokeHits.SoundOf(off.Motion[0]) == null && off.Motion[0].Penetration!.Sound != null,
            "a layer turned off keeps its sound but plays no hits");
        var placedDoc = StrokeHits.Place(Doc(Sounded(Ring)), "m1", [4, 9]);
        check(InstantEdit.Services.Animations.AnimationEditService.StrokeHitFrames(placedDoc)?["m1"] is [4, 9] &&
              InstantEdit.Services.Animations.AnimationEditService.StrokeHitFrames(Doc()) == null, "a save journals each layer's hit frames");
    }

    private static MotionPenetration Penetration(StrokeSound? sound) =>
        new(PenetrationRole.Giving, PenetrationTarget.Vagina, Partner, Clip, 1, Sound: sound);

    private static MotionLayer Sounded(string? path) => Layer(Penetration(path != null ? new StrokeSound(path) : null));

    private static MotionLayer Layer(MotionPenetration penetration, string key = "m1", int end = 30) =>
        new(key, MotionLayerKind.Penetration, "Penetration: Partner", 0, end, 0, 0, 1, PoseComponents.None, MotionInterpolation.Linear, Penetration: penetration);

    private static TimelineEvent Sound(string key, int start, string path = Ring) =>
        new(key, "C063", TimelineLane.Sound, start, 0, false, path, TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty.Add("SoundIndex", 0).Add("Loop", 1));

    private static TimelineDocument Doc(params TimelineEvent[] events) => new(300, 300, null, [.. events], 1);

    private static TimelineDocument Doc(MotionLayer layer, params TimelineEvent[] events) => Doc(events) with { Motion = [layer] };

    private static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);

    // His body: the hips 1 m up and a shaft of six bones 2.5 cm apart along +Z, its top 5 cm below and in front of the hips.
    private static SkeletonDescription His() => new("his", "his-fingerprint",
    [
        new("n_root", -1, 0, T(Vector3.Zero)),
        new("n_hara", 0, 0, T(new Vector3(0, 1, 0))),
        new("j_kosi", 1, 0, T(Vector3.Zero)),
        new("iv_ochinko_a", 2, 0, T(new Vector3(0, -.05f, .05f))),
        new("iv_ochinko_b", 3, 0, T(new Vector3(0, 0, .025f))),
        new("iv_ochinko_c", 4, 0, T(new Vector3(0, 0, .025f))),
        new("iv_ochinko_d", 5, 0, T(new Vector3(0, 0, .025f))),
        new("iv_ochinko_e", 6, 0, T(new Vector3(0, 0, .025f))),
        new("iv_ochinko_f", 7, 0, T(new Vector3(0, 0, .025f))),
    ], [], [], []);

    // Her body: the front opening at a spot in model space with its canal along a given way, a side bone 1 cm to either side of it.
    private static SkeletonDescription Her(Vector3 opening, Vector3 canal)
    {
        var front = PinSolver.Between(-Vector3.UnitX, Vector3.Normalize(canal));
        var side = Vector3.Transform(new Vector3(.01f, 0, 0), Quaternion.Inverse(front));
        var below = new Vector3(0, -.1f, .05f);
        return new("her", "her-fingerprint",
        [
            new("n_root", -1, 0, T(Vector3.Zero)),
            new("n_hara", 0, 0, T(opening - below)),
            new("j_kosi", 1, 0, T(Vector3.Zero)),
            new("j_asi_a_l", 2, 0, T(new Vector3(.1f, -.1f, 0))),
            new("j_asi_a_r", 2, 0, T(new Vector3(-.1f, -.1f, 0))),
            new("iv_omanko", 2, 0, T(below, front)),
            new("iv_inshin_l", 5, 0, T(side)),
            new("iv_inshin_r", 5, 0, T(-side)),
        ], [], [], []);
    }

    /// <summary><paramref name="skeleton"/> at rest over a second in <paramref name="samples"/> samples.</summary>
    private static MotionClip Still(SkeletonDescription skeleton, int samples)
    {
        var pose = skeleton.Bones.Select(bone => bone.Reference).ToArray();
        return MotionClip.FromPoses(skeleton, 1, [.. Enumerable.Range(0, samples).Select(_ => pose)]);
    }

    /// <summary>A one-sample, one-wide track: a giving side's.</summary>
    private static LinkTrack Still1()
    {
        ImmutableArray<MotionTransform> samples = [new MotionTransform(Vector3.UnitY, Quaternion.Identity, Vector3.One)];
        return new LinkTrack(samples, samples, 1 / 30f);
    }

    /// <summary>A track of an opening at <paramref name="at"/> per sample, its canal along +Z.</summary>
    private static LinkTrack Openings(int samples, float duration, Func<int, Vector3> at)
    {
        ImmutableArray<MotionTransform> openings =
            [.. Enumerable.Range(0, samples).Select(i => new MotionTransform(at(i), PinSolver.Between(-Vector3.UnitX, Vector3.UnitZ), Vector3.One))];
        return new LinkTrack(openings, openings, duration);
    }

    /// <summary>A shaft track of seven points straight along <paramref name="clip"/>'s canal at bone <paramref name="opening"/>, the tip <paramref name="depth"/> past it.</summary>
    private static LinkTrack Entering(MotionClip clip, int opening, Func<int, float> depth)
    {
        var samples = ImmutableArray.CreateBuilder<MotionTransform>(clip.Samples * 7);
        for (var i = 0; i < clip.Samples; i++)
        {
            var row = Enumerable.Range(0, clip.Bones).Select(b => clip.Get(i, b)).ToArray();
            var at = MotionEvaluator.ModelSpace(clip.Skeleton, row)[opening];
            var inward = PenetrationSolver.Inward(at);
            for (var k = 0; k < 7; k++)
                samples.Add(new MotionTransform(at.Position + inward * (depth(i) - .15f + .025f * k), Quaternion.Identity, Vector3.One));
        }
        var built = samples.MoveToImmutable();
        return new LinkTrack(built, built, clip.Duration, 7);
    }
}
