using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Which race a motion is built for, from its body bone lengths, and what a save does with it: a header naming another
/// race than the motion's is set to the motion's race, and a save that would leave the body fitting no race is refused.
/// Lengths are the vanilla rest lengths measured 2026-11-18; races without measured values get made-up proportions.
/// </summary>
internal static class RaceFitFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Verdicts(check);
        SaveRules(check, reject);
        Notes(check);
        Measures(check);
    }

    /// <summary>A file opened again isn't sampled again: measures are kept by file, binding and skeleton, the newest 64.</summary>
    private static void Measures(Action<bool, string> check)
    {
        var kept = new MeasuredLengths();
        var runs = 0;
        ImmutableDictionary<string, float> Get(string key, bool fail = false) => kept.GetOrMeasureAsync(key, () =>
        {
            runs++;
            return fail ? Task.FromException<ImmutableDictionary<string, float>>(new InvalidDataException("unreadable"))
                : Task.FromResult(ImmutableDictionary<string, float>.Empty.Add("j_kubi", runs));
        }).GetAwaiter().GetResult();
        var first = MeasuredLengths.Key("file", 0, "loop", "skeleton");
        var once = Get(first);
        check(ReferenceEquals(Get(first), once) && runs == 1, "a file measured once isn't measured again");
        Get(MeasuredLengths.Key("file", 0, "loop", "other skeleton"));
        Get(MeasuredLengths.Key("saved", 0, "loop", "skeleton"));
        Get(MeasuredLengths.Key("file", 1, "start", "skeleton"));
        check(runs == 4, "another skeleton, file or binding is measured on its own");
        var failing = MeasuredLengths.Key("broken", 0, "loop", "skeleton");
        var failed = false;
        try { Get(failing, fail: true); }
        catch (InvalidDataException) { failed = true; }
        Get(failing);
        check(failed && runs == 6, "a measure that fails isn't kept");
        for (var i = 0; i < MeasuredLengths.Capacity; i++)
            Get(MeasuredLengths.Key($"more {i}", 0, "loop", "skeleton"));
        var before = runs;
        Get(first);
        check(kept.Count == MeasuredLengths.Capacity && runs == before + 1, "only the newest measures are kept");
    }

    // j_sebo_b, j_sebo_c, j_kubi, j_kao, j_sako, j_ude_a, j_ude_b, j_te, j_asi_a, j_asi_b, j_asi_c, j_asi_d, j_asi_e, in cm.
    private static readonly string[] Measured =
        ["j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_sako", "j_ude_a", "j_ude_b", "j_te", "j_asi_a", "j_asi_b", "j_asi_c", "j_asi_d", "j_asi_e"];
    private static readonly float[] C0101 = [14.68f, 14.30f, 14.27f, 11.90f, 4.30f, 13.48f, 28.70f, 25.92f, 14.95f, 38.05f, 6.27f, 43.15f, 14.81f];
    private static readonly float[] C0201 = [12.16f, 12.62f, 11.56f, 10.71f, 3.97f, 10.73f, 25.83f, 22.86f, 14.41f, 36.72f, 6.02f, 41.01f, 12.44f];
    private static readonly float[] C0801 = [12.16f, 11.61f, 11.16f, 9.72f, 3.69f, 9.87f, 24.92f, 21.12f, 13.24f, 35.61f, 6.19f, 39.39f, 11.76f];

    /// <summary>A race's lengths by body bone name, in metres; the measured ones and the right side's mirrored from the left.</summary>
    private static Dictionary<string, float> Body(float[] cm)
    {
        var lengths = new Dictionary<string, float>(StringComparer.Ordinal);
        for (var i = 0; i < Measured.Length; i++)
        {
            var name = Measured[i];
            if (name is "j_sako" or "j_ude_a" or "j_ude_b" or "j_te" || name.StartsWith("j_asi_", StringComparison.Ordinal))
            {
                lengths[name + "_l"] = cm[i] / 100;
                lengths[name + "_r"] = cm[i] / 100;
            }
            else
                lengths[name] = cm[i] / 100;
        }
        return lengths;
    }

    private static float[] Scaled(float[] cm, float by) => [.. cm.Select(value => value * by)];

    /// <summary>
    /// A skeleton with the body bones at <paramref name="lengths"/>, beside zero-length j_kosi and j_sebo_a and a weapon bone
    /// that isn't measured. The rests point up; a motion's translations may point elsewhere, only their length counts.
    /// </summary>
    private static SkeletonDescription Skeleton(string fingerprint, IReadOnlyDictionary<string, float> lengths)
    {
        static SkeletonBone B(string name, short parent, float length) => new(name, parent, 0, new(new Vector3(0, length, 0), Quaternion.Identity, Vector3.One));
        ImmutableArray<SkeletonBone> bones =
        [
            B("n_root", -1, 0), B("j_kosi", 0, 0), B("j_sebo_a", 1, 0), B("j_buki_sebo_r", 1, .25f),
            .. RaceFit.BodyBones.Select(name => B(name, 1, lengths[name])),
        ];
        return new SkeletonDescription("skeleton", fingerprint, bones, [], [], []);
    }

    private static readonly SkeletonDescription Hyur = Skeleton("c0101", Body(C0101));

    /// <summary>Every playable race: the three measured groups, the other four groups at made-up proportions.</summary>
    private static RaceRests Rests(ushort? actor = null)
    {
        var groups = new (ushort[] Races, float[] Cm)[]
        {
            ([101, 301, 701, 1301, 1701], C0101), ([201, 401, 1801], C0201), ([801, 1401], C0801),
            ([601, 1001, 1601], Scaled(C0201, 1.18f)), ([901, 1501], Scaled(C0101, 1.3f)), ([1101, 1201], Scaled(C0801, .6f)), ([501], Scaled(C0101, 1.2f)),
        };
        var races = ImmutableDictionary.CreateBuilder<ushort, ImmutableDictionary<string, float>>();
        foreach (var (codes, cm) in groups)
            foreach (var code in codes)
                races[code] = RaceFit.Rests(Skeleton($"c{code:D4}", Body(cm)));
        return new RaceRests(races.ToImmutable(), actor);
    }

    /// <summary>
    /// A motion on <paramref name="skeleton"/> whose tracked body bones hold <paramref name="lengths"/> in every sample, pointing
    /// sideways. With <paramref name="tracks"/> only those body bones are tracked.
    /// </summary>
    private static MotionClip Motion(SkeletonDescription skeleton, IReadOnlyDictionary<string, float> lengths, int samples = 3, IEnumerable<string>? tracks = null,
        sbyte blendHint = 0)
    {
        var tracked = (tracks ?? RaceFit.BodyBones).ToHashSet(StringComparer.Ordinal);
        short[] indices = [.. Enumerable.Range(0, skeleton.Bones.Length).Where(b => tracked.Contains(skeleton.Bones[b].Name) || skeleton.Bones[b].Name == "j_buki_sebo_r").Select(b => (short)b)];
        var clip = new MotionClip(skeleton, (samples - 1) / 30f, samples) { SourceTracks = [.. indices], BlendHint = blendHint };
        var side = Vector3.Normalize(new Vector3(.6f, .8f, 0));
        for (var s = 0; s < samples; s++)
            for (var b = 0; b < skeleton.Bones.Length; b++)
            {
                var rest = MotionTransform.From(skeleton.Bones[b].Reference);
                clip.Set(s, b, lengths.TryGetValue(skeleton.Bones[b].Name, out var length) ? rest with { Position = side * length } : rest);
            }
        return clip;
    }

    private static Dictionary<string, float> Map(Func<string, float> length) =>
        RaceFit.BodyBones.ToDictionary(name => name, length, StringComparer.Ordinal);

    private static void Verdicts(Action<bool, string> check)
    {
        var rests = Rests();
        var miqote = Body(C0801);
        var midlanderFemale = Body(C0201);
        var lengths = RaceFit.Lengths(Motion(Hyur, miqote));
        check(lengths.Count == RaceFit.BodyBones.Length && Math.Abs(lengths["j_kubi"] - .1116f) < 1e-5f && !lengths.ContainsKey("j_buki_sebo_r"),
            "a motion's lengths are its tracked body bones' translation lengths, weapon bones left out");

        check(RaceFit.Judge(lengths, 1401, rests) is { Verdict: RaceFitVerdict.Fits } fits && fits.Fitting.SequenceEqual<ushort>([801, 1401]),
            "a c0801 motion fits a c1401 header: the two races have the same body lengths");
        check(RaceFit.Judge(lengths, 101, rests) is { Verdict: RaceFitVerdict.Mismatch } mismatch && mismatch.Fitting.SequenceEqual<ushort>([801, 1401]),
            "a c0801 motion under a c0101 header is built for another race, c0801's group");
        check(RaceFit.Judge(RaceFit.Lengths(Motion(Hyur, midlanderFemale)), 801, rests) is { Verdict: RaceFitVerdict.Mismatch } female &&
              female.Fitting.SequenceEqual<ushort>([201, 401, 1801]) && RaceFit.Judge(lengths, 201, rests).Fitting.SequenceEqual<ushort>([801, 1401]),
            "c0201 and c0801, the closest groups, are told apart");

        check(RaceFit.Pick([801, 1401], null, null) == 801 && RaceFit.Pick([801, 1401], 1401, null) == 1401 &&
              RaceFit.Pick([801, 1401], null, 1401) == 1401 && RaceFit.Pick([801, 1401], 101, 1401) == 1401 && RaceFit.Pick([801, 1401], 1401, 801) == 1401,
            "the fix picks the written skeleton's race, then the character's, then the lowest code");

        var edited = new Dictionary<string, float>(miqote) { ["j_ude_b_l"] = miqote["j_ude_b_l"] * 1.3f, ["j_te_l"] = .4f, ["j_asi_e_r"] = .02f };
        check(RaceFit.Judge(RaceFit.Lengths(Motion(Hyur, edited)), 801, rests).Verdict == RaceFitVerdict.Fits,
            "a few stretched bones don't change the verdict: the median holds");

        var varying = Motion(Hyur, miqote, 5);
        varying.Set(0, Index(Hyur, "j_kubi"), varying.Get(0, Index(Hyur, "j_kubi")) with { Position = new Vector3(0, .3f, 0) });
        check(Math.Abs(RaceFit.Lengths(varying)["j_kubi"] - .1116f) < 1e-5f, "a bone's length is its median over the samples");

        check(RaceFit.Judge(RaceFit.Lengths(Motion(Hyur, miqote, tracks: ["j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_sako_l"])), 101, rests).Verdict == RaceFitVerdict.Unknown,
            "fewer than six measured bones say nothing");
        check(RaceFit.Judge(lengths, 104, rests).Verdict == RaceFitVerdict.Unknown && RaceFit.Judge(lengths, 9001, rests).Verdict == RaceFitVerdict.Unknown &&
              RaceFit.Judge(lengths, 801, rests with { Races = rests.Races.Remove(801) }).Verdict == RaceFitVerdict.Unknown,
            "a header naming no playable race, or one whose skeleton wasn't read, says nothing");
        check(RaceFit.Lengths(Motion(Hyur, miqote, blendHint: 1)).IsEmpty, "an additive motion isn't measured: its samples sit on the skeleton that read it");

        var doubled = Map(name => miqote[name] + (miqote[name] - Body(C0101)[name]) * .93f);
        var converted = RaceFit.Lengths(Motion(Hyur, doubled));
        check(RaceFit.Judge(converted, 801, rests).Verdict == RaceFitVerdict.NoFit && RaceFit.Judge(converted, 101, rests).Verdict == RaceFitVerdict.NoFit,
            "a c0801 motion converted from c0101 a second time fits no race");
        check(RaceFit.Code("c0801") == 801 && RaceFit.Code("c801") == null && RaceFit.Code(null) == null && RaceFit.Code("m0801") == null,
            "a model code's race");

        // Opening a file: one whose header names another race than its motion's is read as the motion's race.
        check(RaceFit.ReadAs(lengths, 101, rests) == 801 && RaceFit.ReadAs(lengths, 101, Rests(1401)) == 1401 && RaceFit.ReadAs(lengths, 101, Rests(201)) == 801,
            "a c0801 motion under a c0101 header is read as c0801's group, the character's race first");
        check(RaceFit.ReadAs(lengths, 1401, rests) == null && RaceFit.ReadAs(converted, 801, rests) == null && RaceFit.ReadAs(converted, 101, rests) == null,
            "a motion fitting its header, or fitting no race, is read as its header says");
        check(RaceFit.ReadAsNote(801) == "Reading as Miqo'te (Female), which this motion was built for.", "the Timeline says which race it reads the file as");
    }

    private static int Index(SkeletonDescription skeleton, string name) => skeleton.Bones.Select((bone, i) => (bone, i)).First(pair => pair.bone.Name == name).i;

    private static void SaveRules(Action<bool, string> check, Action<Action, string> reject)
    {
        var rests = Rests();
        var miqote = RaceFit.Lengths(Motion(Hyur, Body(C0801)));
        var hyur = RaceFit.Lengths(Motion(Hyur, Body(C0101)));
        var custom = RaceFit.Lengths(Motion(Hyur, Map(name => Body(C0101)[name] * 1.08f)));
        var doubled = RaceFit.Lengths(Motion(Hyur, Map(name => Body(C0801)[name] + (Body(C0801)[name] - Body(C0101)[name]) * .93f)));

        var resource = new AnimationResource("chara/test.pap", "chara/test.pap", "hash");
        var candidate = new SkeletonCandidate(new(SkeletonSourceKind.Mod, resource), Hyur, 0, "");
        var clip = new AnimationClip("chara/human/c0101/animation/a0001/bt_common/emote/dance.pap", "loop", 0, 0, 42,
            "chara/human/c0101/skeleton/base/b0001/skl_c0101b0001.sklb",
            Resolution: new SkeletonResolution(SkeletonResolutionState.Matched, [candidate], candidate));
        var doc = new TimelineDocument(30, 30, null, [], 1);
        var plain = AnimationEditService.TimelineRequest(TimelineToolsFixture.Source(clip, doc), doc, AnimationDestination.InPlace, "Mod");
        var file = TimelineToolsFixture.Pap(101);
        BakedPap Named(byte[] pap, IReadOnlyDictionary<string, float> output, IReadOnlyDictionary<string, float>? source, AnimationBakeRequest? request = null,
            RaceRests? races = null) =>
            AnimationBakeRules.Named(pap, new AnimationPap(pap), request ?? plain, clip, output, source, races ?? rests);

        var fixedHeader = Named(file, miqote, miqote);
        check(fixedHeader.Fitted == 801 && new AnimationPap(fixedHeader.Bytes).ModelId == 801 &&
              fixedHeader.Note == "Header set to Miqo'te (Female) to match the motion.",
            "a motion built for Miqo'te under a Midlander header is saved naming Miqo'te");
        check(Named(file, miqote, miqote, races: Rests(1401)).Fitted == 1401, "the character's race is picked within the motion's group");
        var written = clip with { Resolution = clip.Resolution! with { Selected = candidate with { Source = candidate.Source with { CanonicalModel = "c1401" } } } };
        check(AnimationBakeRules.WrittenRace(plain, written) == 1401 && AnimationBakeRules.WrittenRace(plain with { RepairModel = "c0801" }, written) == 801 &&
              AnimationBakeRules.WrittenRace(plain, clip) == null &&
              AnimationBakeRules.Named(file, new AnimationPap(file), plain, written, miqote, miqote, Rests(801)).Fitted == 1401,
            "the race of the skeleton the motion was written on comes first: the rebuild's, else the matched skeleton's");

        var both = TimelineToolsFixture.Pap(101, bindings: 2);
        check(Named(both, miqote, miqote) is { Fitted: null } kept0 && ReferenceEquals(kept0.Bytes, both),
            "a header naming the race of other animations in the file isn't changed, and the save goes on: the body plays as it did");
        check(Named(both, miqote, hyur, plain with { ExcludedBones = ["j_kubi"], Operation = AnimationOperation.ExcludeBones, Timeline = null }).Fitted == null,
            "so does a rebake leaving bones out");
        var withStartup = plain with
        {
            Operation = AnimationOperation.RepairSkeleton, Timeline = null, IncludeStartup = true,
            Capture = plain.Capture with { Startup = clip with { Name = "start", BindingIndex = 1 } },
        };
        check(Named(both, miqote, miqote, withStartup).Fitted == 801, "a loop and its startup in one file get the race together");

        var fits = Named(file, hyur, hyur);
        check(fits.Fitted == null && ReferenceEquals(fits.Bytes, file) && fits.Note == null, "a motion fitting its header leaves it as it is");
        check(AnimationBakeRules.Named(file, new AnimationPap(file), plain, clip, miqote, miqote, null) is { Fitted: null } unread &&
              ReferenceEquals(unread.Bytes, file) && AnimationBakeRules.Named(file, new AnimationPap(file), plain, clip, doubled, hyur, null).Fitted == null,
            "without the races' skeletons nothing is measured");
        check(Named(TimelineToolsFixture.Pap(101, type: 1), miqote, miqote).Fitted == null, "a header of another model type is never changed");

        reject(() => Named(file, doubled, hyur), "a save that deforms a body fitting its header is refused");
        reject(() => Named(file, doubled, miqote), "a save that deforms a body built for another race is refused, as the rebuild of such a file would");
        reject(() => Named(file, doubled, null), "an import fitting no race is refused");
        check(Named(file, doubled, custom).Fitted == null && Named(file, doubled, ImmutableDictionary<string, float>.Empty).Fitted == null,
            "a motion that fit no race before (custom proportions), or wasn't measured, saves as before");
        try { Named(file, doubled, hyur); }
        catch (InvalidDataException e) { check(e.Message == RaceFit.Deforms && RaceFit.Deforms == "This save would deform the body. Nothing was saved.", "the refusal says nothing was saved"); }

        // A rebuild for the character's race renames the header; its motion, rebuilt onto that race, fits it.
        var rebuild = plain with { RepairTarget = SkeletonStandard.Ivcs, RepairModel = "c0801" };
        var rebuilt = Named(file, miqote, hyur, rebuild);
        check(rebuilt.Fitted == null && new AnimationPap(rebuilt.Bytes).ModelId == 801, "a rebuild names its race and fits it");
        // A rebuild moves each bone's offset from rest unscaled: a source a little off its race can come out further off a much smaller one.
        var lalafell = RaceFit.Lengths(Motion(Hyur, Map(name => Body(C0801)[name] * .6f * 1.06f)));
        var lalaRebuild = plain with { RepairTarget = SkeletonStandard.Vanilla, RepairModel = "c1101" };
        check(Named(file, lalafell, hyur, lalaRebuild) is { Fitted: null } lala && new AnimationPap(lala.Bytes).ModelId == 1101 &&
              Named(file, doubled, hyur, plain with { RepairTarget = SkeletonStandard.Ivcs }).Fitted == null,
            "a rebuild or repair of a source fitting its race isn't refused for coming out off");
        reject(() => Named(file, lalafell, miqote, lalaRebuild), "a rebuild of a source built for another race than its header names is still refused");
        reject(() => Named(file, lalafell, hyur), "a save that isn't a rebuild or repair is still refused");

        string? Refusal(ushort? model)
        {
            try { AnimationEditService.CheckTimelineOutput(file, fixedHeader.Bytes, 0, [], false, model); return null; }
            catch (InvalidDataException e) { return e.Message; }
        }
        check(AnimationBakeRules.CheckedModel(fixedHeader, plain, clip, file) == 801 && Refusal(AnimationBakeRules.CheckedModel(fixedHeader, plain, clip, file)) is { } next &&
              !next.Contains("entries") && Refusal(AnimationBakeRules.RepairedModel(plain, clip, new AnimationPap(file))) == "Saving the timeline changed the animation's entries.",
            "the timeline check takes the header the save set to the motion's race, and only that");
        // A save that doesn't bake (timeline edits only) of a file read as its motion's race writes that race in the header alone.
        check(AnimationBakeRules.ReadAsModel("c0801", plain, clip, new AnimationPap(file)) == 801 &&
              AnimationBakeRules.ReadAsModel(null, plain, clip, new AnimationPap(file)) == null &&
              AnimationBakeRules.ReadAsModel("c0101", plain, clip, new AnimationPap(file)) == null &&
              AnimationBakeRules.ReadAsModel("c0801", plain, clip, new AnimationPap(TimelineToolsFixture.Pap(101, type: 1))) == null,
            "an unbaked save of a file read as another race names that race; one read as its header's, or of another model type, keeps it");
        var unbaked = new AnimationPap(file).WithModel(801, 0);
        var saved0 = TimelineToolsFixture.Pap(801);
        string? Unbaked(ushort? model)
        {
            try { AnimationEditService.CheckTimelineOutput(file, unbaked, 0, [], true, model); return null; }
            catch (InvalidDataException e) { return e.Message; }
        }
        check(Unbaked(801) is { } same && !same.Contains("entries") && !same.Contains("changed the motion") &&
              Unbaked(null) == "Saving the timeline changed the animation's entries.",
            "the timeline check takes the header-only change, its motion byte for byte the file's");
        check(AnimationBakeRules.ReadAsModel("c0801", plain, clip, new AnimationPap(both)) == null,
            "an unbaked save of a file holding other animations keeps its header, and saves");

        // A bake that takes the startup along leaves out only the other animations than the clip and its startup in the same file.
        var startupClip = clip with { Name = "start", BindingIndex = 1 };
        check(AnimationBakeRules.HoldsOthers(new AnimationPap(both), clip, null) && !AnimationBakeRules.HoldsOthers(new AnimationPap(both), clip, startupClip) &&
              AnimationBakeRules.HoldsOthers(new AnimationPap(both), clip, startupClip with { GamePath = "chara/other.pap" }) &&
              !AnimationBakeRules.HoldsOthers(new AnimationPap(file), clip, null),
            "a file holds others when an entry binds another animation than the clip and its startup in the same file");

        // Opening: a file is read as another race only when a timeline save can write that race (user ruling 2026-11-18). That save
        // takes no startup along, so a loop and its startup in one file keep their header.
        var opened = TimelineToolsFixture.Source(clip, doc);
        opened = opened with { Capture = opened.Capture with { Startup = startupClip } };
        var saving = AnimationEditService.TimelineRequest(opened, doc, AnimationDestination.InPlace, "Mod");
        bool Opens(byte[] pap) => AnimationEditService.MayReadAs(opened.Capture, clip, "c0101", AnimationEditService.HoldsOthers(new AnimationPap(pap), clip.BindingIndex));
        bool Saves(byte[] pap) => AnimationBakeRules.ReadAsModel("c0801", saving, clip, new AnimationPap(pap)) == 801;
        check(!saving.IncludeStartup && !Opens(both) && !Saves(both) && Opens(file) && Saves(file),
            "a loop and its startup in one file aren't read as another race, which a timeline save couldn't write; a file of the clip alone is");
        check(!AnimationEditService.MayReadAs(opened.Capture, clip, null, false) &&
              !AnimationEditService.MayReadAs(opened.Capture with { Id = "a|face|b" }, clip, "c0101", false) &&
              !AnimationEditService.MayReadAs(opened.Capture, clip with { SkeletonPath = "chara/human/c0101/skeleton/hair/h0001/skl_c0101h0001.sklb" }, "c0101", false),
            "a header naming no race, a face, or a clip on another skeleton than the body's is read as it says");

        // A clip opened before its skeleton match came is read as its motion's race once the match comes; one matched at the open was read then.
        var early = TimelineToolsFixture.Source(clip with { Resolution = new SkeletonResolution(SkeletonResolutionState.Searching, [], null) }, doc) with
            { FileModel = "c0101" };
        check(AnimationEditService.ReadsAsLater(early) && !AnimationEditService.ReadsAsLater(early with { Clip = clip }) &&
              !AnimationEditService.ReadsAsLater(early with { FileMatched = true }) && !AnimationEditService.ReadsAsLater(early with { RaceNote = RaceFit.ReadAsNote(801) }) &&
              !AnimationEditService.ReadsAsLater(early with { HoldsOthers = true }) && !AnimationEditService.ReadsAsLater(early with { BaseMotion = file }) &&
              !AnimationEditService.ReadsAsLater(early with { FileModel = null }),
            "a body clip opened before its match is read again once it comes; not one matched then, matched for its file, read so already, holding others or on a motion from before");

        // That read lands on the clip as it is when it ends: a respawned actor and the same match heard again stay, a skeleton chosen
        // meanwhile or another file drops it.
        var measuring = early with { Clip = clip };
        var lateRead = measuring with
        {
            Clip = clip with { Resolution = clip.Resolution! with { } }, FileModel = "c0801", RaceNote = RaceFit.ReadAsNote(801), FileMatched = true,
        };
        var respawned = measuring with { Capture = TimelineSession.Retargeted(measuring.Capture, 7, 77, 777) };
        check(AnimationEditService.WithLateReadAs(respawned, measuring, lateRead) is { FileModel: "c0801", FileMatched: true } landed &&
              ReferenceEquals(landed.Clip.Resolution, lateRead.Clip.Resolution) && landed.RaceNote == lateRead.RaceNote &&
              landed.Capture.ActorIndex == 7 && landed.Capture.ActorId == 77 && landed.Capture.ActorAddress == 777,
            "a late read as another race lands on the clip as it is now: a respawned actor stays");
        check(AnimationEditService.WithLateReadAs(measuring with { Clip = clip with { Resolution = clip.Resolution! with { } } }, measuring, lateRead) is
              { FileMatched: true }, "a late read as another race lands when the same skeleton's match is heard again");
        var chosen = candidate with { Source = candidate.Source with { Resource = resource with { Hash = "chosen" } } };
        check(AnimationEditService.WithLateReadAs(measuring with { Clip = clip with { Resolution = clip.Resolution! with { Selected = chosen } } },
                  measuring, lateRead) == null &&
              AnimationEditService.WithLateReadAs(measuring with { Resource = measuring.Resource with { Hash = "saved" } }, measuring, lateRead) == null &&
              AnimationEditService.WithLateReadAs(measuring with { Startup = true }, measuring, lateRead) == null,
            "a late read as another race is dropped once another skeleton is chosen, or the file or clip changed");

        // After a header-only save the binding is the same, but its race isn't the captured one: the file is matched again.
        var captured = clip with { BindingFingerprint = "loop", SourceIdentity = AnimationSkeletonIndex.SourceIdentity([], "c0101") };
        check(AnimationEditService.MatchesFile(captured, "loop", "c0801") && !AnimationEditService.MatchesFile(captured, "loop", "c0101") &&
              AnimationEditService.MatchesFile(captured, "saved", "c0101") && !AnimationEditService.MatchesFile(captured, "loop", null) &&
              !AnimationEditService.MatchesFile(captured with { SourceIdentity = null }, "loop", "c0801"),
            "a file is matched again when its binding or its header race changed since the capture");

        // The note comes from the header the save writes against the file's, unless a rebuild asked for it.
        check(AnimationBakeRules.HeaderChangeNote(saved0, file, plain) == RaceFit.HeaderNote(801) &&
              AnimationBakeRules.HeaderChangeNote(saved0, file, rebuild) == null && AnimationBakeRules.HeaderChangeNote(file, file, plain) == null &&
              AnimationBakeRules.HeaderChangeNote(saved0, TimelineToolsFixture.Pap(0), plain) == null &&
              AnimationBakeRules.HeaderChangeNote(saved0, file, plain with { RepairTarget = SkeletonStandard.Ivcs }) == RaceFit.HeaderNote(801),
            "a save notes the header it set to the motion's race, however it got there; not a rebuild's, nor a header naming no race");

        // The base the window keeps from before such a save still names the old race; the next save restores its motion under the file's.
        var saved = TimelineToolsFixture.Pap(801);
        var kept = AnimationBakeRules.BaseWithHeader(file, saved, false)!;
        check(new AnimationPap(kept).ModelId == 801 && Refusal2(saved, kept) is { } restored && !restored.Contains("entries") &&
              Refusal2(saved, file) == "Saving the timeline changed the animation's entries.",
            "a kept base takes the header the save set, so dropping the layers again saves");
        check(ReferenceEquals(AnimationBakeRules.BaseWithHeader(file, saved, true), file) && ReferenceEquals(AnimationBakeRules.BaseWithHeader(file, file, false), file) &&
              AnimationBakeRules.BaseWithHeader(null, saved, false) == null,
            "a replacement keeps its own header; a base already naming the file's race, or none, stays");
        static string? Refusal2(byte[] original, byte[] edited)
        {
            try { AnimationEditService.CheckTimelineOutput(original, edited, 0, [], false); return null; }
            catch (InvalidDataException e) { return e.Message; }
        }
        check(AnimationBakeRules.CheckedModel(fits, plain, clip, file) == 101 && AnimationBakeRules.CheckedModel(rebuilt, rebuild, clip, file) == 801 &&
              AnimationBakeRules.CheckedModel(fits, plain, clip, TimelineToolsFixture.Pap(801)) == 801,
            "otherwise it takes the repair's race, else the race the baked source names");
    }

    private static void Notes(Action<bool, string> check)
    {
        var note = RaceFit.HeaderNote(801);
        check(SaveFooter.SavedLine("Animation saved. " + note, false) == "Saved. " + note &&
              SaveFooter.SavedLine("Animation saved. " + note, true) == "Saved into a new mod. " + note &&
              SaveFooter.SavedLine("Animation saved.", false) == "Saved." &&
              SaveFooter.SavedLine(AnimationEditService.SavedForEveryRace + " " + note, false) == AnimationEditService.SavedForEveryRace + " " + note &&
              SaveFooter.SavedLine(AnimationEditService.SavedForEveryRace, true) == AnimationEditService.SavedForEveryRace,
            "the footer's saved line keeps the header note");
        var unkept = AnimationEditService.SavedForEveryRace + RaceCopies.UnkeptNote(["c0901"]);
        check(SaveFooter.SavedLine(unkept, true) == unkept && SaveFooter.SavedLine(unkept + " " + note, false) == unkept + " " + note,
            "the footer's saved line keeps the races whose copy couldn't keep the penetration");
        check(SaveFooter.SavedLine("Animation saved.", false, true) == "Saved into a new option." &&
              SaveFooter.SavedLine("Animation saved. " + note, false, true) == "Saved into a new option. " + note &&
              SaveFooter.SavedLine(AnimationEditService.SavedForEveryRace, false, true) == AnimationEditService.SavedForEveryRace,
            "a save into a new option says so");
        var faceless = ExpressionUse.FacelessText;
        check(SaveFooter.SavedLine("Face saved. " + faceless, true) == "Saved into a new mod. " + faceless &&
              SaveFooter.SavedLine("Face saved. " + faceless, false) == "Saved. " + faceless &&
              SaveFooter.SavedLine(AnimationEditService.SavedForEveryRace + " " + faceless, false) == AnimationEditService.SavedForEveryRace + " " + faceless &&
              SaveFooter.SavedLine("Face saved.", false) == "Saved.",
            "a face saved for every race that no other face got says some races play none");
        check(RaceFit.NoteIn("Timeline saved.") == null && RaceFit.NoteIn("Repaired animation activated. " + note) == note, "the note is found at the end of a save's message");
        check(new[] { note, RaceFit.Deforms, RaceFit.HeaderNote(1401), RaceFit.ReadAsNote(1401) }.All(text => !text.Contains("...") && !text.Contains('…')), "no ellipsis in the new lines");
    }
}
