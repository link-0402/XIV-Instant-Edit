using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The preview's content on its own (phase 4 Task 15), offline: whether the preview still shows the open document (PreviewNeeded's comparison),
/// the wait before a look update, and whether only the looks changed since the build. Each runs on a <see cref="PreviewContent"/> with an
/// offline session, as the shell hands it what the rules hold.
/// </summary>
internal static class PreviewContentFixture
{
    private const string GlowPath = "vfx/common/eff/test_glow.avfx";

    public static void Run(Action<bool, string> check)
    {
        StillShows(check);
        LookSettle(check);
        OnlyLooks(check);
        EffectMoves(check);
        EffectRewrite(check);
        EffectCopiesMove(check);
        EffectMoveShown(check);
        EffectGizmoMove(check);
    }

    // The sample timeline with its sound deleted ahead of its loaded effect (t12) and a new effect added: what a build writes from.
    private static (byte[] Original, TimelineDocument Built) EffectSample()
    {
        var original = TmbFileFixture.Sample();
        var doc = TimelineEdits.Delete(TimelineConvert.Read(TmbFile.Parse(original)), ["t10"]);
        var added = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Effect, 20, "vfx/common/eff/test_spark.avfx"));
        return (original, TimelineEdits.Add(doc, added, null, out _));
    }

    private static TimelineDocument Moved(TimelineDocument doc, string key, double x, double z)
    {
        var ev = doc.Events.Single(e => e.Key == key);
        return TimelineEdits.Replace(doc, ev with { Values = ev.Values.SetItem("Position.X", x).SetItem("Position.Z", z) });
    }

    /// <summary>A change of VFX events' places alone is told apart from any other change since the build.</summary>
    private static void EffectMoves(Action<bool, string> check)
    {
        var (_, built) = EffectSample();
        var added = built.Events.Single(e => e.Key.StartsWith('n')).Key;
        var both = Moved(Moved(built, "t12", .5, -1), added, 2, 0);
        var moves = TimelineEffectPlaces.Moves(both, built);
        check(moves is { } m && m.Moved.Select(e => e.Key).SequenceEqual(["t12", added]) && PreviewContent.PreviewShows(m.Unmoved, built, false) &&
              TimelineEffectPlaces.Moves(built, built) is { Moved.IsEmpty: true },
            "effect place: VFX events moved since the build are found, and without the moves the document is the built one");
        var restarted = TimelineEdits.Replace(both, both.Events.Single(e => e.Key == "t12") with { Start = 40 });
        var other = TimelineEffectPlaces.Moves(restarted, built);
        check(other is { } o && !PreviewContent.PreviewShows(o.Unmoved, built, false) &&
              TimelineEffectPlaces.Moves(TimelineEdits.Delete(both, [added]), built) == null,
            "effect place: a move with another change, or another count of events, isn't a move alone");
    }

    /// <summary>
    /// The built file written again with moved VFX events holds what a full build of the moved document would: a loaded effect and an added
    /// one, an entry deleted ahead of them and the sample's faces, in a timeline of its own and in a PAP's entry.
    /// </summary>
    private static void EffectRewrite(Action<bool, string> check)
    {
        var (original, built) = EffectSample();
        var added = built.Events.Single(e => e.Key.StartsWith('n')).Key;
        var moved = Moved(Moved(built, "t12", .5, -1), added, 2, .25);
        var movedEvents = TimelineEffectPlaces.Moves(moved, built)!.Value.Moved;
        var written = new TimelineEffectPlaces.Written("chara/action/emote/test.tmb", original, built, null, null, null);
        var placed = TimelineEffectPlaces.Placed(built, movedEvents);
        var own = TimelineEffectPlaces.Rewrite(TimelineConvert.Apply(original, built), written, placed);
        var full = TimelineConvert.Apply(original, moved);
        var effects = TimelineConvert.Read(TmbFile.Parse(own)).Events.Where(e => e.Magic == "C012").ToList();
        check(own.AsSpan().SequenceEqual(full) && effects.Count == 2 && effects.Any(e => e.Values["Position.X"] == 2 && e.Values["Position.Z"] == .25),
            "effect place: a timeline of its own written again with the moves is the full build's, byte for byte");

        var pap = TmbFileFixture.BuildPap([("cbem_a", 0), ("cbem_b", 0)], [TmbFileFixture.Sample("emot/other"), TimelineConvert.Apply(original, built)], false, []);
        var inPap = written with { Entry = 1 };
        var rewritten = TimelineEffectPlaces.Rewrite(pap, inPap, placed);
        var again = new AnimationPap(rewritten);
        check(again.TimelineBytes(1).AsSpan().SequenceEqual(full) && again.TimelineBytes(0).AsSpan().SequenceEqual(TmbFileFixture.Sample("emot/other")) &&
              again.Havok.AsSpan().SequenceEqual(new AnimationPap(pap).Havok),
            "effect place: in a PAP only the entry's timeline is written again, as the full build writes it");

        var gone = built with { Events = built.Events.RemoveAll(e => e.Key == added) };
        var refused = false;
        try { TimelineEffectPlaces.Placed(gone, movedEvents); }
        catch (InvalidDataException) { refused = true; }
        check(refused, "effect place: a moved event the build didn't write is refused");
    }

    /// <summary>A copy that follows a moved original moves with it (the history settles it), and the rewrite holds both as a full build does.</summary>
    private static void EffectCopiesMove(Action<bool, string> check)
    {
        var (original, built) = EffectSample();
        built = TimelineCopies.Settle(TimelineEdits.Duplicate(built, ["t12"], 5, out var made));
        var copy = made.Single();
        var moved = TimelineCopies.Settle(Moved(built, "t12", 1, 1));
        var moves = TimelineEffectPlaces.Moves(moved, built);
        var written = new TimelineEffectPlaces.Written("chara/action/emote/test.tmb", original, built, null, null, null);
        var own = moves is { } m ? TimelineEffectPlaces.Rewrite(TimelineConvert.Apply(original, built), written, TimelineEffectPlaces.Placed(built, m.Moved)) : [];
        check(built.Events.Single(e => e.Key == copy).Follows == "t12" && moves?.Moved.Select(e => e.Key).Order().SequenceEqual(new[] { copy, "t12" }.Order()) == true &&
              own.AsSpan().SequenceEqual(TimelineConvert.Apply(original, moved)),
            "effect place: a copy following a moved original moves with it, written as a full build writes both");
    }

    /// <summary>
    /// Through the preview's content: a move alone leaves the preview showing the document, its look update carries the built file written
    /// again, and once shown the next move builds on it; an update never shown leaves the build as it was.
    /// </summary>
    private static void EffectMoveShown(Action<bool, string> check)
    {
        const string path = "chara/action/emote/test.tmb";
        var content = Content(() => (true, AnimationDestination.NewMod));
        var source = BlenderMotionFixture.Source();
        var (original, built) = EffectSample();
        var added = built.Events.Single(e => e.Key.StartsWith('n')).Key;
        var written = new TimelineEffectPlaces.Written(path, original, built, null, null, null);
        var looks = ImmutableDictionary<string, TimelineEffectEdit>.Empty;
        content.StartBuild(built, source, null, built);
        content.Publish(new PreviewContent.BuildShown(ImmutableDictionary<string, byte[]>.Empty.Add(path, TimelineConvert.Apply(original, built)), "", looks,
            source, built, null!, written));
        PreviewContent.LooksReload? Settle(TimelineDocument doc, long now)
        {
            content.CheckStale(doc, liveOver: false);
            content.SettleLooks(doc, previewing: true, actor: 201, now);
            return content.SettleLooks(doc, previewing: true, actor: 201, now + PreviewContent.LookSettleMs).Reload;
        }

        var first = Moved(built, "t12", .5, 0);
        var reload = Settle(first, 1000);
        check(!content.PreviewStale && content.StillShows(first, source, null, live: false) && reload?.Placed != null &&
              reload.Files[path].AsSpan().SequenceEqual(TimelineConvert.Apply(original, first)),
            "effect place: a move alone leaves the preview fresh, and its update carries the built file written again");

        // Not shown (cancelled or overtaken): the next move is still written from the build.
        var second = Moved(first, added, 1, 0);
        var unshown = Settle(second, 2000);
        check(unshown?.Files[path].AsSpan().SequenceEqual(TimelineConvert.Apply(original, second)) == true,
            "effect place: an update never shown leaves the build as it was");

        content.ShowLooks(looks, unshown!.Placed);
        var again = Settle(second, 3000);
        var third = Moved(second, added, 1, 2);
        var next = Settle(third, 4000);
        check(again == null && !content.PreviewStale && next?.Files[path].AsSpan().SequenceEqual(TimelineConvert.Apply(original, third)) == true,
            "effect place: once shown the document needs no update, and the next move builds on it");

        var restarted = TimelineEdits.Replace(third, third.Events.Single(e => e.Key == "t12") with { Start = 40 });
        content.CheckStale(restarted, liveOver: false);
        check(content.PreviewStale, "effect place: any other change still leaves the preview stale");

        // Live over the preview shows bones left out without a build: a move shown meanwhile keeps the build's rest, so with Live off the
        // document is stale again (review L3).
        var live = Moved(third, "t12", 0, 0) with { ExcludedBones = ["j_kosi"] };
        content.CheckStale(live, liveOver: true);
        content.SettleLooks(live, previewing: true, actor: 201, now: 5000);
        var liveReload = content.SettleLooks(live, previewing: true, actor: 201, now: 5000 + PreviewContent.LookSettleMs).Reload;
        var underLive = !content.PreviewStale && liveReload?.Placed != null;
        content.ShowLooks(looks, liveReload?.Placed);
        content.BackToBuilt();
        content.CheckStale(live, liveOver: false);
        check(underLive && content.PreviewStale,
            "effect place: a move shown under Live over the preview keeps the build's rest, so bones left out still need a build [review L3]");

        var marked = content.BuiltOnce(source);
        content.WindowClosed();
        check(marked && !content.BuiltOnce(source), "preview content: the window's close forgets the clip a preview was built for");
    }

    /// <summary>The gizmo moves a VFX event placed from the character's root only, and writes its Position within the field's range.</summary>
    private static void EffectGizmoMove(Action<bool, string> check)
    {
        var ev = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Effect, 0, "vfx/common/eff/test_spark.avfx"))[0];
        var boned = ev with { Values = ev.Values.SetItem("Bind1.Id", 3) };
        var targeted = ev with { Values = ev.Values.SetItem("Bind1.Origin", 2) };
        check(TimelineEffectPlaces.FromRoot(ev) && !TimelineEffectPlaces.FromRoot(boned) && !TimelineEffectPlaces.FromRoot(targeted) &&
              !TimelineEffectPlaces.FromRoot(ev with { Magic = "C173" }),
            "effect gizmo: only a VFX event placed from the character's root gets the gizmo");
        var moved = TimelineEffectPlaces.WithMove(ev, new Vector3(.25f, 1.5f, 500));
        check(TimelineEffectPlaces.Move(moved) == new Vector3(.25f, 1.5f, 100) && ReferenceEquals(TimelineEffectPlaces.WithMove(moved, TimelineEffectPlaces.Move(moved)), moved),
            "effect gizmo: a move is written within the field's range, and moving to where it is changes nothing");
    }

    private static PreviewContent Content(Func<(bool IntoMod, AnimationDestination SaveTo)> faces) => Content(faces, out _);

    private static PreviewContent Content(Func<(bool IntoMod, AnimationDestination SaveTo)> faces, out TimelineSession session)
    {
        session = new TimelineSession(null, null!, null!, null!, null, null!, null!, null!);
        return new PreviewContent(session, new EffectLookEditor(session), new SoundFiles(session), faces);
    }

    // A partner track for link layer m1 whose hand moves up by lift on every sample.
    private static MotionLinkSet Links(float lift)
    {
        ImmutableArray<MotionTransform> before = [MotionTransform.Identity, MotionTransform.Identity];
        var track = new LinkTrack(before, [.. before.Select(t => t with { Position = t.Position + new Vector3(0, lift, 0) })], 1 / 30f);
        return new MotionLinkSet(ImmutableDictionary.CreateRange(StringComparer.Ordinal, [KeyValuePair.Create("m1", track)]));
    }

    private static TimelineEvent Effect(string key, int start, TimelineEffectEdit? look) =>
        new(key, "C063", TimelineLane.Effect, start, 0, false, GlowPath, TimelineAccess.Editable, null, false, ImmutableDictionary<string, double>.Empty, Look: look);

    private static TimelineEvent Face(string key, string pack) =>
        new(key, "C009", TimelineLane.Expression, 0, 0, false, "", TimelineAccess.Editable, null, false, ImmutableDictionary<string, double>.Empty, Pack: pack);

    /// <summary>The preview still shows the document it was built from, with the skeleton choice and the faces' destination it was built with.</summary>
    private static void StillShows(Action<bool, string> check)
    {
        var faces = (IntoMod: true, SaveTo: AnimationDestination.NewMod);
        var content = Content(() => faces);
        var source = BlenderMotionFixture.Source();
        var doc = new TimelineDocument(30, 30, null, [Face("t1", "emot/test")], 2);
        content.StartBuild(doc, source, null, doc);
        check(content.StillShows(doc, source, null, live: false) && content.StillShows(doc, source, null, live: true),
            "preview content: the preview still shows the document it was built from [Task 15]");
        check(!content.StillShows(doc with { }, source, null, live: false),
            "preview content: an equal copy of the document is another document, which the preview doesn't show (the comparison is by reference) [Task 15]");
        check(!content.StillShows(doc, source, SkeletonStandard.Ivcs, live: false),
            "preview content: the preview doesn't show the document with another skeleton choice [Task 15]");
        faces = (false, AnimationDestination.NewMod);
        var elsewhere = content.StillShows(doc, source, null, live: false);
        faces = (true, AnimationDestination.NewMod);
        check(!elsewhere && content.StillShows(doc, source, null, live: false),
            "preview content: copied faces going elsewhere than the build took them leave the preview stale, and back again it shows the document [Task 15]");

        // A link layer's partner track: built with one content, another makes the preview stale; Live over the preview shows the links itself.
        var linked = Content(() => (true, AnimationDestination.NewMod), out var session);
        var link = new MotionLink("j_te_r", new Guid("2b7e4c1a-93d5-4f60-a8b2-5c0d1e7f3a96"), "j_te_l", "chara/human/c0101/animation/a0001/bt_common/emote/hug.pap", 1);
        var withLink = new TimelineDocument(30, 30, null, [], 1)
        {
            Motion = [new MotionLayer("m1", MotionLayerKind.Link, "Link 1", 0, 30, 0, 0, 1, PoseComponents.None, MotionInterpolation.Linear, Link: link)],
        };
        session.Links = Links(.1f);
        linked.StartBuild(withLink, source, null, withLink);
        var same = linked.StillShows(withLink, source, null, live: false);
        session.Links = Links(.2f);
        check(same && !linked.StillShows(withLink, source, null, live: false) && linked.StillShows(withLink, source, null, live: true),
            "preview content: a link's partner track of other content leaves the preview stale, except under Live over it, which shows the links " +
            "itself [Task 15; review L2]");
    }

    /// <summary>A look edit waits until the document stays the same <see cref="PreviewContent.LookSettleMs"/>; a new document starts the wait again.</summary>
    private static void LookSettle(Action<bool, string> check)
    {
        var content = Content(() => (true, AnimationDestination.NewMod));
        var plain = new TimelineDocument(30, 30, null, [Effect("t1", 0, null)], 2);
        var first = content.SettleLooks(plain, previewing: false, actor: 201, now: 1000);
        var early = content.SettleLooks(plain, previewing: false, actor: 201, now: 1000 + PreviewContent.LookSettleMs - 1);
        var earlyChecked = content.LooksChecked(plain);
        check(first == (null, null) && early == (null, null) && !earlyChecked,
            "preview content: a look edit isn't checked before the document stayed the same for the settle wait [Task 15]");
        var settled = content.SettleLooks(plain, previewing: false, actor: 201, now: 1000 + PreviewContent.LookSettleMs);
        check(settled == (null, null) && content.LooksChecked(plain),
            "preview content: once settled the document's looks are checked, and looks the same as shown order no update [Task 15]");

        // Another document while one waits starts the wait again from its own first frame.
        var looked = TimelineEdits.Replace(plain, plain.Events[0] with { Look = new TimelineEffectEdit { Hue = 30 } });
        content.SettleLooks(looked, previewing: false, actor: 201, now: 2000);
        var other = new TimelineDocument(30, 30, null, [Effect("t1", 0, new TimelineEffectEdit { Hue = 60 })], 2);
        content.SettleLooks(other, previewing: false, actor: 201, now: 2000 + PreviewContent.LookSettleMs - 1);
        var restarted = content.SettleLooks(other, previewing: false, actor: 201, now: 2000 + PreviewContent.LookSettleMs);
        check(restarted == (null, null) && !content.LooksChecked(other),
            "preview content: a new document during the wait starts the wait again [Task 15]");
        // Settled with looks the shown ones aren't, whose effect isn't read: the files' refusal, which the rules set as the error.
        var refused = content.SettleLooks(other, previewing: false, actor: 201, now: 2000 + 2 * PreviewContent.LookSettleMs);
        check(refused.Reload == null && refused.Refusal?.Contains("test_glow.avfx", StringComparison.Ordinal) == true && content.LooksChecked(other),
            $"preview content: settled looks whose effect wasn't read are refused with the files' text ({refused.Refusal ?? "none"}) [Task 15]");
    }

    /// <summary>Only the looks changed since the build: the preview shows the new document once they are in; any other change makes it stale.</summary>
    private static void OnlyLooks(Action<bool, string> check)
    {
        var content = Content(() => (true, AnimationDestination.NewMod));
        var source = BlenderMotionFixture.Source();
        var built = new TimelineDocument(30, 30, null, [Effect("t1", 0, new TimelineEffectEdit { Hue = 30 })], 2);
        content.StartBuild(built, source, null, TimelineEffectLooks.Redirectable(built).Document);

        var retinted = TimelineEdits.Replace(built, built.Events[0] with { Look = new TimelineEffectEdit { Hue = 90 } });
        content.CheckStale(retinted, liveOver: false);
        check(!content.PreviewStale && content.StillShows(retinted, source, null, live: false) && !content.StillShows(built, source, null, live: false),
            "preview content: a change of looks alone leaves the preview showing the document, which it follows [Task 15]");

        var moved = TimelineEdits.Replace(retinted, retinted.Events[0] with { Start = 9 });
        content.CheckStale(moved, liveOver: false);
        check(content.PreviewStale && !content.StillShows(moved, source, null, live: false) && content.StillShows(retinted, source, null, live: false),
            "preview content: an event moved makes the preview stale, which keeps the last document it showed [Task 15]");

        // Bones left out show under Live over the preview without a build; Live turned off goes back to the built document, and the same
        // document is checked anew, stale now (review L3).
        var excluded = built with { ExcludedBones = ["j_kosi"] };
        content.CheckStale(excluded, liveOver: true);
        var underLive = !content.PreviewStale && content.StillShows(excluded, source, null, live: true);
        content.BackToBuilt();
        var back = content.StillShows(built, source, null, live: false);
        content.CheckStale(excluded, liveOver: false);
        check(underLive && back && content.PreviewStale,
            "preview content: back to the built document, the document Live showed is checked anew and needs a build [Task 15; review L3]");

        // A face's speed is written into the timeline; which copy follows which is the editor's own, so the built files stay the same.
        TimelineEvent Event(string key, string magic, TimelineLane lane, string path, string? follows = null) =>
            new(key, magic, lane, 0, 30, true, path, TimelineAccess.Editable, null, false, ImmutableDictionary<string, double>.Empty) { Follows = follows };
        var timed = new TimelineDocument(30, 30, null, [Event("t1", "C010", TimelineLane.Expression, "cfxf_smile"),
            Event("t2", "C063", TimelineLane.Sound, "sound/a.scd"), Event("t3", "C063", TimelineLane.Sound, "sound/a.scd", "t2")], 4);
        var shown = Content(() => (true, AnimationDestination.NewMod));
        shown.StartBuild(timed, source, null, TimelineEffectLooks.Redirectable(timed).Document);
        shown.CheckStale(TimelineCopies.Unlink(timed, "t3"), liveOver: false);
        var unlinked = !shown.PreviewStale;
        shown.CheckStale(timed with { Events = timed.Events.SetItem(0, TimelineEdits.WithSpeed(timed.Events[0], 50)) }, liveOver: false);
        check(unlinked && shown.PreviewStale, "preview content: a face's speed changed makes the preview stale, a copy unlinked doesn't");
    }
}
