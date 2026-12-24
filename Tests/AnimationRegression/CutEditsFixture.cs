using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Cutting a timeline document: the cut list it keeps, and the ripple that moves, shortens or
/// removes its events and bone layer keys when frames go or come back.
/// </summary>
internal static class CutEditsFixture
{
    private static readonly ImmutableDictionary<string, double> NoValues = ImmutableDictionary<string, double>.Empty;

    private static TimelineEvent Ev(string key, TimelineLane lane, int start, int duration = 0, bool resizable = false,
        TimelineAccess access = TimelineAccess.Editable, string magic = "C063") =>
        new(key, magic, lane, start, duration, resizable, "", access, access == TimelineAccess.Editable ? null : "Kept as is", false, NoValues);

    /// <summary>
    /// A 100-frame clip: its motion (locked, the whole length), sounds at 10, 45 and 70, an effect over
    /// 30 to 60, a locked entry at 50, and an offset layer over 20 to 90 with keys at 20, 40, 50, 60 and 90.
    /// </summary>
    internal static TimelineDocument Doc(int length)
    {
        var keys = new[] { 20, 40, 50, 60, 90 }
            .Select(f => new MotionKey(f, ImmutableDictionary<string, BoneTransform>.Empty))
            .ToImmutableArray();
        var layer = new MotionLayer("m1", MotionLayerKind.Offset, "Offset", 20, 90, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, [], keys);
        return new TimelineDocument(length, length, null,
        [
            Ev("t1", TimelineLane.Motion, 0, length, access: TimelineAccess.Locked, magic: "C009"),
            Ev("t2", TimelineLane.Sound, 10),
            Ev("t3", TimelineLane.Sound, 45),
            Ev("t4", TimelineLane.Effect, 30, 30, resizable: true, magic: "C012"),
            Ev("t5", TimelineLane.Sound, 70),
            Ev("t6", TimelineLane.Other, 50, access: TimelineAccess.Locked, magic: "C031"),
        ], 1) { Motion = [layer] };
    }

    internal static TimelineEvent? Find(TimelineDocument doc, string key) => TimelineEdits.Find(doc, key);

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Ripple(check);
        Editor(check);
        Blends(check);
        MoveParts(check);
        Bake(check);
        Stretched(check);
        Repeats(check);
        RepeatNeighbours(check);
        RepeatParts(check);
        RepeatSeam(check);
        RepeatSoundFooter(check);
        RepeatLips(check);
        PropLayers(check);
    }

    /// <summary>A sound copied with the frames it plays in brings lips of its own, open as far and weighted as the original's.</summary>
    private static void RepeatLips(Action<bool, string> check)
    {
        var sound = LipWeightFixture.Sound("s1", 45);
        var doc = Doc(100) with { Events = [.. Doc(100).Events, sound] };
        doc = LipSyncLinks.Add(doc, sound, 20, out var lips);
        doc = TimelineEdits.Replace(doc, Find(doc, lips!)! with { MouthOpen = 1.5f, Weights = [new(5, .5f)] });
        var repeated = CutEdits.Repeat(doc, 30, 60, 60, true, out _);
        var copy = repeated.Events.Single(ev => ev.Path == sound.Path && ev.Key != "s1");
        check(copy.Start == 75 && repeated.Events.Count(ev => ev.LipsOf != null) == 2 && LipSyncLinks.LipsFor(repeated, "s1")?.Key == lips &&
              LipSyncLinks.LipsFor(repeated, copy.Key) is { Duration: 20, MouthOpen: 1.5f, Weights: [{ Frame: 5, Value: .5f }] } made &&
              made.Start == 75 - LipSyncLinks.LeadFrames,
            "copy: a sound's lips play again with it, with their length, Mouth open and weight");
    }

    /// <summary>
    /// A bending prop's own layers go through cuts, repeats, new lengths and Scale events as the character's do. Its Motion keys layer
    /// has no plan there, so it moves by its frames and never holds the edit back.
    /// </summary>
    private static void PropLayers(Action<bool, string> check)
    {
        const ushort set = 1912;
        static string Shape(MotionLayer layer) => $"{layer.Start}-{layer.End}:{string.Join(",", layer.Keys.Select(k => k.Frame))}";
        static bool Alike(TimelineDocument d) =>
            PropMotions.Of(d, set) is { } entry && d.Motion.Select(Shape).SequenceEqual(entry.Layers.Select(Shape)) && !d.Motion.IsEmpty;
        static TimelineDocument With(TimelineDocument plain, PropBase kind, Func<MotionLayer, MotionLayer> layer) => plain with
        {
            Motion = [layer(plain.Motion[0])],
            Events = [.. plain.Events, PropMotionFixture.Summon("n1")],
            NextMotionKey = 3,
            PropMotion = ImmutableDictionary<ushort, PropMotion>.Empty.Add(set, new PropMotion(kind, [layer(plain.Motion[0]) with { Key = "m2" }])),
        };
        var plain = Doc(100);
        var doc = With(plain, PropBase.Still, layer => layer);

        var cut = CutEdits.RemoveRange(doc, 40, 60, out var gone);
        CutEdits.RemoveRange(plain, 40, 60, out var plainGone);
        check(cut.Length == 80 && Alike(cut) && Shape(cut.Motion[0]) == "20-70:20,40,70" && gone.Keys == 2 * plainGone.Keys && plainGone.Keys > 0,
            "a cut moves a prop's layer and drops its keys as the character's, and counts both");
        check(CutEdits.Ripple(doc, 10, 15, out _) is { Length: 115 } inserted && Alike(inserted) && inserted.Motion[0].Start == 35,
            "frames that come push a prop's layer as the character's");
        check(TimelineEdits.SetLength(doc, 200, scaleEvents: true) is { Length: 200 } scaled && Alike(scaled) && Shape(scaled.Motion[0]) == "40-180:40,80,100,120,180",
            "Scale events stretches a prop's layer as the character's");
        check(TimelineEdits.SetLength(doc, 150, scaleEvents: false) is { Length: 150 } longer && Alike(longer) && Shape(longer.Motion[0]) == Shape(doc.Motion[0]),
            "a new length without Scale events leaves a prop's layer where it is, as the character's");
        var toEnd = With(plain, PropBase.Still, layer => layer with { End = 100 });
        check(TimelineEdits.SetLength(toEnd, 150, scaleEvents: false) is var grown && Alike(grown) && grown.Motion[0].End == 150,
            "a prop's layer that lasted to the end lasts to the new one, as the character's");

        var swallowed = CutEdits.RemoveRange(doc, 15, 95, out _);
        check(swallowed.Motion.IsEmpty && PropMotions.Of(swallowed, set) is { Base: PropBase.Still, Layers.IsEmpty: true },
            "a cut over a whole layer takes the prop's too; its base stays");
        check(CutEdits.RemoveRange(With(plain, PropBase.Follows, layer => layer), 15, 95, out _).PropMotion.IsEmpty,
            "Follows left without layers by a cut has no entry");

        // Played again as a copy: a layer partly inside takes the keys, one wholly inside is duplicated, and every key stays unique.
        var again = CutEdits.Repeat(doc, 30, 60, 60, true, out _);
        check(again.Length == 130 && Alike(again) && Shape(again.Motion[0]) != Shape(CutEdits.Repeat(doc, 30, 60, 60, false, out _).Motion[0]),
            "a repeat as a copy copies a prop's keys as the character's");
        var inside = With(plain, PropBase.Still, layer => layer with { Start = 35, End = 55, Keys = [.. layer.Keys.Where(k => k.Frame is 40 or 50)] });
        var copied = CutEdits.Repeat(inside, 30, 60, 60, true, out _);
        var keys = copied.Motion.Concat(PropMotions.Of(copied, set)!.Layers).Select(layer => layer.Key).ToArray();
        check(Alike(copied) && copied.Motion.Length == 2 && keys.Distinct().Count() == 4 &&
              keys.All(key => int.Parse(key[1..]) < copied.NextMotionKey),
            "a layer wholly inside the copied frames is duplicated for the prop too, each with a key of its own");

        // The prop's Motion keys layer: its changes move by their frames, with no plan and no refusal.
        var timed = plain with
        {
            Motion = [],
            Events = [.. plain.Events, PropMotionFixture.Summon("n1")],
            PropMotion = ImmutableDictionary<ushort, PropMotion>.Empty.Add(set, new PropMotion(PropBase.Still,
            [
                new MotionLayer("m1", MotionLayerKind.Offset, "Motion keys", 0, 100, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear,
                    Timing: new MotionKeyTiming(MarkerDetail.Normal,
                        [new("ring_b", 30, 35, MotionKeyChange.Moved), new("ring_b", 45, 47, MotionKeyChange.Moved), new("ring_b", 70, 72, MotionKeyChange.Moved)])),
            ])),
        };
        var timedCut = CutEdits.RemoveRange(timed, 40, 60, out var timedGone);
        check(timedGone.Refused == null && timedCut.Length == 80 && PropMotions.Of(timedCut, set) is { Layers: [{ Start: 0, End: 80, Timing.Moves: [{ Source: 30, Frame: 35 }, { Source: 50, Frame: 52 }] }] },
            "a cut moves the changes of a prop's Motion keys layer by their frames and drops those cut out, without holding the cut back");
        var timedLong = TimelineEdits.SetLength(timed, 200, true, null, null, out var why);
        check(why == null && PropMotions.Of(timedLong, set) is { Layers: [{ End: 200, Timing.Moves: [{ Source: 60, Frame: 70 }, _, { Source: 140, Frame: 144 }] }] },
            "Scale events stretches them too");

        var replacement = new MotionReplacement([4, 5, 6], "print", "hash", 45, "Walk", "Body", new BlenderMotionReport(4, 1, 0, false), ReplacementKind.Blender);
        check(TimelineEdits.ReplaceMotion(doc, replacement, false) is { Motion.IsEmpty: true, Length: 45 } replaced && PropMotions.Of(replaced, set) is { Layers: [{ Key: "m2" }] }
              && TimelineEdits.AppendMotion(doc, replacement) is { Motion.IsEmpty: true } appended && PropMotions.Of(appended, set) is { Layers: [{ Key: "m2" }] },
            "a motion put in place of the clip's takes the character's layers and leaves the prop's");
    }

    /// <summary>
    /// A sound across a repeat without a choice holds back saving and previewing (both ask <see cref="SoundFiles.SoundCutMissing"/>)
    /// with the repeat's footer; a choice lets them go, and a sound across a plain cut keeps the cut's footer.
    /// </summary>
    private static void RepeatSoundFooter(Action<bool, string> check)
    {
        const string path = "sound/fixture/repeat_note.scd";
        var session = new TimelineSession(null, null!, null!, null!, null, null!, null!, null!) { Source = BlenderMotionFixture.Source() };
        session.Imports[path] = new TimelineImport(path,
            ImmutableDictionary<string, byte[]>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase).Add(path, AudioFixture.VorbisScd(0x0000, 48000 * 5)), 5);
        var sounds = new SoundFiles(session);
        var sound = new TimelineEvent("s1", "C063", TimelineLane.Sound, 50, 0, false, path, TimelineAccess.Editable, null, false, NoValues);
        var doc = Doc(100) with { Events = [.. Doc(100).Events, sound] };
        var repeated = CutEdits.PlayOn(doc, 140, out _);                 // the join back to the start at 100, 50 frames into the 5-second sound
        check(sounds.CrossesRepeat(repeated, sound, true) && sounds.SoundCutMissing(repeated) == TimelineWindowViews.SoundRepeatsFooter(1),
            "a sound across a repeat without a choice holds back saving with the repeat's footer");
        check(sounds.SoundCutMissing(repeated with { SoundCuts = repeated.SoundCuts.SetItem("s1", true) }) == null &&
              sounds.SoundCutMissing(repeated with { SoundCuts = repeated.SoundCuts.SetItem("s1", false) }) == null,
            "Play it again or Let it play on lets saving go");
        var cut = CutEdits.RemoveRange(doc, 60, 70, out _);
        check(!sounds.CrossesRepeat(cut, sound, true) && sounds.SoundCutMissing(cut) == TimelineWindowViews.SoundCutsFooter(1),
            "a sound across a plain cut keeps the cut's footer");
    }

    /// <summary>After a repeat at the end the loop runs from the copy back to the start: the seam is measured on what plays, and the ruler marks only frames taken out.</summary>
    private static void RepeatSeam(Action<bool, string> check)
    {
        check(CutEdits.SeamSourceRange(MotionCuts.WholeOf(100)) == (0, 100), "whole cuts measure the seam over the whole source");
        var trimmed = new MotionCuts(100, [new(0, 40), new(50, 60)], [MotionJoin.ForCut]);
        check(CutEdits.SeamSourceRange(trimmed) == (0, 60), "cuts in order measure the seam from the first part's start to the last part's end");
        var appended = new MotionCuts(100, [new(0, 100), new(0, 40)], [MotionJoin.ForCut]);
        check(CutEdits.SeamSourceRange(appended) == null, "a last part that plays frames again measures the seam on the cut output");
        var back = new MotionCuts(100, [new(60, 100), new(0, 30)], [MotionJoin.ForCut]);
        check(CutEdits.SeamSourceRange(back) == null, "a last part before the first in the source measures the seam on the cut output");

        check(CutEdits.RemovedMarks(trimmed, 50).SequenceEqual([(40.0, 10), (50.0, 40)]), "the ruler marks a removed join and a trimmed end");
        check(!CutEdits.RemovedMarks(appended, 140).Any(), "an appended copy marks nothing removed");
        check(CutEdits.RemovedMarks(back, 70).SequenceEqual([(0.0, 60)]), "a part going back marks its trimmed start only");
        var repeatedEnd = new MotionCuts(100, [new(0, 60), new(30, 50)], [MotionJoin.ForCut]);
        check(CutEdits.RemovedMarks(repeatedEnd, 80).SequenceEqual([(80.0, 40)]), "a trimmed end after a repeat counts the frames that never play");
        var skipAfterRepeat = new MotionCuts(100, [new(0, 60), new(30, 50), new(70, 100)], [MotionJoin.ForCut, MotionJoin.ForCut]);
        check(CutEdits.RemovedMarks(skipAfterRepeat, 110).SequenceEqual([(skipAfterRepeat.PartEnd(1, 110), 10)]), "a join after a repeat counts only the frames that never played");
    }

    /// <summary>Playing a range again in place, or the whole clip on from its start: the motion keeps its speed.</summary>
    private static void RepeatParts(Action<bool, string> check)
    {
        var doc = Doc(100);
        var again = CutEdits.Repeat(doc, 30, 60, 60, false, out _);
        var c = CutEdits.CutsOf(again);
        check(again.Length == 130 && c.Parts.SequenceEqual([new MotionPart(0, 60), new(30, 60), new(60, 100)]), "a range plays again right after itself");
        check(c.Joins[0] == MotionJoin.ForCut && c.Joins[1].Frames == 0, "the jump back blends; where the motion carries on, no blend");
        check(Find(again, "t5")!.Start == 100 && Find(again, "t3")!.Start == 45, "what plays after the repeat moves later, what plays before stays");
        check(again.Events.Length == doc.Events.Length && again.Motion[0].Keys.Length == 5, "without copy nothing is copied");
        var copied = CutEdits.Repeat(doc, 30, 60, 60, true, out _);
        check(copied.Events.Count(e => e.Lane == TimelineLane.Sound) == 4 && copied.Events.Any(e => e.Lane == TimelineLane.Sound && e.Start == 75), "copy: the sound at 45 plays again at 75");
        check(!copied.Events.Any(e => e.Key != "t6" && e.Access == TimelineAccess.Locked && e.Start == 80), "copy: a locked entry isn't copied");
        check(copied.Motion[0].Keys.Select(k => k.Frame).SequenceEqual([20, 40, 50, 70, 80, 90, 120]), "copy: keys at 40 and 50 play again at 70 and 80");
        var longer = CutEdits.PlayOn(doc, 140, out _);
        check(longer.Length == 140 && CutEdits.CutsOf(longer).Parts.SequenceEqual([new MotionPart(0, 100), new(0, 40)]), "Play it again plays on from the start");
        check(CutEdits.CutsOf(CutEdits.PlayOn(doc, 250, out _)).Parts.SequenceEqual([new MotionPart(0, 100), new(0, 100), new(0, 50)]), "longer than the clip repeats it whole, then the rest");
        var shorter = CutEdits.PlayOn(doc, 80, out var gone);
        check(shorter.Length == 80 && gone.Events == 0 && Find(shorter, "t5")!.Start == 70, "shorter cuts the end");
        var big = Doc(17950);
        check(ReferenceEquals(CutEdits.Repeat(big, 0, 100, 100, false, out _), big), "a repeat past 10 minutes changes nothing");

        // An evenly stretched clip: the copy plays at the same stretch, so the length grows by its output frames.
        var even = Doc(100) with { Length = 200 };
        check(CutEdits.Repeat(even, 0, 50, 50, false, out _) is { Length: 250 } evenAgain && CutEdits.CutsOf(evenAgain).Parts.SequenceEqual([new MotionPart(0, 25), new(0, 25), new(25, 100)]),
            "a repeat on a stretched clip adds the copy's output frames, not its source frames");
        check(CutEdits.PlayOn(even, 260, out _) is { Length: 260 } evenLonger && CutEdits.CutsOf(evenLonger).Parts.SequenceEqual([new MotionPart(0, 100), new(0, 30)]),
            "Play it again on a stretched clip plays on at the same stretch");

        // A part's stretch goes with its copy.
        var slow = Doc(100) with { Length = 160, Cuts = new MotionCuts(100, [new(0, 30), new(30, 60, Stretch: 3), new(60, 100)], [MotionJoin.ForCut, MotionJoin.ForCut]) };
        check(CutEdits.Repeat(slow, 30, 120, 120, false, out _) is { Length: 250, Cuts.Parts: [_, _, { From: 30, To: 60, Stretch: 3 }, _] }, "a slowed part's copy plays as slowly");

        // The loop's ease stays on the clip's last frames.
        var eased = Doc(100) with { Cuts = MotionCuts.WholeOf(100) with { Ease = 10, EaseEnd = true } };
        check(CutEdits.CutsOf(CutEdits.PlayOn(eased, 140, out _)).EaseSpan(140) == (130, 140), "after an end repeat the ease is still on the last frames");

        // [0,40) [40,50 blend) [50,100)
        var blended = Doc(100) with { Cuts = new MotionCuts(100, [new(0, 40), new(40, 50, Blend: true), new(50, 100)], [MotionJoin.ForCut, MotionJoin.ForCut]) };
        var edgeBlend = CutEdits.Repeat(blended, 40, 100, 100, true, out _);
        check(edgeBlend.Length == 150 && CutEdits.CutsOf(edgeBlend).Parts.SequenceEqual([new MotionPart(0, 40), new(40, 50, Blend: true), new(50, 100), new(50, 100)]) && Validates(edgeBlend.Cuts!),
            "a blend at the range's start isn't copied");
        check(edgeBlend.Events.Any(e => e.Lane == TimelineLane.Sound && e.Start == 120) && edgeBlend.Events.Count(e => e.Lane == TimelineLane.Sound) == 4,
            "copy goes by the frames copied: the sound at 70 plays again at 120, the sound in the blend doesn't");
        check(ReferenceEquals(CutEdits.Repeat(blended, 40, 50, 50, false, out _), blended) && ReferenceEquals(CutEdits.Repeat(blended, 42, 48, 48, false, out _), blended),
            "a range that is only a blend part changes nothing");
        var intoBlend = CutEdits.Repeat(blended, 20, 45, 45, false, out _);
        check(intoBlend.Length == 120 && CutEdits.CutsOf(intoBlend).Parts.SequenceEqual([new MotionPart(0, 40), new(20, 40), new(40, 50, Blend: true), new(50, 100)]) && Validates(intoBlend.Cuts!),
            "a range ending inside a blend part goes before it, without the blend");
        var acrossBlend = CutEdits.Repeat(blended, 20, 70, 70, false, out _);
        check(acrossBlend.Length == 150 && CutEdits.CutsOf(acrossBlend) is { Parts: [{ To: 40 }, { Blend: true }, { From: 50, To: 70 }, { From: 20, To: 40 }, { Blend: true }, { From: 50, To: 70 }, { From: 70, To: 100 }] } across &&
              across.Joins.Length == 6 && across.Joins[5].Frames == 0 && Validates(across),
            "a blend inside the range is copied as a blend");
        var beforeBlend = CutEdits.Repeat(blended, 20, 40, 40, false, out _);
        check(CutEdits.CutsOf(beforeBlend).Parts[2].Blend && CutEdits.CutsOf(beforeBlend).Joins[1] == MotionJoin.ForCut, "a blend part's source frames don't count as the motion carrying on");

        // Inserted further on: the part there is cut, and nothing carries on from the copy.
        var further = CutEdits.CutsOf(CutEdits.Repeat(doc, 10, 20, 30, false, out _));
        check(further.Parts.SequenceEqual([new MotionPart(0, 30), new(10, 20), new(30, 100)]) && further.Joins.All(join => join == MotionJoin.ForCut), "a copy further on blends on both sides");
        var soft = new MotionJoin(5, JoinPlacement.After);
        var joined = Doc(100) with { Cuts = new MotionCuts(100, [new(0, 20), new(20, 40), new(40, 100)], [soft, soft]) };
        check(CutEdits.CutsOf(CutEdits.Repeat(joined, 10, 30, 30, false, out _)) is { Parts: [{ To: 20 }, { To: 30 }, { From: 10, To: 20 }, { From: 20, To: 30 }, { From: 30, To: 40 }, _], Joins: [var j0, var j1, var j2, var j3, var j4] } &&
              j0 == soft && j1 == MotionJoin.ForCut && j2 == soft && j3.Frames == 0 && j4 == soft, "joins inside the range are copied, joins elsewhere stay");
        // At a part boundary the user's join there stays, after the copy.
        var before = new MotionJoin(15, JoinPlacement.Before);
        var bounded = Doc(80) with { Cuts = new MotionCuts(100, [new(0, 30), new(50, 100)], [before]) };
        check(CutEdits.CutsOf(CutEdits.RepeatPart(bounded, 0, out _, out _)) is { Parts: [{ From: 0, To: 30 }, { From: 0, To: 30 }, { From: 50, To: 100 }], Joins: [var jump, var boundary] } &&
              jump == MotionJoin.ForCut && boundary == before, "Repeat part at a boundary keeps the join there");
        check(CutEdits.CutsOf(CutEdits.Repeat(bounded, 10, 30, 30, false, out _)).Joins is [_, var kept] && kept == before, "Repeat frames ending at a boundary keeps the join there");

        // Copying layers: wholly inside as a new layer, one ending inside gets its end extended, the kinds without keys stay.
        var none = ImmutableDictionary<string, BoneTransform>.Empty;
        MotionLayer Keyed(string key, int start, int end, params int[] frames) => new(key, MotionLayerKind.Offset, key, start, end, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, [],
            [.. frames.Select(f => new MotionKey(f, none))], Weights: [new MotionWeight(start, 0.5f)]);
        var layered = doc with { Motion = [Keyed("m1", 35, 50, 35, 45), Keyed("m2", 5, 40, 10, 35), Keyed("m3", 0, 100, 5, 95),
            new MotionLayer("m4", MotionLayerKind.Repeat, "Repeat 1", 35, 50, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear, Repeat: new MotionRepeat(0, 30))] };
        var withLayers = CutEdits.Repeat(layered, 30, 60, 60, true, out _);
        check(withLayers.Motion.Length == 5 && withLayers.Motion[1] is { Start: 65, End: 80, Weights: [{ Frame: 65 }] } whole && whole.Keys.Select(k => k.Frame).SequenceEqual([65, 75]) &&
              withLayers.Motion[0] is { Start: 35, End: 50 }, "copy: a layer wholly inside is duplicated at the copy");
        check(withLayers.Motion[2] is { Start: 5, End: 66 } ending && ending.Keys.Select(k => k.Frame).SequenceEqual([10, 35, 65]), "copy: a layer ending inside grows to cover its copied key");
        check(withLayers.Motion[3] is { Start: 0, End: 130 } wide && wide.Keys.Select(k => k.Frame).SequenceEqual([5, 125]), "copy: a layer with no keys in the range only widens");
        check(withLayers.Motion[4] is { Kind: MotionLayerKind.Repeat, Start: 35, End: 50 }, "copy: a layer without keys isn't copied");
        foreach (var layer in withLayers.Motion)
            MotionEvaluator.Validate(layer);
        // Two keys in the range and room for one more.
        var crowded = doc with { Motion = [Keyed("m1", 0, 100, [30, 31, .. Enumerable.Range(70, MotionEvaluator.MaxKeys - 3)])] };
        check(CutEdits.Repeat(crowded, 30, 60, 60, true, out _).Motion[0].Keys.Length == MotionEvaluator.MaxKeys, "copy stops at the most keys a layer holds");

        // What leaves the document as it is.
        check(ReferenceEquals(CutEdits.Repeat(doc, 60, 30, 60, false, out _), doc) && ReferenceEquals(CutEdits.Repeat(doc, 30, 30, 30, false, out _), doc), "an empty range changes nothing");
        var expression = doc with { Expression = true };
        check(ReferenceEquals(CutEdits.Repeat(expression, 0, 10, 10, false, out _), expression) && ReferenceEquals(CutEdits.PlayOn(expression, 140, out _), expression) && !CutEdits.CanRepeat(expression, 0),
            "an expression's timeline repeats nothing");
        check(ReferenceEquals(CutEdits.PlayOn(doc, 100, out _), doc) && ReferenceEquals(CutEdits.PlayOn(doc, 1, out _), doc) && ReferenceEquals(CutEdits.PlayOn(doc, TimelineDocument.MaxLength + 1, out _), doc),
            "Play it again leaves the same length and lengths out of range alone");
        check(CutEdits.PlayOn(doc, TimelineDocument.MaxLength, out _) is { Length: TimelineDocument.MaxLength } longest && Validates(longest.Cuts!), "Play it again reaches the longest clip exactly");
        var tiny = Doc(20);
        check(ReferenceEquals(CutEdits.PlayOn(tiny, TimelineDocument.MaxLength, out _), tiny) && CutEdits.TooManyParts(tiny, TimelineDocument.MaxLength),
            "a short clip played on to minutes would make too many parts and stays as it is");
        check(CutEdits.PlayOn(Doc(40), TimelineDocument.MaxLength, out _) is { Length: TimelineDocument.MaxLength } manyCopies &&
              manyCopies.Cuts!.Parts.Length <= CutEdits.MaxPlayOnParts && Validates(manyCopies.Cuts), "up to the most parts, Play it again still reaches 10 minutes");
        // A remainder ending in a blend part leaves the blend out, and the length is still as asked.
        check(CutEdits.PlayOn(blended, 145, out _) is { Length: 145 } playedOn && CutEdits.CutsOf(playedOn).Parts.Last() == new MotionPart(0, 40) && Validates(playedOn.Cuts!),
            "a remainder never ends on a blend");
        check(CutEdits.PlayOn(blended, 200, out _) is { Cuts: { Parts.Length: 6 } twice } && twice.Joins[2] == MotionJoin.ForCut && twice.Parts[4].Blend, "a whole copy keeps its blend");

        // The part cap holds for every edit that makes parts, not only Play it again: a 2-frame clip played on to 511 parts, then repeated whole.
        var tinyOn = CutEdits.PlayOn(Doc(2), 1022, out _);
        check(tinyOn.Cuts!.Parts.Length == 511 && ReferenceEquals(CutEdits.Repeat(tinyOn, 0, tinyOn.Length, tinyOn.Length, false, out _), tinyOn),
            "a whole-clip repeat that would pass the most parts changes nothing");
        // At the cap: 512 parts of 4 frames.
        var full = Doc(2048) with { Cuts = new MotionCuts(2048, [.. Enumerable.Range(0, CutEdits.MaxPlayOnParts).Select(i => new MotionPart(4 * i, 4 * i + 4))],
            [.. Enumerable.Repeat(MotionJoin.ForCut, CutEdits.MaxPlayOnParts - 1)]) };
        check(Validates(full.Cuts!) && ReferenceEquals(CutEdits.CutAt(full, 2), full) && ReferenceEquals(CutEdits.RemoveRange(full, 1, 3, out _), full) &&
              ReferenceEquals(CutEdits.Repeat(full, 0, 4, 4, false, out _), full) && ReferenceEquals(CutEdits.RepeatPart(full, 0, out _, out _), full) &&
              ReferenceEquals(CutEdits.PlayOn(full, 2100, out _), full) && !CutEdits.CanRepeat(full, 0),
            "at the most parts, a cut, a removal inside a part and a repeat change nothing");
        check(Validates(CutEdits.RemovePart(full, 3, out _).Cuts!) && Validates(CutEdits.RemoveRange(full, 0, 6, out _).Cuts!) &&
              CutEdits.CutAt(CutEdits.RemovePart(full, 3, out _), 2).Cuts is { Parts.Length: MotionCuts.MaxParts } cutOnce && Validates(cutOnce),
            "at the most parts, edits that make none still work, and one part fewer leaves room for one cut");
        var overCap = new MotionCuts(100, [.. Enumerable.Repeat(new MotionPart(0, 2), CutEdits.MaxPlayOnParts + 1)], [.. Enumerable.Repeat(MotionJoin.ForCut, CutEdits.MaxPlayOnParts)]);
        check(!Validates(overCap) && Validates(overCap with { Parts = overCap.Parts.RemoveAt(0), Joins = overCap.Joins.RemoveAt(0) }),
            "cuts of more than the most parts are unreadable, so journals and kept edits never load them");

        check(CutEdits.CanRepeat(doc, 0) && !CutEdits.CanRepeat(doc, 1) && !CutEdits.CanRepeat(doc, -1), "a part that's there can repeat");
        check(!CutEdits.CanRepeat(blended, 1) && CutEdits.CanRepeat(blended, 2), "a blend part can't");
        check(!CutEdits.CanRepeat(big, 0) && CutEdits.CanRepeat(CutEdits.CutAt(big, 17900), 1), "only a repeat that fits in 10 minutes");

        // The copy's 0-frame join next to the part it carries on into: once the motion jumps there, it blends.
        check(CutEdits.CutsOf(CutEdits.RemoveRange(again, 80, 90, out _)) is { Parts: [_, { From: 30, To: 50 }, { From: 60 }], Joins: [_, { Frames: > 0 }] },
            "removing the copy's last frames gives the join a blend");
        check(CutEdits.CutsOf(CutEdits.TrimPart(again, 2, true, 10, out _)) is { Parts: [_, { From: 30, To: 60 }, { From: 70 }], Joins: [_, { Frames: > 0 }] },
            "trimming the start of the part after the copy gives the join a blend");
        check(CutEdits.CutsOf(CutEdits.RemoveRange(again, 110, 120, out _)) is { Parts: [_, { From: 30, To: 60 }, { From: 60, To: 80 }, _], Joins: [_, { Frames: 0 }, _] },
            "a join where the motion still carries on keeps no blend");

        // At the clip's end, layers without keys lasting to the end play on to the new end; keyed ones stay.
        MotionLayer Plain(string key, MotionLayerKind kind, int start, int end) =>
            new(key, kind, key, start, end, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear);
        var toEnd = doc with { Motion = [Plain("p1", MotionLayerKind.Pin, 0, 100), Plain("s1", MotionLayerKind.Swing, 10, 100), Plain("s2", MotionLayerKind.Swing, 0, 90),
            new MotionLayer("k1", MotionLayerKind.Offset, "k1", 0, 100, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, [], [new MotionKey(5, none), new MotionKey(95, none)])] };
        check(CutEdits.PlayOn(toEnd, 140, out _).Motion is [{ Start: 0, End: 140 }, { Start: 10, End: 140 }, { End: 90 }, { End: 100 }],
            "Play it again widens whole-clip pin and swing layers, not keyed ones or ones ending earlier");
        check(CutEdits.RepeatPart(toEnd, 0, out _, out _).Motion is [{ End: 200 }, { End: 200 }, { End: 90 }, { End: 100 }], "Repeat part at the end widens them too");
        check(CutEdits.Repeat(toEnd, 0, 50, 100, false, out _).Motion is [{ End: 150 }, { End: 150 }, { End: 90 }, { End: 100 }], "Repeat frames at the end widens them too");
        check(CutEdits.TrimPart(CutEdits.RemoveRange(toEnd, 80, 100, out _), 0, false, 10, out _).Motion is [{ End: 80 }, ..], "frames brought back at the end don't");
    }

    /// <summary>Edges next to a part that goes back in the source: a neighbour limits an edge only when it's in order.</summary>
    private static void RepeatNeighbours(Action<bool, string> check)
    {
        // A failed edit reads as null, so a Math.Clamp whose min passed its max fails its check instead of crashing the suite.
        TimelineDocument? NoThrow(Func<TimelineDocument> edit)
        {
            try
            {
                return edit();
            }
            catch (ArgumentException e)
            {
                check(false, $"a cut edit next to a repeat threw: {e.Message}");
                return null;
            }
        }

        // [0,60) [30,60) [60,100)
        var inPlace = Doc(130) with { Cuts = new MotionCuts(100, [new(0, 60), new(30, 60), new(60, 100)], [MotionJoin.ForCut, new MotionJoin(0, JoinPlacement.Centered)]) };
        check(NoThrow(() => CutEdits.TrimPart(inPlace, 1, true, -10, out _)) is { } left && CutEdits.CutsOf(left).Parts[1] is { From: 20, To: 60 } && left.Length == 140,
            "a repeat's start grows back past the part before it");
        var none = new CutRemoval(-1, -1);
        check(NoThrow(() => CutEdits.TrimPart(inPlace, 0, false, 10, out none)) is { } right && CutEdits.CutsOf(right).Parts[0] is { From: 0, To: 70 } && none == default && right.Length == 140,
            "the part before a repeat grows on without removing frames");
        check(NoThrow(() => CutEdits.TrimPart(inPlace, 1, false, 10, out _)) is { } held && ReferenceEquals(held, inPlace),
            "a neighbour in order still limits a repeat's end");
        var gapped = inPlace with { Length = 120, Cuts = inPlace.Cuts! with { Parts = inPlace.Cuts.Parts.SetItem(1, new MotionPart(30, 50)) } };
        check(NoThrow(() => CutEdits.TrimPart(gapped, 2, true, -10, out _)) is { } merged && CutEdits.CutsOf(merged).Parts is [{ From: 0, To: 60 }, { From: 30, To: 100 }] && merged.Length == 130,
            "a repeat grown back to a neighbour in order joins it");

        // [0,100) [0,40)
        var appended = Doc(140) with { Cuts = new MotionCuts(100, [new(0, 100), new(0, 40)], [MotionJoin.ForCut]) };
        check(NoThrow(() => CutEdits.TrimPart(appended, 0, false, -10, out _))?.Length == 130, "trimming the end of the part before an appended copy works");
        check(NoThrow(() => CutEdits.TrimPart(appended, 1, false, 30, out _)) is { } grown && CutEdits.CutsOf(grown).Parts[1] is { From: 0, To: 70 }, "an appended copy grows on into the source");

        // a blend part between a part and its repeat
        var blended = Doc(140) with { Cuts = new MotionCuts(100, [new(0, 60), new(60, 70, Blend: true), new(30, 60), new(60, 100)],
            [MotionJoin.ForCut, MotionJoin.ForCut, new MotionJoin(0, JoinPlacement.Centered)]) };
        check(NoThrow(() => CutEdits.CutAt(blended, 120)) is { } cut && CutEdits.CutsOf(cut).Parts[1].Blend, "an unrelated cut keeps a blend part between a part and its repeat");
        check(NoThrow(() => CutEdits.SetBlend(blended, 1, false)) is { } motion && CutEdits.CutsOf(motion).Parts.Length == 3, "a blend between a part and its repeat goes when it plays its motion again");
        check(NoThrow(() => CutEdits.TrimPart(blended, 2, true, -5, out _)) is { } rolled && CutEdits.CutsOf(rolled).Parts.Length == 4, "rolling a repeat's edge at a blend part doesn't throw");
        check(NoThrow(() => CutEdits.TrimPart(blended, 2, true, -5, out _)) is { Length: 140, Cuts.Parts: [_, { From: 60, To: 65, Blend: true }, { From: 25, To: 60 }, _] },
            "a repeat's start rolls back into the blend before it, past the part before that");
        check(NoThrow(() => CutEdits.TrimPart(blended, 0, false, 5, out _)) is { Length: 140, Cuts.Parts: [{ To: 65 }, { From: 65, To: 70, Blend: true }, { From: 30 }, _] },
            "the end of the part before a blend rolls forward, whatever comes after the blend goes back to");

        // Removing the part between two blends leaves them side by side, between a part and its repeat: the second plays motion again and keeps its frames.
        MotionCuts TwoBlends(int blendFrames) => new(100, [new(0, 60), new(60, 70, Blend: true), new(30, 40), new(70, 70 + blendFrames, Blend: true), new(30, 60)],
            [MotionJoin.ForCut, MotionJoin.ForCut, MotionJoin.ForCut, MotionJoin.ForCut]);
        var twoBlends = Doc(120) with { Cuts = TwoBlends(10) };
        check(NoThrow(() => CutEdits.RemovePart(twoBlends, 2, out _)) is { Length: 110, Cuts: { Parts: [{ To: 60 }, { Blend: true }, { From: 70, To: 80, Blend: false }, { From: 30 }] } kept } && Validates(kept),
            "a blend part left between a part and its repeat keeps its frames as motion");
        var longBlends = Doc(310) with { Cuts = TwoBlends(200) };
        check(NoThrow(() => CutEdits.RemovePart(longBlends, 2, out _)) is { Cuts: { Parts: [_, _, { From: 0, To: 100, Blend: false }, _] } fitted } && Validates(fitted),
            "a blend longer than the source, left there, plays the whole source");
    }

    /// <summary>A repeat's source moves with the motion it plays when frames go, come or play slower; dragging the layer leaves it.</summary>
    private static void Repeats(Action<bool, string> check)
    {
        var layer = new MotionLayer("m1", MotionLayerKind.Repeat, "Repeat 1", 60, 150, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Repeat: new MotionRepeat(30, 60));
        var doc = Doc(200) with { Motion = [layer] };
        var before = CutEdits.RemoveRange(doc, 0, 20, out _);
        check(before.Motion is [{ Start: 40, End: 130, Repeat: { From: 10, To: 40, Blend: 4 } }], "a cut before the source moves it back with the motion");
        var inserted = CutEdits.Ripple(doc, 10, 15, out _);
        check(inserted.Motion is [{ Start: 75, End: 165, Repeat: { From: 45, To: 75, Blend: 4 } }], "frames inserted before the source move it on");
        var inside = CutEdits.RemoveRange(doc, 40, 50, out _);
        check(inside.Motion is [{ Start: 50, End: 140, Repeat: { From: 30, To: 50, Blend: 4 } }], "a cut inside the source shortens it");
        var stretched = CutEdits.StretchPart(CutEdits.CutAt(doc, 100), 0, 100, out _);
        check(stretched.Motion is [{ Start: 120, Repeat: { From: 60, To: 120 } }],
            $"a part played slower stretches the source with it ({stretched.Motion.Single().Repeat})");
        check(MotionEdits.Find(MotionEdits.Move(doc, "m1", 10), "m1") is { Start: 70, Repeat: { From: 30, To: 60 } }, "dragging the layer leaves its source where it is");
        foreach (var moved in new[] { before, inserted, inside, stretched }.SelectMany(d => d.Motion))
            MotionEvaluator.Validate(moved);
    }

    /// <summary>Cut edits on a clip whose middle part plays at a third of the speed: frames convert through the piecewise map.</summary>
    private static void Stretched(Action<bool, string> check)
    {
        var three = CutEdits.CutAt(CutEdits.CutAt(Doc(100), 40), 60);    // parts 0-40, 40-60, 60-100
        var cuts = three.Cuts!;
        var slowDoc = three with { Length = 140, Cuts = cuts with { Parts = cuts.Parts.SetItem(1, cuts.Parts[1] with { Stretch = 3 }) } };
        check(CutEdits.CutAt(slowDoc, 70).Cuts!.Parts is [_, { From: 40, To: 50, Stretch: 3 }, { From: 50, To: 60, Stretch: 3 }, _],
            "C keeps the stretch on both pieces");
        check(CutEdits.TrimPart(slowDoc, 1, left: false, -9, out _) is { Length: 131, Cuts.Parts: [_, { To: 57, Stretch: 3 }, _] },
            "trimming a part at a third of the speed takes a source frame per 3 output frames");
        check(CutEdits.RemoveRange(slowDoc, 30, 70, out _) is { Length: 100, Cuts.Parts: [{ To: 30 }, { From: 50, To: 60, Stretch: 3 }, _] },
            "removing frames across a normal and a stretched part removes the output frames shown");
        var gapped = CutEdits.RemoveRange(slowDoc, 100, 110, out _);               // the last part now starts at source frame 70
        check(CutEdits.TrimPart(gapped, 2, left: true, -10, out _).Cuts!.Parts is [_, { To: 60, Stretch: 3 }, { From: 60 }],
            "a part trimmed back to a stretched neighbour's frames meets it but doesn't merge with it");
        check(CutEdits.SetBlend(slowDoc, 1, true) is { Length: 140, Cuts.Parts: [_, { Frames: 60, Blend: true, Stretch: 1 }, _] },
            "a stretched part turned into a blend keeps its output length");
        check(TimelineSoundCuts.Spans(CutEdits.RemoveRange(slowDoc, 100, 110, out _), 0, 10).Length > 0, "sound cuts still find the removed frames");

        // At stretch 1 the conversions round exactly as Kept / Length did, .5 ties included.
        var tie = Doc(44) with { Cuts = new MotionCuts(44, [new MotionPart(0, 30)], []) };                 // Kept 30, Length 44
        check(CutEdits.TrimPart(tie, 0, left: false, -11, out _).Cuts!.Parts is [{ To: 22 }], "-11 output frames at 30/44 round to -8 source frames");
        var tieIn = Doc(100) with { Length = 75, Cuts = new MotionCuts(100, [new MotionPart(0, 2)], []) };  // Kept 2, Length 75
        check(CutEdits.TrimPart(tieIn, 0, left: false, 112, out _) is { Length: 188, Cuts.Parts: [{ To: 5 }] },
            "3 source frames brought back at 75/2 take 113 output frames");
        var tiny = CutEdits.CutAt(CutEdits.CutAt(Doc(100), 40), 41);                                     // parts 0-40, 40-41, 41-100
        var tinyCuts = tiny.Cuts!;
        var tinyBlend = CutEdits.SetBlend(tiny with { Cuts = tinyCuts with { Parts = tinyCuts.Parts.SetItem(1, tinyCuts.Parts[1] with { Stretch = 0.25 }) } }, 1, true);
        check(tinyBlend.Cuts!.Parts is [_, { Frames: 1, Blend: true, Stretch: 1 }, _] && Validates(tinyBlend.Cuts!),
            "a one-frame part at four times the speed turned into a blend keeps a frame");

        // SetPartLength: t3 at 45, t5 at 70, layer keys at 20, 40, 50, 60 and 90.
        var slowed = CutEdits.SetPartLength(three, 1, 60, out _);
        check(slowed is { Length: 140, Cuts.Parts: [{ Stretch: 1 }, { Stretch: 3 }, { Stretch: 1 }] } &&
              slowed.Cuts!.PartStart(1, 140) == 40 && slowed.Cuts.PartEnd(1, 140) == 100 && slowed.Cuts.PartEnd(0, 140) == 40,
            "playing the middle part over 60 frames triples its length; the parts around it keep their speed");
        check(Find(slowed, "t3")!.Start == 55 && Find(slowed, "t5")!.Start == 110 && Find(slowed, "t2")!.Start == 10 &&
              slowed.Motion[0].Keys.Select(k => k.Frame).SequenceEqual([20, 40, 70, 100, 130]),
            "events and keys inside the part stretch with it, those after it move, those before stay");
        var squeezed = CutEdits.SetPartLength(three, 1, 5, out var merged);
        check(squeezed.Length == 85 && squeezed.Motion[0].Keys.Select(k => k.Frame).SequenceEqual([20, 40, 43, 45, 75]) && merged == new CutRemoval(0, 0),
            "squeezing keys that land on frames of their own merges none of them");
        BoneTransform Moved(float x) => new(new Vector3(x, 0, 0), Quaternion.Identity, Vector3.One);
        var close = three with
        {
            Motion = [three.Motion[0] with
            {
                Keys = [new MotionKey(50, ImmutableDictionary<string, BoneTransform>.Empty.Add("a", Moved(1)).Add("b", Moved(1))),
                        new MotionKey(52, ImmutableDictionary<string, BoneTransform>.Empty.Add("a", Moved(2)))],
            }],
        };
        var joined = CutEdits.SetPartLength(close, 1, 5, out var joinedAway);                // 50 and 52 both land on 43
        check(joined.Motion[0].Keys is [{ Frame: 43 } key] && key.Bones["a"] == Moved(2) && key.Bones["b"] == Moved(1) && joinedAway.Keys == 1,
            "keys a squeeze puts on one frame merge, the later key's values winning, and the merge is counted");
        var merging = new TimelineEditor(close);
        check(merging.SetPartLength(1, 5) && merging.LastRemoval == new CutRemoval(0, 1), "Plays over says how many keys merged");
        check(CutEdits.SetPartLength(three, 1, 1, out _).Cuts!.Parts[1].Stretch == MotionPart.MinStretch &&
              CutEdits.SetPartLength(three, 1, 999, out _).Cuts!.Parts[1].Stretch == MotionPart.MaxStretch, "the stretch clamps");
        CutEdits.SetPartLength(three, 1, 999, out _).Cuts!.Validate();
        check(CutEdits.SetPartLength(slowed, 1, 20, out _) is { Length: 100 } back && back.Cuts!.Parts[1].Stretch == 1 &&
              Find(back, "t5")!.Start == 70, "back to normal speed, everything is where it was");
        // Normal speed: the same as SetPartLength back to the part's own frames while the clip's even stretch hasn't changed.
        var restored = CutEdits.SetPartLength(slowed, 1, 20, out _);
        check(CutEdits.ResetPartSpeed(slowed, 1, out _) is { Length: 100 } reset && reset.Cuts!.Parts[1].Stretch == 1 &&
              Find(reset, "t5")!.Start == 70 && Find(reset, "t3")!.Start == Find(restored, "t3")!.Start &&
              reset.Motion[0].Keys.Select(k => k.Frame).SequenceEqual(restored.Motion[0].Keys.Select(k => k.Frame)),
            "normal speed puts everything back where it was");
        // After the clip's length changed with a part slowed (Span 140, Length 150), round(L / S) through SetPartLength
        // can't land on 1; ResetPartSpeed sets it exactly and keeps the clip's even stretch (Length 150 * 100 / 140 = 107).
        var regrown = slowed with { Length = 150 };
        check(CutEdits.ResetPartSpeed(regrown, 1, out _) is { Length: 107 } normal && normal.Cuts!.Parts[1].Stretch == 1 && Validates(normal.Cuts!),
            "normal speed is exactly 1 after the clip's length changed");
        var blended = CutEdits.SetBlend(three, 1, true);
        check(ReferenceEquals(CutEdits.ResetPartSpeed(three, 1, out _), three) && ReferenceEquals(CutEdits.ResetPartSpeed(blended, 1, out _), blended) &&
              ReferenceEquals(CutEdits.ResetPartSpeed(slowed, 5, out _), slowed), "normal speed leaves a normal part, a blend part and a missing part alone");
        var blendPart = CutEdits.SetBlend(three, 1, true);
        check(ReferenceEquals(CutEdits.SetPartLength(blendPart, 1, 40, out _), blendPart), "a blend part has no speed");
        check(AnimationBakeRules.ChangesMotion(slowed) && AnimationEditService.RetimeSeconds(slowed) == 140 / 30f, "a slowed part bakes at the new length");

        var none = ImmutableDictionary<string, BoneTransform>.Empty;
        // Normal speed on the part slowed to 60 frames puts keys 49 and 50 both on 43.
        var resetting = new TimelineEditor(slowed with { Motion = [slowed.Motion[0] with { Keys = [new MotionKey(49, none), new MotionKey(50, none)] }] });
        check(resetting.ResetPartSpeed(1) && resetting.LastRemoval == new CutRemoval(0, 1), "Normal speed says how many keys merged");

        // Typing 1 and then 60 into Plays over: each keystroke counts from the document the field edit began on.
        var typing = new TimelineEditor(three);
        var typingSteps = typing.History.UndoCount;
        typing.BeginFieldEdit();
        typing.SetPartLength(1, 1);
        typing.SetPartLength(1, 60);
        typing.EndFieldEdit();
        var typed = CutEdits.SetPartLength(three, 1, 60, out _);
        check(typing.Document.Length == typed.Length && typing.Document.Cuts!.Parts[1].Stretch == typed.Cuts!.Parts[1].Stretch &&
              typing.Document.Events.Select(ev => ev.Start).SequenceEqual(typed.Events.Select(ev => ev.Start)) &&
              typing.Document.Motion[0].Keys.Select(k => k.Frame).SequenceEqual(typed.Motion[0].Keys.Select(k => k.Frame)) &&
              typing.History.UndoCount == typingSteps + 1,
            "typing a number into Plays over keys by key is the same as setting it once, as one undo step");

        // Typing 3 and then 30 into Blend frames: the 3 must not ripple the sound at 45 out of the 40-60 blend for good.
        var blendTyping = new TimelineEditor(CutEdits.SetBlend(three, 1, true));
        var blendSteps = blendTyping.History.UndoCount;
        blendTyping.BeginFieldEdit();
        blendTyping.SetBlendLength(1, 3);
        blendTyping.SetBlendLength(1, 30);
        blendTyping.EndFieldEdit();
        var blendTyped = CutEdits.SetBlendLength(CutEdits.SetBlend(three, 1, true), 1, 30, out _);
        check(blendTyping.Document.Length == blendTyped.Length && Find(blendTyping.Document, "t3")?.Start == 45 &&
              blendTyping.Document.Events.Select(ev => ev.Start).SequenceEqual(blendTyped.Events.Select(ev => ev.Start)) &&
              blendTyping.Document.Motion[0].Keys.Select(k => k.Frame).SequenceEqual(blendTyped.Motion[0].Keys.Select(k => k.Frame)) &&
              blendTyping.History.UndoCount == blendSteps + 1,
            "typing a number into Blend frames keys by key is the same as setting it once, as one undo step");

        // Parts 0-40, 40-55 played over 65 frames, 55-100: the last part starts at output 105, a float sum away from it.
        var boundary = CutEdits.SetPartLength(CutEdits.CutAt(CutEdits.CutAt(Doc(100), 40), 55), 1, 65, out _);
        var boundaryCuts = boundary.Cuts!;
        var removing = new TimelineEditor(boundary) { Playhead = 105 };
        check(boundary.Length == 150 && boundaryCuts.PartAt(boundaryCuts.PartStart(2, 150), 150) == 2 && boundaryCuts.PartAt(105, 150) == 2 &&
              !removing.Key(TimelineKey.RemoveBefore) && ReferenceEquals(removing.Document, boundary),
            "a part's start belongs to it with stretched parts before it, so Q there removes nothing of the part before");

        // Parts 0-20, 20-40 at a third of the speed, a blend over 40-60, 60-100: Length and Span 140.
        var rollCuts = new MotionCuts(100, [new MotionPart(0, 20), new MotionPart(20, 40, Stretch: 3), new MotionPart(40, 60, Blend: true), new MotionPart(60, 100)],
            [MotionJoin.ForCut, MotionJoin.ForCut, MotionJoin.ForCut]);
        var rolledSlow = CutEdits.TrimPart(Doc(100) with { Length = 140, Cuts = rollCuts }, 1, left: false, 9, out _);
        var rolledCuts = rolledSlow.Cuts!;
        check(rolledSlow.Length == 140 && rolledCuts.Span == 140 && rolledCuts.Parts is [_, { To: 43, Stretch: 3 }, { Frames: 11, Blend: true }, _] &&
              rolledCuts.PartEnd(0, 140) == 20 && rolledCuts.PartStart(3, 140) == 100 && rolledCuts.PartEnd(3, 140) == 140 && Validates(rolledCuts),
            "rolling a slowed part's end into a blend takes the blend's frames at the part's speed, so no other part moves");
        // Parts 0-40, a blend over 40-60, 60-80 at a third of the speed, 80-100: Length and Span 140.
        var rollLeftCuts = new MotionCuts(100, [new MotionPart(0, 40), new MotionPart(40, 60, Blend: true), new MotionPart(60, 80, Stretch: 3), new MotionPart(80, 100)],
            [MotionJoin.ForCut, MotionJoin.ForCut, MotionJoin.ForCut]);
        var rolledLeft = CutEdits.TrimPart(Doc(100) with { Length = 140, Cuts = rollLeftCuts }, 2, left: true, -9, out _);
        var rolledLeftCuts = rolledLeft.Cuts!;
        check(rolledLeft.Length == 140 && rolledLeftCuts.Span == 140 && rolledLeftCuts.Parts is [_, { Frames: 11, Blend: true }, { From: 57, Stretch: 3 }, _] &&
              rolledLeftCuts.PartEnd(0, 140) == 40 && rolledLeftCuts.PartStart(3, 140) == 120 && Validates(rolledLeftCuts),
            "rolling a slowed part's start into a blend does the same");

        // The last part slowed to 120 frames (Length 180), with a sound and a one-frame layer keyed at its last frame, 179.
        var slowEnd = CutEdits.SetPartLength(three, 2, 120, out _);
        var lastFrame = slowEnd with
        {
            Events = [.. slowEnd.Events, Ev("t7", TimelineLane.Sound, 179)],
            Motion = [.. slowEnd.Motion, new MotionLayer("m2", MotionLayerKind.Offset, "Offset", 179, 180, 0, 0, 1, PoseComponents.All,
                MotionInterpolation.Linear, [], [new MotionKey(179, none)])],
        };
        foreach (var squeezedEnd in (TimelineDocument[])[CutEdits.ResetPartSpeed(lastFrame, 2, out _), CutEdits.SetPartLength(lastFrame, 2, 40, out _)])
            check(squeezedEnd.Length == 100 && Find(squeezedEnd, "t7")!.Start == 99 && squeezedEnd.Motion[1] is { Start: 99, End: 100, Keys: [{ Frame: 99 }] },
                "squeezing the last part keeps what started in its last frame inside the clip");

        // Part 1 of this one plays 28.5 frames, shown as 29: typing 30 or 28 shows that number.
        var half = CutEdits.CutAt(CutEdits.CutAt(Doc(100), 41), 60) with { Length = 150 };
        int Shown(TimelineDocument d) => TimelineSnap.Round(d.Cuts!.PartEnd(1, d.Length) - d.Cuts.PartStart(1, d.Length));
        check(Shown(half) == 29 && Shown(CutEdits.SetPartLength(half, 1, 30, out _)) == 30 && Shown(CutEdits.SetPartLength(half, 1, 28, out _)) == 28,
            "Plays over shows the number typed into it, from a part of a half-frame length too");
    }

    private static bool Validates(MotionCuts cuts)
    {
        try
        {
            cuts.Validate();
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static void Blends(Action<bool, string> check)
    {
        var three = CutEdits.CutAt(CutEdits.CutAt(Doc(100), 40), 60);    // parts 0-40, 40-60, 60-100
        var blended = CutEdits.SetBlend(three, 1, true);
        check(blended is { Length: 100, Cuts.Parts: [{ Blend: false }, { From: 40, To: 60, Blend: true }, { Blend: false }] } &&
              blended.Events.SequenceEqual(three.Events) && CutEdits.SetBlend(blended, 1, false).Cuts!.Parts.SequenceEqual(three.Cuts!.Parts),
            "a part replaced with a blend keeps its frames, the length and the events; back again it is as before");
        var four = CutEdits.SetBlend(CutEdits.CutAt(three, 50), 1, true); // 0-40, 40-50 blend, 50-60, 60-100
        check(ReferenceEquals(CutEdits.SetBlend(three, 0, true), three) && ReferenceEquals(CutEdits.SetBlend(three, 2, true), three) &&
              ReferenceEquals(CutEdits.SetBlend(four, 2, true), four), "the first and last part, and a part next to a blend part, can't be one");
        check(ReferenceEquals(CutEdits.CutAt(blended, 50), blended), "C doesn't cut a blend part in two");
        var rolled = CutEdits.TrimPart(blended, 0, left: false, -5, out _);
        var rolledFar = CutEdits.TrimPart(blended, 2, left: true, -30, out _);
        check(rolled is { Length: 100, Cuts.Parts: [{ From: 0, To: 35 }, { From: 35, To: 60, Blend: true }, { From: 60, To: 100 }] } &&
              rolledFar is { Length: 100, Cuts.Parts: [{ To: 40 }, { From: 40, To: 41, Blend: true }, { From: 41, To: 100 }] },
            "a neighbour's edge at a blend part rolls: the blend shrinks or grows, each keeps a frame, and the length stays");
        var grownEnd = CutEdits.TrimPart(blended, 1, left: false, 10, out _);
        var grownStart = CutEdits.TrimPart(blended, 1, left: true, -5, out _);
        var shrunk = CutEdits.TrimPart(blended, 1, left: false, -5, out _);
        check(grownEnd is { Length: 110, Cuts.Parts: [{ To: 40 }, { From: 40, To: 70, Blend: true }, { From: 60, To: 100 }] } &&
              Find(grownEnd, "t5")!.Start == 80 && Find(grownEnd, "t2")!.Start == 10 &&
              grownStart is { Length: 105, Cuts.Parts: [{ To: 40 }, { Frames: 25, Blend: true }, { From: 60 }] } && Find(grownStart, "t3")!.Start == 50 &&
              shrunk is { Length: 95, Cuts.Parts: [_, { From: 40, To: 55, Blend: true }, { From: 60 }] } && Find(shrunk, "t5")!.Start == 65,
            "a blend part's own edges make it longer or shorter, and what follows moves");
        var thirty = CutEdits.SetBlendLength(blended, 1, 30, out _);
        thirty.Cuts!.Validate();
        check(thirty is { Length: 110, Cuts.Parts: [_, { Frames: 30, Blend: true }, { From: 60, To: 100 }] }, "Blend frames sets its length and moves what follows");
        var rolledIntoLong = CutEdits.TrimPart(thirty, 0, left: false, 25, out _);
        rolledIntoLong.Cuts!.Validate();
        check(rolledIntoLong is { Length: 110, Cuts.Parts: [{ To: 60 }, { Frames: 10, Blend: true }, { From: 60 }] },
            "rolling into a blend longer than the frames it replaced stops at the next part's source frames");
        check(CutEdits.SetBlend(thirty, 1, false) is { Length: 100, Cuts.Parts: [_, { From: 40, To: 60, Blend: false }, { From: 60 }] } back && back.Cuts!.Parts.Length == 3,
            "a blend longer than the source frames between its neighbours gives up the rest when it plays its motion again");
        var leftLast = CutEdits.RemovePart(thirty, 2, out _);
        leftLast.Cuts!.Validate();
        check(leftLast.Cuts!.Parts is [_, { From: 40, To: 70, Blend: false }], "a long blend part left last plays its own motion from where it started");
        check(CutEdits.RemovePart(blended, 2, out _).Cuts!.Parts is [_, { Blend: false }], "a blend part left last plays its own motion again");
        var gapped = CutEdits.SetBlend(CutEdits.RemoveRange(three, 40, 50, out _), 1, true);    // 0-40, 50-60 blend, 60-100, Length 90
        var longer = CutEdits.SetBlendLength(gapped, 1, 20, out _);                              // the blend 50-70, past the next part's 60
        check(CutEdits.SetBlend(longer, 1, false) is { Length: 100, Cuts.Parts: [{ To: 40 }, { From: 40, To: 60, Blend: false }, { From: 60 }] } motion &&
              Validates(motion.Cuts!), "a blend that plays its motion again moves between its neighbours' source frames");
        check(CutEdits.RemoveRange(blended, 45, 50, out _) is { Length: 95, Cuts.Parts: [{ To: 40 }, { Frames: 15, Blend: true }, { From: 60 }] },
            "frames removed from a blend's middle leave one shorter blend");
        check(TimelineSoundCuts.Spans(longer, 0, 10).IsEmpty && TimelineSoundCuts.Spans(gapped, 0, 10).SequenceEqual([new TimelineAudioSpan(40 / 30.0, 10 / 30.0)]),
            "a sound across a blend loses the frames between its neighbours the blend doesn't play");
        check(MotionCutter.Window(blended.Cuts!, 0, 100) == (0, 0) && MotionCutter.Window(blended.Cuts!, 1, 100) == (0, 0) &&
              MotionCutter.Window(three.Cuts!, 0, 100) != (0, 0), "the joins at a blend part's edges blend nothing");
        var editor = new TimelineEditor(three) { Loops = false };
        editor.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 1));
        check(editor.Key(TimelineKey.Blend) && editor.Document.Cuts!.Parts[1].Blend && editor.Key(TimelineKey.Blend) && !editor.Document.Cuts!.Parts[1].Blend &&
              editor.Undo() && editor.Document.Cuts!.Parts[1].Blend, "B turns the selected part into a blend and back, one undo step each");
    }

    /// <summary>A part's body dragged right leaves a gap before it that a blend part fills; dragged back, the blend shrinks and goes.</summary>
    private static void MoveParts(Action<bool, string> check)
    {
        var three = CutEdits.CutAt(CutEdits.CutAt(Doc(100), 40), 60);    // parts 0-40, 40-60, 60-100
        var opened = CutEdits.MovePart(three, 1, 10, out _);
        check(opened is { Length: 110, Cuts.Parts: [{ From: 0, To: 40 }, { From: 40, To: 50, Blend: true }, { From: 40, To: 60 }, { From: 60, To: 100 }] } &&
              Validates(opened.Cuts!), "dragging a part right inserts a blend before it and moves what follows");
        check(opened.Cuts!.Joins.Length == 3 && opened.Cuts.Joins[0] == three.Cuts!.Joins[0], "the join before the new blend keeps its setting");
        check(Find(opened, "t3")!.Start == 55 && Find(opened, "t5")!.Start == 80 && Find(opened, "t2")!.Start == 10,
            "events in and after the dragged part move with it, those before stay");
        var grown = CutEdits.MovePart(opened, 2, 5, out _);
        check(grown is { Length: 115, Cuts.Parts: [_, { Frames: 15, Blend: true }, _, _] } && Validates(grown.Cuts!), "dragging right again makes the blend longer");
        var shrunk = CutEdits.MovePart(opened, 2, -4, out _);
        check(shrunk is { Length: 106, Cuts.Parts: [_, { Frames: 6, Blend: true }, _, _] } && Validates(shrunk.Cuts!), "dragging left makes the blend shorter");
        var closed = CutEdits.MovePart(opened, 2, -10, out _);
        check(closed is { Length: 100, Cuts.Parts: [{ To: 40 }, { From: 40, To: 60 }, _] } && closed.Cuts!.Joins[0] == three.Cuts!.Joins[0] && Validates(closed.Cuts!),
            "at zero frames the blend goes and the parts meet with their old join");
        check(ReferenceEquals(CutEdits.MovePart(three, 1, -5, out _), three) && ReferenceEquals(CutEdits.MovePart(three, 1, 0, out _), three),
            "a left drag without a blend before the part changes nothing");
        check(ReferenceEquals(CutEdits.MovePart(three, 0, 10, out _), three), "the first part does not move");
        check(ReferenceEquals(CutEdits.MovePart(opened, 1, 10, out _), opened), "a blend part's body does not move");

        var stretched = three with { Length = 200 };
        check(CutEdits.MovePart(stretched, 1, 10, out _) is { Length: 210, Cuts.Parts: [_, { Frames: 5, Blend: true }, _, _] },
            "on a clip stretched to twice its length, 10 output frames are a 5-frame blend");
        var slow = three with { Length = 140, Cuts = three.Cuts! with { Parts = three.Cuts.Parts.SetItem(1, three.Cuts.Parts[1] with { Stretch = 3 }) } };
        check(CutEdits.MovePart(slow, 1, 10, out _) is { Length: 150, Cuts.Parts: [_, { Frames: 10, Blend: true }, { Stretch: 3 }, _] },
            "a blend before a slowed part plays at normal speed");

        // Played faster than its frames, a blend's shown length rounds: a drag back to where it began must not round it again.
        var fast = TimelineEdits.SetLength(CutEdits.MovePart(three, 1, 3, out _), 55, scaleEvents: true);
        check(ReferenceEquals(CutEdits.MovePart(fast, 2, 0, out _), fast), "a drag back to its start leaves a blend played faster as it was");

        var full = CutEdits.CutAt(Doc(TimelineDocument.MaxLength - 5), 40);
        var capped = CutEdits.MovePart(full, 1, 50, out _);
        check(capped is { Cuts.Parts: [_, { Frames: 5, Blend: true }, _] } && capped.Length == TimelineDocument.MaxLength,
            "a drag past the longest clip stops at it");

        var repeat = Doc(130) with { Cuts = new MotionCuts(100, [new(0, 60), new(30, 60), new(60, 100)], [MotionJoin.ForCut, MotionJoin.ForCut]) };
        var repeatOpened = CutEdits.MovePart(repeat, 1, 10, out _);
        check(repeatOpened is { Length: 140, Cuts.Parts: [_, { Frames: 10, Blend: true }, { From: 30, To: 60 }, _] } && Validates(repeatOpened.Cuts!),
            "a part that plays frames again can move too");

        var many = Doc(1024) with
        {
            Cuts = new MotionCuts(1024, [.. Enumerable.Range(0, MotionCuts.MaxParts).Select(i => new MotionPart(i * 2, i * 2 + 2))],
                [.. Enumerable.Repeat(MotionJoin.ForCut, MotionCuts.MaxParts - 1)]),
        };
        check(ReferenceEquals(CutEdits.MovePart(many, 1, 10, out _), many), "at the most parts no blend is inserted");
    }

    private static void Bake(Action<bool, string> check)
    {
        var doc = Doc(100);
        var cutDoc = CutEdits.RemoveRange(doc, 40, 60, out _);
        check(AnimationBakeRules.ChangesMotion(cutDoc) && AnimationEditService.RetimeSeconds(cutDoc) == 80 / 30f &&
              AnimationEditService.RetimeSeconds(CutEdits.SetSeam(doc, MotionJoin.ForSeam)) == 100 / 30f &&
              AnimationEditService.RetimeSeconds(doc) == null && !AnimationBakeRules.ChangesMotion(doc),
            "cuts bake and always carry the output length; an untouched document bakes nothing");
        check(AnimationBakeRules.ChangesMotion(CutEdits.SetEase(doc, 30)) && AnimationEditService.RetimeSeconds(CutEdits.SetEase(doc, 30)) == 100 / 30f,
            "an eased start bakes at the same length");
        // A save that cuts or stretches leaves a timeline in other frames than the motion from before it: the
        // window reads the saved file back as it is, and Edit again brings the cuts and layers back.
        check(AnimationBakeRules.KeepsLayersOverSave(doc) && !AnimationBakeRules.KeepsLayersOverSave(cutDoc) &&
              !AnimationBakeRules.KeepsLayersOverSave(doc with { Length = 120 }) && !AnimationBakeRules.KeepsLayersOverSave(CutEdits.SetEase(doc, 30)) &&
              !AnimationBakeRules.KeepsLayersOverSave(doc with { ExcludedBones = ["j_kosi"] }),
            "only a save that keeps the motion's frames goes on editing its layers on the motion from before");
        var options = new JsonSerializerOptions { IncludeFields = true };
        var journalJson = JsonSerializer.Serialize(new AnimationTimelineEdit(false, 0, 80 / 30f, [], null, cutDoc.Cuts), options);
        check(JsonSerializer.Deserialize<AnimationTimelineEdit>(journalJson, options)!.Cuts!.Parts.Length == 2 &&
              JsonSerializer.Deserialize<AnimationTimelineEdit>("{\"Startup\":false,\"EntryIndex\":0,\"DurationSeconds\":null}", options)!.Cuts == null,
            "journals carry cuts, and older ones load without");
        var cutSounds = ImmutableDictionary<string, string>.Empty.Add("sound/instant_edit/song_cut_ab.scd", "sound/test/song.scd");
        var withSounds = JsonSerializer.Serialize(new AnimationTimelineEdit(false, 0, 80 / 30f, [], null, cutDoc.Cuts, cutSounds), options);
        check(JsonSerializer.Deserialize<AnimationTimelineEdit>(withSounds, options)!.CutSounds!["sound/instant_edit/song_cut_ab.scd"] == "sound/test/song.scd" &&
              JsonSerializer.Deserialize<AnimationTimelineEdit>(journalJson, options)!.CutSounds == null,
            "journals carry the sounds a save cut and what they were cut from, and older ones load without");
        // A save's partner tracks go to the bake only: a journal never holds them.
        var track = new LinkTrack([new MotionTransform(Vector3.Zero, Quaternion.Identity, Vector3.One)], [new MotionTransform(Vector3.UnitX, Quaternion.Identity, Vector3.One)], 0);
        var linked = new AnimationTimelineEdit(false, 0, null, [])
        {
            Links = new MotionLinkSet(ImmutableDictionary<string, LinkTrack>.Empty.Add("m1", track)),
        };
        var linkedJson = JsonSerializer.Serialize(linked, options);
        check(linked.Links != null && System.Text.Json.Nodes.JsonNode.Parse(linkedJson)!.AsObject() is var edit && !edit.ContainsKey("Links") &&
              JsonSerializer.Deserialize<AnimationTimelineEdit>(linkedJson, options)!.Links == null,
            "a journal leaves a save's partner tracks out, and loads without them");
    }

    private static void Editor(Action<bool, string> check)
    {
        var doc = Doc(100);
        var g = new TimelineGeometry(100, 20, 20, 5, 9, 0, 0, 30);
        var view = new TimelineView(0, 4, 400);                          // 4 px per frame
        var two = CutEdits.RemoveRange(doc, 40, 60, out _);              // boundary at output 40 = x 260
        TimelineHit At(TimelineDocument d, float x, float y = 35, bool loops = false) =>
            g.HitTest(d, TimelineLayout.Build(d), view, new Vector2(x, y), loops);
        check(At(two, 150) is { Part: TimelinePart.ClipPart, Cut: 0 } && At(two, 258) is { Part: TimelinePart.ClipRight, Cut: 0 } &&
              At(two, 262) is { Part: TimelinePart.ClipLeft, Cut: 1 }, "parts and their edges");
        check(At(two, 260 - 24) is { Part: TimelinePart.JoinEdge, Cut: 0 } && At(two, 245) is { Part: TimelinePart.Join, Cut: 0 },
            "a centered 12-frame join: its edge 6 frames out, its body");
        var looped = CutEdits.SetSeam(two, MotionJoin.ForSeam);         // Before, frames 68-80 = x 372-420
        check(At(looped, 372, loops: true).Part == TimelinePart.SeamEdge && At(looped, 385, loops: true).Part == TimelinePart.Seam &&
              At(looped, 385, loops: false).Part == TimelinePart.ClipPart && At(looped, 419, loops: true) is { Part: TimelinePart.ClipRight, Cut: 1 },
            "the seam is hit only on a looping clip; the clip's end stays a trim edge");
        var editor = new TimelineEditor(doc) { Loops = false };
        editor.Playhead = 30;
        check(editor.Key(TimelineKey.Cut) && editor.Document.Cuts!.Parts.Length == 2, "C cuts at the playhead");
        editor.Playhead = 70;
        check(editor.Key(TimelineKey.RemoveAfter) && editor.Document.Length == 70, "W removes from the playhead to the part's end");
        check(!editor.SetSeam(MotionJoin.ForSeam) && !editor.SetEase(30), "a clip that doesn't loop takes no seam");
        editor.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 0));
        check(editor.Key(TimelineKey.Delete) && editor.Document.Length == 40 && editor.Undo() && editor.Document.Length == 70, "Delete removes a part; undo brings it back");
        var undoing = new TimelineEditor(Doc(100)) { Loops = false };
        undoing.Playhead = 60;
        undoing.Key(TimelineKey.Cut);
        undoing.Playhead = 30;
        undoing.Key(TimelineKey.Cut);
        undoing.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 1));
        check(undoing.Undo() && undoing.Document.Cuts!.Parts.Length == 2 && undoing.SelectedCut == null,
            "undoing a cut drops the selected part, whose number now belongs to another part");
        var later = new TimelineEditor(Doc(100)) { Loops = false };
        later.Playhead = 30;
        later.Key(TimelineKey.Cut);
        later.Playhead = 60;
        later.Key(TimelineKey.Cut);
        later.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 1));
        later.Playhead = 80;
        check(later.Key(TimelineKey.Cut) && later.Document.Cuts!.Parts.Length == 4 && later.SelectedCut == new TimelineCutSelection(TimelineCutTarget.Part, 1),
            "cutting a later part keeps the selected part, whose number and place stay");
        later.SelectCut(new TimelineCutSelection(TimelineCutTarget.Join, 0));
        check(later.SetJoin(0, later.Document.Cuts!.Joins[0] with { Frames = 20 }) && later.Document.Cuts!.Joins[0].Frames == 20 &&
              later.SelectedCut == new TimelineCutSelection(TimelineCutTarget.Join, 0),
            "editing the selected join's blend keeps it selected");
        later.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 1));
        check(later.SetPartLength(0, 45) && later.Undo() && later.SelectedCut == new TimelineCutSelection(TimelineCutTarget.Part, 1),
            "stretching an earlier part, and undoing it, keeps the selected part, which only moved");
        // Q at 50, on the part playing 30 to 70, removes 30 to 50: the events starting at 30 and 45, and the key at 40.
        editor.Playhead = 50;
        check(editor.Key(TimelineKey.RemoveBefore) && editor.Document.Length == 50 && editor.LastRemoval == new CutRemoval(2, 1),
            "Q removes from the part's start to the playhead and says what went");
        editor.Press(At(editor.Document, 150, 200));
        check(editor.LastRemoval == null, "the next click forgets what the last cut removed");

        var dragging = new TimelineEditor(two) { Snap = false };
        dragging.Press(At(two, 419));                                     // the clip's end, frame 80
        dragging.Drag(70);
        dragging.Release();
        check(dragging.Document is { Length: 70, Cuts.Parts: [_, { To: 90 }] } && dragging.Undo() && dragging.Document.Length == 80,
            "dragging the clip's end trims it as one undo step");
        dragging.Press(At(two, 236));                                     // the join's left edge, frame 34
        dragging.Drag(31);
        dragging.Release();
        check(dragging.Document.Cuts!.Joins[0].Frames == 18 && dragging.SelectedCut == new TimelineCutSelection(TimelineCutTarget.Join, 0),
            "dragging a centred blend's edge 3 frames out makes it 6 frames longer");
        var clicking = new TimelineEditor(two);
        void Click(float x) { clicking.Press(At(two, x)); clicking.Release(); }
        Click(245);                                                       // the join's body, frame 36 of part 0
        var first = clicking.SelectedCut;
        Click(245);
        var second = clicking.SelectedCut;
        Click(245);
        var third = clicking.SelectedCut;
        Click(270);                                                       // the join's body, frame 42 of part 1
        check(first == new TimelineCutSelection(TimelineCutTarget.Join, 0) && second == new TimelineCutSelection(TimelineCutTarget.Part, 0) &&
              third == first && clicking.SelectedCut == new TimelineCutSelection(TimelineCutTarget.Part, 1),
            "a selected blend clicked again selects the part under the pointer, and once more the blend");

        var three = CutEdits.CutAt(CutEdits.CutAt(Doc(100), 40), 60);    // parts 0-40, 40-60, 60-100
        var stretching = new TimelineEditor(three) { Snap = false };
        stretching.Press(At(three, 339), shift: true);   // just left of the boundary at frame 60: the middle part's right edge
        stretching.Drag(100);
        stretching.Release();
        check(stretching.Document is { Length: 140, Cuts.Parts: [_, { Stretch: 3 }, _] } && stretching.Undo() && stretching.Document.Length == 100,
            "Shift+drag on a part's end plays it slower, as one undo step");
        var cancelled = new TimelineEditor(three) { Snap = false };
        cancelled.Press(At(three, 339), shift: true);
        cancelled.Drag(100);
        cancelled.Cancel();
        check(cancelled.Document.Length == 100, "Escape cancels the stretch");
        // Keys at 50 and 52 both land on 43 when the middle part's end is dragged from 60 to 45.
        var closeKeys = three with
        {
            Motion = [three.Motion[0] with { Keys = [new MotionKey(50, ImmutableDictionary<string, BoneTransform>.Empty), new MotionKey(52, ImmutableDictionary<string, BoneTransform>.Empty)] }],
        };
        var squeezing = new TimelineEditor(closeKeys) { Snap = false };
        squeezing.Press(At(closeKeys, 339), shift: true);
        squeezing.Drag(45);
        squeezing.Release();
        check(squeezing.Document.Length == 85 && squeezing.LastRemoval == new CutRemoval(0, 1), "Shift+drag says how many keys merged");
        var trimming = new TimelineEditor(three) { Snap = false };
        trimming.Press(At(three, 339));
        trimming.Drag(50);
        trimming.Release();
        check(trimming.Document.Cuts!.Parts[1].Stretch == 1, "without Shift the edge trims as before");
        // Played 1.5 times as long, part 1 (source 41-60) runs from output 61.5 to 90: 28.5 frames.
        var wide = CutEdits.CutAt(CutEdits.CutAt(Doc(100), 41), 60) with { Length = 150 };
        var wideCuts = CutEdits.CutsOf(wide);
        var still = new TimelineEditor(wide) { Snap = false };
        var stillSteps = still.History.UndoCount;
        still.Press(At(wide, 459), shift: true);                          // frame 89.75, part 1's right edge
        still.Drag(89.75f);
        still.Release();
        check(wideCuts.PartEnd(1, 150) - wideCuts.PartStart(1, 150) == 28.5 && At(wide, 459) is { Part: TimelinePart.ClipRight, Cut: 1 } &&
              ReferenceEquals(still.Document, wide) && still.History.UndoCount == stillSteps,
            "a Shift press on a part's end that doesn't move changes nothing, even on a part of a half-frame length");
        check(CutEdits.StretchPart(three, 1, 40, out _) is { Length: 140, Cuts.Parts: [_, { Stretch: 3 }, _] } sp &&
              CutEdits.SetPartLength(three, 1, 60, out _) is { } sl && sl.Length == sp.Length && sl.Cuts!.Parts[1].Stretch == sp.Cuts!.Parts[1].Stretch,
            "stretching a part by 40 frames is the same edit as setting it to play over 60");

        var moving = new TimelineEditor(three) { Snap = false };
        moving.Press(At(three, 300));                                     // frame 50, part 1's body
        moving.Drag(60);
        moving.Release();
        check(moving.Document is { Length: 110, Cuts.Parts: [_, { Frames: 10, Blend: true }, { From: 40, To: 60 }, _] } &&
              moving.SelectedCut == new TimelineCutSelection(TimelineCutTarget.Part, 2) && moving.Undo() && moving.Document.Length == 100,
            "dragging a part's body right leaves a gap a blend fills, keeps the part selected, as one undo step");
        var clickingPart = new TimelineEditor(three) { Snap = false };
        var partSteps = clickingPart.History.UndoCount;
        clickingPart.Press(At(three, 300));
        clickingPart.Release();
        check(ReferenceEquals(clickingPart.Document, three) && clickingPart.History.UndoCount == partSteps &&
              clickingPart.SelectedCut == new TimelineCutSelection(TimelineCutTarget.Part, 1), "a click on a part's body only selects it");
        var cancelledMove = new TimelineEditor(three) { Snap = false };
        cancelledMove.Press(At(three, 300));
        cancelledMove.Drag(60);
        cancelledMove.Cancel();
        check(cancelledMove.Document.Length == 100 && cancelledMove.SelectedCut == new TimelineCutSelection(TimelineCutTarget.Part, 1),
            "Escape cancels the move and keeps the part selected");
        var firstPart = new TimelineEditor(three) { Snap = false };
        firstPart.Press(At(three, 180));                                  // frame 20, part 0's body
        firstPart.Drag(30);
        firstPart.Release();
        check(ReferenceEquals(firstPart.Document, three), "the first part's body doesn't move");

        var eased = CutEdits.SetEase(two, 20);                            // frames 0-20 = x 100-180
        check(At(eased, 180, loops: true).Part == TimelinePart.EaseEdge && At(eased, 150, loops: true).Part == TimelinePart.Seam &&
              At(eased, 180).Part == TimelinePart.ClipPart, "the ease's edge and body are hit only on a looping clip");
        var easing = new TimelineEditor(eased) { Snap = false, Loops = true };
        var steps = easing.History.UndoCount;
        easing.Press(At(eased, 180, loops: true));
        easing.Drag(26);
        easing.Release();
        check(easing.Document.Cuts!.Ease == 26 && easing.History.UndoCount == steps + 1 &&
              easing.SelectedCut == new TimelineCutSelection(TimelineCutTarget.Seam, -1),
            "dragging the ease's edge sets its length as one undo step and selects the seam");
        var endEased = CutEdits.SetEase(two, 20, atEnd: true);            // output frames 60-80 = x 340-420
        check(At(endEased, 340, loops: true).Part == TimelinePart.EaseEdge && At(endEased, 380, loops: true).Part == TimelinePart.Seam,
            "an end's ease is hit at the end");
        var easingEnd = new TimelineEditor(endEased) { Snap = false, Loops = true };
        easingEnd.Press(At(endEased, 340, loops: true));
        easingEnd.Drag(56);
        easingEnd.Release();
        check(easingEnd.Document.Cuts is { Ease: 24, EaseEnd: true }, "dragging an end's ease edge left makes it longer");

        // Play it again: a longer length plays on from the start, as one undo step; off, it stretches as before.
        var playing = new TimelineEditor(Doc(100)) { Loops = false, PlayOnLength = true };
        var unplayed = playing.Document;
        check(playing.SetLength(140) && CutEdits.CutsOf(playing.Document).Parts.SequenceEqual([new MotionPart(0, 100), new(0, 40)]) &&
              playing.Undo() && Equals(playing.Document, unplayed), "Play it again plays on from the start; one undo puts it back");
        check(!playing.SetLength(TimelineDocument.MaxLength + 1) && playing.LastNotice == TimelineWindowViews.RepeatTooLong && ReferenceEquals(playing.Document, unplayed),
            "Play it again past 10 minutes changes nothing and says why");
        var shortPlaying = new TimelineEditor(Doc(20)) { Loops = false, PlayOnLength = true };
        var shortUnplayed = shortPlaying.Document;
        check(!shortPlaying.SetLength(TimelineDocument.MaxLength) && shortPlaying.LastNotice == TimelineWindowViews.RepeatTooManyParts &&
              ReferenceEquals(shortPlaying.Document, shortUnplayed), "Play it again that would make too many parts changes nothing and says why");
        var stretchingLength = new TimelineEditor(Doc(100)) { Loops = false };
        check(stretchingLength.SetLength(140) && stretchingLength.Document is { Length: 140, Cut: false }, "with Play it again off a new length stretches");
        var playDragging = new TimelineEditor(Doc(100)) { Snap = false, PlayOnLength = true };
        playDragging.Press(At(playDragging.Document, 500, 10));           // the ruler's end, frame 100
        playDragging.Drag(140);
        playDragging.Release();
        check(CutEdits.CutsOf(playDragging.Document).Parts.SequenceEqual([new MotionPart(0, 100), new(0, 40)]) && playDragging.Undo() && playDragging.Document.Length == 100,
            "dragging the ruler's end with Play it again plays on, as one undo step");

        // Repeat part: one undo step, and the selection never points past the parts.
        var repeating = new TimelineEditor(three) { Loops = false };
        repeating.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 1));
        check(repeating.RepeatSelectedPart() && repeating.Document.Length == 120 &&
              CutEdits.CutsOf(repeating.Document).Parts.SequenceEqual([new MotionPart(0, 40), new(40, 60), new(40, 60), new(60, 100)]), "Repeat part plays the part again after itself");
        check(repeating.Undo() && Equals(repeating.Document, three) &&
              repeating.SelectedCut is { Index: var repeatedIndex } && repeatedIndex < CutEdits.CutsOf(repeating.Document).Parts.Length,
            "one undo after Repeat part puts the clip back, and the selected part is still there");
        check(repeating.Repeat(45, 60, true) && repeating.Document.Events.Length == three.Events.Length + 1, "Repeat frames with copy copies the sound in the range");
        var huge = new TimelineEditor(Doc(17950)) { Loops = false };
        var hugeDoc = huge.Document;
        check(!huge.Repeat(0, 100, false) && huge.LastNotice == TimelineWindowViews.RepeatTooLong && ReferenceEquals(huge.Document, hugeDoc),
            "a repeat past 10 minutes changes nothing and says why");
        var crowded = new TimelineEditor(CutEdits.PlayOn(Doc(2), 1022, out _)) { Loops = false };
        var crowdedDoc = crowded.Document;
        crowded.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 0));
        check(!crowded.Repeat(0, crowdedDoc.Length, false) && crowded.LastNotice == TimelineWindowViews.RepeatTooManyParts && ReferenceEquals(crowded.Document, crowdedDoc),
            "a repeat that would make too many parts changes nothing and says why");
        var fullEditor = new TimelineEditor(Doc(2048) with { Cuts = new MotionCuts(2048, [.. Enumerable.Range(0, CutEdits.MaxPlayOnParts).Select(i => new MotionPart(4 * i, 4 * i + 4))],
            [.. Enumerable.Repeat(MotionJoin.ForCut, CutEdits.MaxPlayOnParts - 1)]) }) { Loops = false };
        fullEditor.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 0));
        check(!fullEditor.RepeatSelectedPart() && fullEditor.LastNotice == TimelineWindowViews.RepeatTooManyParts, "Repeat part at the most parts changes nothing and says why");

        // Repeat part copies exactly the part, whose output edges fall between frames, and leaves its neighbours alone.
        var uneven = Doc(100) with { Length = 103, Cuts = new MotionCuts(100, [new(0, 30), new(30, 47, Stretch: 1.2), new(47, 100)], [MotionJoin.ForCut, MotionJoin.ForCut]) };
        var exact = new TimelineEditor(uneven) { Loops = false };
        exact.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 1));
        check(exact.RepeatSelectedPart() && CutEdits.CutsOf(exact.Document).Parts.SequenceEqual([new MotionPart(0, 30), new(30, 47, Stretch: 1.2), new(30, 47, Stretch: 1.2), new(47, 100)]) &&
              Validates(exact.Document.Cuts!), "Repeat part copies the stretched part exactly, its neighbours untouched");
        check(ReferenceEquals(CutEdits.RepeatPart(uneven, 3, out _, out var missingLimit), uneven) && missingLimit == CutLimit.None, "a part that isn't there repeats nothing, and not for length");

        // The notice names length only when length is why nothing changed.
        var nearBlend = Doc(17990) with { Cuts = new MotionCuts(17990, [new(0, 40), new(40, 50, Blend: true), new(50, 17990)], [MotionJoin.ForCut, MotionJoin.ForCut]) };
        var blendOnly = new TimelineEditor(nearBlend) { Loops = false };
        check(!blendOnly.Repeat(42, 48, false) && blendOnly.LastNotice == null, "a blend-only range near the limit changes nothing without the length notice");
        check(!blendOnly.Repeat(0, 40, false) && blendOnly.LastNotice == TimelineWindowViews.RepeatTooLong, "a range that would pass the limit near it says so");
        MotionCuts Tail(double stretch) => new(16500, [new(0, 16000), new(16000, 16500, Stretch: stretch)], [MotionJoin.ForCut]);
        var fitting = new TimelineEditor(Doc(16500) with { Length = 17000, Cuts = Tail(2) }) { Loops = false };
        fitting.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 1));
        check(fitting.RepeatSelectedPart() && fitting.Document.Length == TimelineDocument.MaxLength && fitting.LastNotice == null,
            "a stretched part whose copy reaches 10 minutes exactly repeats, without the notice");
        var passing = new TimelineEditor(Doc(16500) with { Length = 17001, Cuts = Tail(2.002) }) { Loops = false };
        passing.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 1));
        check(!passing.RepeatSelectedPart() && passing.LastNotice == TimelineWindowViews.RepeatTooLong, "a stretched part whose copy passes 10 minutes is refused with the notice");
    }

    private static void Ripple(Action<bool, string> check)
    {
        var doc = Doc(100);
        var cut = CutEdits.RemoveRange(doc, 40, 60, out var gone);
        check(cut.Length == 80 && cut.Cuts is { Parts: [{ From: 0, To: 40 }, { From: 60, To: 100 }], Joins: [var j] } && j == MotionJoin.ForCut,
            "removing 40-60 leaves two parts and a default join");
        check(Find(cut, "t1")!.Duration == 80 && Find(cut, "t2")!.Start == 10 && Find(cut, "t3") == null &&
              Find(cut, "t4") is { Start: 30, Duration: 10 } && Find(cut, "t5")!.Start == 50 && Find(cut, "t6")!.Start == 40,
            "events ripple: inside goes, spanning shortens, after moves left, locked moves to the cut");
        check(cut.Motion[0] is { Start: 20, End: 70 } m && m.Keys.Select(k => k.Frame).SequenceEqual([20, 40, 70]) && gone == new CutRemoval(1, 2),
            "a key at the range's start goes, the key at its end lands on it");
        check(ReferenceEquals(CutEdits.CutAt(cut, 40), cut) && CutEdits.CutAt(doc, 30).Cuts!.Parts.Length == 2 && CutEdits.CutAt(doc, 30).Length == 100,
            "a cut on a boundary changes nothing; a new cut keeps the length");
        var back = CutEdits.TrimPart(cut, 1, left: true, -20, out _);
        check(back.Cuts == null && back.Length == 100 && Find(back, "t5")!.Start == 70, "trimming back over the removed frames merges the parts");
        var half = CutEdits.TrimPart(cut, 1, left: true, -10, out _);
        check(half.Cuts!.Parts[1] == new MotionPart(50, 100) && half.Length == 90 && Find(half, "t5")!.Start == 60, "a partial trim back inserts frames");
        var stretched = CutEdits.RemoveRange(doc with { Length = 200 }, 80, 120, out _);
        check(stretched.Length == 160 && stretched.Cuts!.Parts[1].From == 60, "a stretch maps output frames to source frames");
        var slowEnd = CutEdits.SetEase(doc, 30);
        check(CutEdits.SetEase(doc, 90).Cuts!.Ease == 60 && CutEdits.SetEase(CutEdits.SetEase(doc, 20), 0).Cuts == null &&
              CutEdits.SetEase(doc, 20, atEnd: true).Cuts is { Ease: 20, EaseEnd: true } && CutEdits.SetEase(slowEnd, 30, atEnd: true).Cuts!.EaseEnd,
            "an ease clamps to 60, takes a side, and none leaves the motion whole");
        check(ReferenceEquals(CutEdits.RemoveRange(doc, 1, 100, out _), doc), "a cut leaving under 2 frames is refused");
        var expression = doc with { Expression = true };
        check(ReferenceEquals(CutEdits.RemoveRange(expression, 10, 20, out _), expression), "an expression's timeline is never cut");
        check(CutEdits.SetJoin(cut, 0, new MotionJoin(90, JoinPlacement.After)).Cuts!.Joins[0] == new MotionJoin(60, JoinPlacement.After), "blends clamp to 60");
        check(cut is { MotionLength: 100, KeptFrames: 80, Cut: true, Stretched: false } && doc is { Cut: false, Stretched: false, KeptFrames: 100 } &&
              stretched is { KeptFrames: 80, Stretched: true }, "a document knows its motion's length, the frames it keeps and whether it is cut or stretched");
    }
}
