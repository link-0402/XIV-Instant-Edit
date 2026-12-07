using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// A bending prop's own motion on its owner's document: what an entry is, when it goes, how its layers are mapped, and the
/// link that follows the owner's bone.
/// </summary>
internal static class PropMotionFixture
{
    private const ushort Set = 1912;

    public static void Run(Action<bool, string> check)
    {
        try { Entries(check); }
        catch (Exception ex) { check(false, $"prop motion entries: {ex.GetType().Name}: {ex.Message}"); }
        try { Pruning(check); }
        catch (Exception ex) { check(false, $"prop motion pruning: {ex.GetType().Name}: {ex.Message}"); }
        try { Mapping(check); }
        catch (Exception ex) { check(false, $"prop motion mapping: {ex.GetType().Name}: {ex.Message}"); }
        try { OwnerLinks(check); }
        catch (Exception ex) { check(false, $"prop motion links: {ex.GetType().Name}: {ex.Message}"); }
        try { Plans(check); }
        catch (Exception ex) { check(false, $"prop motion plans: {ex.GetType().Name}: {ex.Message}"); }
    }

    internal static TimelinePropSource Source() =>
        new("ring mod", "Ring Mod", "chara/accessory/a0131/model/c0101a0131_ril.mdl", Set, 1, ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, string>.Empty, GearPropSlots.All[0], ["ring_a", "ring_b"]);

    /// <summary> A prop's summon: on the game prop slot unless <paramref name="model"/> and <paramref name="body"/> say otherwise. </summary>
    internal static TimelineEvent Summon(string key, ushort model = Set, ushort body = 1, bool source = true) =>
        new(key, "C198", TimelineLane.Prop, 0, 60, true, "", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty.Add("Model", model).Add("Body", body).Add("SummonId", 0), Group: "p1", Source: source ? Source() : null);

    internal static TimelineDocument Doc(int length, params TimelineEvent[] events) => new(length, length, null, [.. events], 1);

    internal static MotionLayer Layer(string key, MotionLayerKind kind = MotionLayerKind.Pose, string bone = "ring_b") =>
        new(key, kind, "Layer", 0, 60, 0, 0, 1, PoseComponents.All, MotionInterpolation.Smooth, [bone]);

    private static void Entries(Action<bool, string> check)
    {
        var doc = Doc(60, Summon("n1"));
        check(PropMotions.Of(doc, Set) == null && doc.PropMotion.IsEmpty, "no entry means Follows with no layers");
        var still = PropMotions.SetBase(doc, Set, PropBase.Still);
        check(PropMotions.Of(still, Set) is { Base: PropBase.Still, Layers.IsEmpty: true, Plain: false }, "a base change makes the entry");
        check(ReferenceEquals(PropMotions.SetBase(still, Set, PropBase.Still), still), "the same base again is no edit");
        var back = PropMotions.SetBase(still, Set, PropBase.Follows);
        check(!ReferenceEquals(back, still) && back.PropMotion.IsEmpty, "back on Follows with no layers the entry goes");
        check(ReferenceEquals(PropMotions.With(doc, Set, new PropMotion(PropBase.Follows)), doc) && ReferenceEquals(PropMotions.With(doc, Set, null), doc),
            "a plain entry on a plain document is no edit");
        var layered = PropMotions.With(doc, Set, new PropMotion(PropBase.Follows, [Layer("m1")]));
        check(PropMotions.Of(layered, Set) is { Base: PropBase.Follows, Layers: [{ Key: "m1" }], Plain: false }, "Follows with a layer keeps its entry");
        check(ReferenceEquals(PropMotions.With(layered, Set, PropMotions.Of(layered, Set)), layered), "the same entry again is no edit");
        check(PropMotions.Of(PropMotions.SetBase(layered, Set, PropBase.Still), Set) is { Base: PropBase.Still, Layers: [{ Key: "m1" }] },
            "a base change keeps the layers");
        check(PropMotions.With(layered, Set, null).PropMotion.IsEmpty, "no entry takes the layers with it");
        check(new PropMotion(PropBase.Still).Layers is { IsDefault: false, IsEmpty: true }, "an entry made without layers has none, not a default array");
        check(new PropMotion(PropBase.Still, [Layer("m1"), Layer("m2") with { Kind = (MotionLayerKind)13 }]).Layers is [{ Key: "m1" }],
            "a removed kind's layer is left out");
        check(default(PropBase) == PropBase.Follows, "a base saved without a value reads as Follows");
        check(PropMotions.Effective(PropBase.AsSaved, false) == PropBase.Follows && PropMotions.Effective(PropBase.AsSaved, true) == PropBase.AsSaved &&
              PropMotions.Effective(PropBase.Still, false) == PropBase.Still && PropMotions.Effective(PropBase.Follows, true) == PropBase.Follows,
            "As saved needs its file, the other bases don't");
    }

    private static void Pruning(Action<bool, string> check)
    {
        var doc = Doc(60, Summon("n1"));
        var still = PropMotions.SetBase(doc, Set, PropBase.Still);
        check(ReferenceEquals(PropMotions.Prune(doc), doc) && ReferenceEquals(PropMotions.Prune(still), still),
            "pruning keeps an entry whose summon is there, the same instance");
        check(PropMotions.Prune(still with { Events = [] }).PropMotion.IsEmpty, "an entry without its summon is pruned");
        var sourceless = still with { Events = [Summon("n1", source: false)] };
        check(ReferenceEquals(PropMotions.Prune(sourceless), sourceless), "a summon on the slot without a source still holds its entry");
        check(PropMotions.Prune(still with { Events = [Summon("n1", model: 9901, body: 26)] }).PropMotion.IsEmpty, "a summon moved off the slot loses the entry");
        var two = still with { PropMotion = still.PropMotion.Add(1906, new PropMotion(PropBase.Still)) };
        check(PropMotions.Prune(two).PropMotion.Keys.SequenceEqual([Set]), "an entry for a set that is no slot goes, the held one stays");
    }

    private static void Mapping(Action<bool, string> check)
    {
        var doc = Doc(60, Summon("n1"));
        var layered = PropMotions.With(doc, Set, new PropMotion(PropBase.Follows, [Layer("m1")]));
        check(ReferenceEquals(PropMotions.MapLayers(layered, layers => layers), layered), "mapping layers onto themselves is no edit");
        var shifted = PropMotions.MapLayers(layered, layers => [.. layers.Select(layer => layer with { Start = 10 })]);
        check(PropMotions.Of(shifted, Set) is { Layers: [{ Start: 10 }] } && PropMotions.Of(layered, Set) is { Layers: [{ Start: 0 }] },
            "mapped layers land in a new document");
        check(PropMotions.MapLayers(layered, _ => []).PropMotion.IsEmpty, "Follows left without layers loses its entry");
        var still = PropMotions.SetBase(layered, Set, PropBase.Still);
        check(PropMotions.Of(PropMotions.MapLayers(still, _ => []), Set) is { Base: PropBase.Still, Layers.IsEmpty: true }, "another base left without layers stays");
        check(ReferenceEquals(PropMotions.MapLayers(doc, _ => throw new InvalidOperationException()), doc), "a document without entries has nothing to map");
    }

    private static void OwnerLinks(Action<bool, string> check)
    {
        var link = new MotionLink("ring_a", null, "j_te_l", string.Empty, 0, Owner: true);
        check(link is { Owner: true, KeepOffset: true } && new MotionLink("j_te_l", null, "j_te_r", "clip", 0) is { Owner: false, KeepOffset: true },
            "a link follows a partner and keeps its offset unless it says otherwise");
        var layer = Layer("m3", MotionLayerKind.Link) with { Link = link };
        check(MotionEdits.Same(layer, layer with { Link = link with { Holds = [] } }) &&
              !MotionEdits.Same(layer, layer with { Link = link with { KeepOffset = false } }) &&
              !MotionEdits.Same(layer, layer with { Link = link with { Owner = false } }), "two links differ by whom they follow and by Keep offset");
        check(MotionLinks.HasLink([layer], link) && !MotionLinks.HasLink([layer], link with { Owner = false }), "a link to the owner's bone isn't a link to You's");
    }

    /// <summary>
    /// How a save makes one race's clip of a prop: a copy without an entry, baked for a base of its own or a layer that changes it,
    /// and for As saved the saved clip carried over as it is while nothing changes it, it fits the prop's bones and lasts as long.
    /// </summary>
    private static void Plans(Action<bool, string> check)
    {
        string[] layout = ["n_root", "n_hara", "ring_a", "ring_b", "ring_c"];
        const string clip = "cbew_sp54_c0101";
        string[] saved = [clip, "cbew_sp54_c0201"];
        var file = new PropBaseFile([1, 2, 3], "a", [.. layout], true);
        var reordered = file with { Bones = ["n_root", "n_hara", "ring_b", "ring_a", "ring_c"] };
        var shorter = file with { Bones = [.. layout.Take(4)] };
        var asSaved = new PropMotion(PropBase.AsSaved);
        PropRacePlan Plan(PropMotion? entry, PropBaseFile? from, bool anyActive = false, bool sameLength = true, string race = clip) =>
            PropMotions.PlanRace(entry, from, layout, race, saved, anyActive, sameLength);

        check(file.Fits(layout) && !reordered.Fits(layout) && !shorter.Fits(layout) && !(file with { Bones = default }).Fits(layout),
            "a saved file fits a prop with the same bones in the same order");
        check(Plan(null, file) == PropRacePlan.Plain && Plan(null, null, anyActive: true, sameLength: false) == PropRacePlan.Plain,
            "a prop without an entry is a plain copy, whatever its mod holds");
        check(Plan(new PropMotion(PropBase.Still), file) == PropRacePlan.Bake && Plan(new PropMotion(PropBase.Follows, [Layer("m1")]), null) == PropRacePlan.Bake,
            "Starts still, and Follows with layers, are baked");
        check(Plan(asSaved, file) == PropRacePlan.Carry, "As saved with nothing changed carries the race's saved clip over");
        check(Plan(asSaved, file, anyActive: true) == PropRacePlan.Bake, "As saved with a layer that changes it is baked from the saved clip");
        check(Plan(asSaved, file, sameLength: false) == PropRacePlan.Bake, "As saved under a body of another length is baked again, to fit");
        check(Plan(asSaved, null) == PropRacePlan.BakeAsFollows && Plan(asSaved, reordered) == PropRacePlan.BakeAsFollows &&
              Plan(asSaved, shorter) == PropRacePlan.BakeAsFollows,
            "As saved without a file that fits the prop's bones is baked from Follows");
        check(Plan(asSaved, file, race: "cbew_sp54_c0301") == PropRacePlan.BakeAsFollows, "As saved for a race the file has no clip for is baked from Follows");

        var noise = Layer("m1", MotionLayerKind.Noise) with { Noise = new MotionNoise() };
        var link = Layer("m2", MotionLayerKind.Link) with { Components = PoseComponents.None, Link = new MotionLink("ring_a", null, "j_te_l", string.Empty, 0, Owner: true) };
        check(PropMotions.AnyActive(new PropMotion(PropBase.Still, [noise])) && !PropMotions.AnyActive(new PropMotion(PropBase.Still, [noise with { Enabled = false }])) &&
              !PropMotions.AnyActive(new PropMotion(PropBase.Still)),
            "a layer that is on changes the prop's motion, one that is off doesn't");
        check(PropMotions.AnyActive(new PropMotion(PropBase.Still, [link])) && !MotionEvaluator.Active(link) &&
              !PropMotions.AnyActive(new PropMotion(PropBase.Still, [link with { Amount = 0 }])) &&
              !PropMotions.AnyActive(new PropMotion(PropBase.Still, [link with { Link = link.Link! with { Owner = false } }])),
            "a link to the owner's bone counts while it is on with some weight, though its track is only built in the bake");
        check(GearPropRows.IsClip(clip) && GearPropRows.IsClip("cbew_sp54_c1801") && !GearPropRows.IsClip("cbew_sp54_c1201") && !GearPropRows.IsClip("cbew_sp54"),
            "a race's clip of the row family is known by its name");
    }
}
