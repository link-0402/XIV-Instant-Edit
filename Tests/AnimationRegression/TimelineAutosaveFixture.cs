using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

/// <summary>
/// The Timeline window's kept unsaved edits: a document with every kind of edit, its sound edits and imports
/// come back from disk as they went in, and forgetting them leaves none. When they are kept, offered and
/// restored is the window's, checked in game.
/// </summary>
internal static class TimelineAutosaveFixture
{
    private const string Pap = "chara/human/c0801/animation/a0001/bt_common/emote/dance.pap";

    public static void Run(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ie-autosave-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AnimationJournalStore(dir);
            check(store.LoadAutosave() == null, "no kept edits at first");
            var kept = Snapshot();
            store.SaveAutosave(kept);
            var file = Path.Combine(dir, "AnimationEdits", "timeline-autosave.json");
            var written = File.ReadAllText(file);
            var back = store.LoadAutosave()!;
            store.SaveAutosave(back);
            check(File.ReadAllText(file) == written, "kept edits come back byte for byte");

            var doc = back.Restored;
            var sound = new TimelineSoundKey("sound/foot/step.scd", 1);
            check(doc.SoundEdits.TryGetValue(sound with { Path = "SOUND/foot/step.scd" }, out var edit) && edit.Volume == .5f && edit.VolumeDb == 4.5f && edit.Gain == 2.5f &&
                  edit.Alternatives.Length == 2 && edit.Alternatives[1].Import == "instant_edit/step.scd", "sound edits come back by their key");
            check(doc.Events.Length == 3 && doc.Events[1].Look is { Glow: 2, Colors.Length: 1 } look && look.Tint == new Vector3(1, 2, 3) &&
                  look.Colors[0].To == Vector3.UnitX && doc.Events[0].Values["SoundIndex"] == 1, "events come back with their values and looks");
            var keptSource = kept.Restored.Events[2].Source!;
            check(doc.Events[2].Source is { } source && source with { Files = keptSource.Files, Textures = keptSource.Textures } == keptSource &&
                  source.Files.OrderBy(p => p.Key).SequenceEqual(keptSource.Files.OrderBy(p => p.Key)) &&
                  source.Textures.OrderBy(p => p.Key).SequenceEqual(keptSource.Textures.OrderBy(p => p.Key)) &&
                  doc.Events[0].Source == null && doc.Events[1].Source == null,
                "a prop from a mod comes back with its source, and the other events without one");

            // An autosave written before events had a source.
            var older = JsonNode.Parse(written)!;
            foreach (var name in new[] { "Document", "Restored" })
                if (older[name]?["Events"] is JsonArray events)
                    foreach (var ev in events)
                        if (ev is JsonObject item && item.ContainsKey("Source") && item["Source"] is null)
                            item.Remove("Source");
            check(!older.ToJsonString().Contains("\"Source\":null", StringComparison.Ordinal), "the older autosave has no Source entries");
            older.AsObject().Remove("Format");
            File.WriteAllText(file, older.ToJsonString());
            var olderBack = store.LoadAutosave()!;
            check(olderBack.Restored.Events[0].Source == null && olderBack.Restored.Events[1].Source == null &&
                  olderBack.Restored.Events[2].Source is { Body: 9000 }, "an autosave without sources loads with none");
            check(back.Format == TimelineAutosave.PlacesFormat && olderBack.Format == 0,
                "kept edits say they keep places; an older build's, written without a format, read as format 0");
            check(doc.Events[1].Look is { Stop: 12 } placed && placed.Move == new Vector3(0, .25f, 0) && placed.Turn == new Vector3(0, MathF.PI / 2, 0) &&
                  doc.Events[2] is { Group: "p1", Place: { State: 1, OwnState: true, Bone: "n_buki_l", Size: 1.25f } prop } &&
                  prop.Move == new Vector3(.1f, 0, 0) && prop.Turn == new Vector3(0, 0, .5f),
                "an effect's move, turn and stop and a prop's group and place come back");
            check(doc.Motion is [{ Key: "m1", Keys: [{ Bones.Count: 1 }] }] && doc.NextMotionKey == 2 && doc.Cuts?.Parts.Length == 2 &&
                  doc.Cuts.Joins[0] == MotionJoin.ForCut, "bone layers and cuts come back");
            check(doc.Replacement is { Frames: 45, Report.Changed: 1, Pap: [4, 5, 6] } && doc.ExcludedBones is ["j_ude_a_l"] &&
                  doc.SoundCuts["t1"] && doc.Expression && doc.HeaderLength == 30 && doc.Length == 90 && doc.SourceLength == 100,
                  "the motion from Blender and the clip's settings come back");
            check(back.Imports is [{ GamePath: "instant_edit/step.scd", Rebuild: null } import] && import.Files["instant_edit/step.scd"] is [1, 2, 3] &&
                  back.FileHash == "file" && back.BaseHash == "base" && back.Capture.Clip.GamePath == Pap && back.Startup, "imports and the clip's identity come back");

            // An autosave from a build whose face and lip events kept the set they were placed from (2026-11-04).
            var withPacks = JsonNode.Parse(written)!;
            foreach (var name in new[] { "Document", "Restored" })
                if (withPacks[name]?["Events"] is JsonArray events)
                    foreach (var ev in events)
                        if (ev is JsonObject item)
                            item["Pack"] = "set/b";
            File.WriteAllText(file, withPacks.ToJsonString());
            check(store.LoadAutosave() is { } packed && packed.Restored.Events.Length == 3 && packed.Restored.Events[0].Values["SoundIndex"] == 1,
                "an autosave whose events name a face set still loads");

            // An autosave from before replacements named their kind (2026-11-12): a report means Blender's, none a still pose.
            var unnamed = JsonNode.Parse(written)!;
            var removed = 0;
            foreach (var name in new[] { "Document", "Restored" })
                if ((unnamed[name]?["Replacement"] as JsonObject)?.Remove("Kind") == true)
                    removed++;
            File.WriteAllText(file, unnamed.ToJsonString());
            var blender = store.LoadAutosave()!.Restored.Replacement;
            foreach (var name in new[] { "Document", "Restored" })
                if (unnamed[name]?["Replacement"] is JsonObject replacement)
                    replacement["Report"] = null;
            File.WriteAllText(file, unnamed.ToJsonString());
            var still = store.LoadAutosave()!.Restored.Replacement;
            check(removed > 0 && back.Restored.Replacement?.Kind == ReplacementKind.Blender && blender is { Kind: ReplacementKind.Blender, Still: false } &&
                  still is { Kind: ReplacementKind.Still, Still: true, Frames: 45 },
                "an autosave without replacement kinds loads Blender's motion and the still pose as they were");

            store.ClearAutosave();
            check(store.LoadAutosave() == null && !File.Exists(file), "forgetting the kept edits removes them");

            // A partner's workspace keeps its edits in a file of its own.
            var partner = Guid.NewGuid().ToString("N");
            check(AnimationJournalStore.AutosaveName(null) == "timeline-autosave.json" &&
                  AnimationJournalStore.AutosaveName(partner) == $"timeline-autosave-{partner}.json",
                "a partner workspace's kept edits are named by its preset, yours stay timeline-autosave.json");
            store.SaveAutosave(kept, partner);
            check(!File.Exists(file) && File.Exists(Path.Combine(dir, "AnimationEdits", AnimationJournalStore.AutosaveName(partner))),
                "a partner's kept edits leave yours alone");
            store.SaveAutosave(kept);
            store.ClearAutosave(partner);
            check(store.LoadAutosave(partner) == null && store.LoadAutosave() != null, "forgetting a partner's kept edits leaves yours");
            store.SaveAutosave(kept with { FileHash = "partner" }, partner);
            check(store.LoadAutosave(partner)?.FileHash == "partner" && store.LoadAutosave()?.FileHash == "file", "each workspace reads its own kept edits");

            // The scene around them: who was there, where and what they played, without clips; not listed as a partner's.
            check(store.LoadKeptScene() == null, "no kept scene at first");
            var spot = new Vector3(1, 0, 2);
            store.SaveKeptScene(new TimelineSaveState(TimelineSaveState.CurrentFormat, DateTime.UtcNow, 1.5f,
                [new SaveStateActor(null, "You", Vector3.Zero, 0, 42, null), new SaveStateActor(Guid.Parse(partner), "Ring Partner", spot, .5f, 7, null)]));
            check(store.LoadKeptScene() is { PlayheadSeconds: 1.5f } scene && scene.Actors.Length == 2 && scene.Actors[1].Offset == spot &&
                  scene.Actors.All(a => a.Clip == null), "the kept scene comes back with its actors, spots and playhead");
            check(store.KeptPartners().SequenceEqual([Guid.Parse(partner)]), "the partners with kept edits, by their files; the scene isn't one");
            store.ClearKeptScene();
            check(store.LoadKeptScene() == null && store.LoadAutosave(partner) != null, "forgetting the scene leaves the kept edits");
        }
        finally { Directory.Delete(dir, recursive: true); }
        Versions(check);
        SlotSources(check);
        Lips(check);
        PropLayers(check);
    }

    /// <summary>
    /// A bending prop's own motion keeps its base and layers through the autosave, a link to the owner's bone with it; an autosave
    /// written before props had motion loads with none, and a link from before the owner flag as a partner's that keeps its offset.
    /// </summary>
    private static void PropLayers(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ie-autosave-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AnimationJournalStore(dir);
            var kept = Snapshot();
            var bending = new TimelineEvent("n3", "C198", TimelineLane.Prop, 0, 60, true, "", TimelineAccess.Editable, null, false,
                ImmutableDictionary<string, double>.Empty.Add("Model", 1912).Add("Body", 1).Add("SummonId", 0), Group: "p2",
                Source: new TimelinePropSource("Ring Mod", "Ring Mod", "chara/accessory/a0131/model/c0101a0131_ril.mdl", 1912, 1,
                    ImmutableDictionary<string, string>.Empty, ImmutableDictionary<string, string>.Empty, GearPropSlots.All[0], ["j_te_l", "j_ude_b_l"]));
            var pose = new MotionLayer("m2", MotionLayerKind.Pose, "Pose 1", 0, 60, 0, 0, 1, PoseComponents.All, MotionInterpolation.Smooth, ["n_hara"],
                [new MotionKey(10, ImmutableDictionary<string, BoneTransform>.Empty.Add("n_hara",
                    new BoneTransform(new Vector3(0, .1f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, .25f), Vector3.One)))]);
            var link = new MotionLayer("m3", MotionLayerKind.Link, "Link 1", 0, 60, 0, 0, 1, PoseComponents.All, MotionInterpolation.Smooth,
                Link: new MotionLink("j_te_l", null, "j_ude_b_l", string.Empty, 0, Owner: true, KeepOffset: false));
            var doc = kept.Document with
            {
                Events = [.. kept.Document.Events, bending],
                NextMotionKey = 4,
                PropMotion = ImmutableDictionary<ushort, PropMotion>.Empty.Add(1912, new PropMotion(PropBase.Still, [pose, link])),
            };
            check(kept.Document.PropMotion.IsEmpty, "a document made without prop motion has none, not null");
            store.SaveAutosave(kept with { Document = doc });
            var file = Path.Combine(dir, "AnimationEdits", "timeline-autosave.json");
            var written = File.ReadAllText(file);
            var back = store.LoadAutosave()!;
            check(back.Restored.PropMotion.Count == 1 && back.Restored.PropMotion.TryGetValue(1912, out var entry) && entry is
                {
                    Base: PropBase.Still,
                    Layers: [{ Key: "m2", Kind: MotionLayerKind.Pose, Keys: [{ Frame: 10, Bones.Count: 1 }] },
                             { Key: "m3", Link: { Owner: true, KeepOffset: false, Bone: "j_te_l", PartnerBone: "j_ude_b_l", Partner: null } }],
                } && back.Restored.NextMotionKey == 4 && back.Restored.Motion is [{ Key: "m1" }],
                "a prop's base and layers come back, its link to the owner's bone with them, beside the character's layers");
            store.SaveAutosave(back);
            check(File.ReadAllText(file) == written, "a prop's kept motion comes back byte for byte");

            // A link saved before links could follow the owner.
            var plain = JsonNode.Parse(written)!;
            var stripped = 0;
            if (plain["Document"]?["PropMotion"]?["1912"]?["Layers"] is JsonArray layers)
                foreach (var layer in layers)
                    if (layer?["Link"] is JsonObject old)
                        stripped += (old.Remove("Owner") ? 1 : 0) + (old.Remove("KeepOffset") ? 1 : 0);
            File.WriteAllText(file, plain.ToJsonString());
            check(stripped == 2 && store.LoadAutosave()?.Restored.PropMotion[1912].Layers[1].Link is { Owner: false, KeepOffset: true, PartnerBone: "j_ude_b_l" },
                "a link from before the owner flag loads as a partner's link that keeps its offset");

            // An autosave written before props had motion of their own.
            var older = JsonNode.Parse(written)!;
            var removed = (older["Document"] as JsonObject)?.Remove("PropMotion") == true;
            File.WriteAllText(file, older.ToJsonString());
            var olderBack = store.LoadAutosave();
            check(removed && olderBack?.Restored is { PropMotion.IsEmpty: true, Events.Length: 4 }, "an autosave without prop motion loads with none");
            store.SaveAutosave(olderBack!);
            check(store.LoadAutosave() != null, "and saves again");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>Lips made from a sound keep their link and Mouth open through the autosave; an older autosave loads with none.</summary>
    private static void Lips(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ie-autosave-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AnimationJournalStore(dir);
            var kept = Snapshot();
            var lips = new TimelineEvent("n4", "C010", TimelineLane.LipSync, 3, 40, false, "cfxl_ie_lips", TimelineAccess.Editable, null, false,
                ImmutableDictionary<string, double>.Empty.Add(TmbEntrySchema.TimeControlField, 0), LipsOf: "t1", MouthOpen: 1.5f, Weights: [new(10, .5f), new(20, 1)]);
            store.SaveAutosave(kept with { Document = kept.Document with { Events = [.. kept.Document.Events, lips] } });
            var file = Path.Combine(dir, "AnimationEdits", "timeline-autosave.json");
            var written = File.ReadAllText(file);
            check(store.LoadAutosave()!.Restored.Events[3] is { LipsOf: "t1", MouthOpen: 1.5f }, "lips come back linked to their sound with their Mouth open");
            check(store.LoadAutosave()!.Restored.Events[3].Weights is { } points && points.SequenceEqual([new MotionWeight(10, .5f), new MotionWeight(20, 1)]) &&
                  store.LoadAutosave()!.Restored.Events[0].Weights == null, "lips come back with their weight points, other events with none");

            var older = JsonNode.Parse(written)!;
            var removed = 0;
            foreach (var name in new[] { "Document", "Restored" })
                if (older[name]?["Events"] is JsonArray list)
                    foreach (var ev in list)
                        if (ev is JsonObject item)
                            removed += (item.Remove("LipsOf") ? 1 : 0) + (item.Remove("MouthOpen") ? 1 : 0) + (item.Remove("Weights") ? 1 : 0);
            File.WriteAllText(file, older.ToJsonString());
            check(removed > 0 && store.LoadAutosave()?.Restored.Events is { Length: 4 } events && events.All(e => e.LipsOf == null && e.MouthOpen == null && e.Weights == null),
                "an autosave from before lips followed sounds loads with none");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>
    /// A prop on a game prop slot keeps its slot and bones through the autosave; a plain prop's come back as none, and an
    /// autosave written before sources had them loads with none and saves again.
    /// </summary>
    private static void SlotSources(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ie-autosave-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AnimationJournalStore(dir);
            var kept = Snapshot();
            var slotSource = new TimelinePropSource("Ring Mod", "Ring Mod", "chara/accessory/a0131/model/c0101a0131_ril.mdl", 1912, 1,
                ImmutableDictionary<string, string>.Empty.Add("chara/weapon/w1912/obj/body/b0001/model/w1912b0001.mdl", @"file:C:\mods\Ring Mod\ring.mdl"),
                ImmutableDictionary<string, string>.Empty, GearPropSlots.All[0], ["j_te_l", "j_ude_b_l"]);
            var bending = new TimelineEvent("n3", "C198", TimelineLane.Prop, 0, 60, true, "", TimelineAccess.Editable, null, false,
                ImmutableDictionary<string, double>.Empty.Add("Model", 1912).Add("Body", 1).Add("SummonId", 0).Add("AtchState", 3), Group: "p2",
                Source: slotSource);
            var doc = kept.Document with { Events = [.. kept.Document.Events, bending] };
            check(!kept.Document.Events[2].Source!.ItemBones.IsDefault && kept.Document.Events[2].Source!.Slot is null,
                "a prop source made without the new fields has no slot and empty, not default, item bones");
            store.SaveAutosave(kept with { Document = doc });
            var file = Path.Combine(dir, "AnimationEdits", "timeline-autosave.json");
            var written = File.ReadAllText(file);
            var back = store.LoadAutosave()!;
            var events = back.Restored.Events;
            check(events.Length == 4 && events[3].Source is { Slot: { Set: 1912, Body: 1, Code: "msg" } } source &&
                  source.ItemBones.SequenceEqual(slotSource.ItemBones) && source with { Files = slotSource.Files, Textures = slotSource.Textures, ItemBones = slotSource.ItemBones } == slotSource,
                "a slot prop comes back with its slot and item bones");
            check(events[2].Source is { Slot: null } plain && !plain.ItemBones.IsDefault && plain.ItemBones.IsEmpty,
                "a plain prop from a mod comes back with no slot and no item bones");
            store.SaveAutosave(back);
            check(File.ReadAllText(file) == written, "a slot prop's kept edits come back byte for byte");

            // An autosave written before sources had a slot and item bones.
            var older = JsonNode.Parse(written)!;
            var removed = 0;
            foreach (var name in new[] { "Document", "Restored" })
                if (older[name]?["Events"] is JsonArray list)
                    foreach (var ev in list)
                        if (ev?["Source"] is JsonObject old)
                            removed += (old.Remove("Slot") ? 1 : 0) + (old.Remove("ItemBones") ? 1 : 0);
            File.WriteAllText(file, older.ToJsonString());
            var olderBack = store.LoadAutosave();
            check(removed > 0 && olderBack?.Restored.Events is { Length: 4 } olderEvents &&
                  olderEvents.All(e => e.Source is null || e.Source.Slot is null && !e.Source.ItemBones.IsDefault && e.Source.ItemBones.IsEmpty),
                "an autosave without slots and item bones loads with none");
            store.SaveAutosave(olderBack!);
            check(store.LoadAutosave() != null, "and saves again");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>A saved edit whose cuts play frames again is a version 4 record, which older builds refuse; any other stays version 3.</summary>
    private static void Versions(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ie-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AnimationJournalStore(dir);
            var capture = Snapshot().Capture;
            AnimationEditJournal Saved(MotionCuts cuts)
            {
                var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline,
                    Timeline: new AnimationTimelineEdit(false, 0, cuts.Kept / 30f, [], "base", cuts));
                var journal = new AnimationEditJournal { Id = request.Id, Request = request, State = "Completed" };
                store.Save(journal);
                return journal;
            }
            int Written(AnimationEditJournal journal) =>
                JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "AnimationEdits", journal.Id.ToString("N"), "journal.json")))!["Version"]!.GetValue<int>();
            var repeat = Saved(new MotionCuts(100, [new(0, 100), new(0, 40)], [MotionJoin.ForCut]));
            var inOrder = Saved(new MotionCuts(100, [new(0, 40), new(60, 100)], [MotionJoin.ForCut]));
            check(Written(repeat) == 4 && Written(inOrder) == 3, "a saved edit with a repeat is a version 4 record, one with cuts in order version 3");
            var loaded = new AnimationJournalStore(dir).Load();
            check(loaded.Count == 2 && loaded.Single(j => j.Id == repeat.Id).Request.Timeline!.Cuts!.HasRepeats &&
                  !loaded.Single(j => j.Id == inOrder.Id).Request.Timeline!.Cuts!.HasRepeats, "both load, the repeat with its parts as saved");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static TimelineAutosave Snapshot()
    {
        var clip = new AnimationClip(Pap, "loop", 0, 0, 42, "chara/test.sklb");
        var capture = new AnimationCapture("cap", 1, 1, Guid.NewGuid(), "Test", "Dance", clip, clip, [clip.GamePath],
            [new AnimationResource(clip.GamePath, "dance.pap", "hash")],
            DateTime.UtcNow, true);
        var layer = new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Smooth, ["j_kubi"],
            [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_kubi",
                new BoneTransform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .5f), Vector3.One)))], true);
        var step = new TimelineEvent("t1", "C063", TimelineLane.Sound, 5, 0, false, "sound/foot/step.scd", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty.Add("SoundIndex", 1), Pin: "own0");
        var effect = new TimelineEvent("n1", "C173", TimelineLane.Effect, 10, 20, true, "vfx/fx.avfx", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty, Look: new TimelineEffectEdit
            {
                Tint = new Vector3(1, 2, 3), Glow = 2, Colors = [(Vector3.One, Vector3.UnitX)], Move = new Vector3(0, .25f, 0),
                Turn = new Vector3(0, MathF.PI / 2, 0), Stop = 12,
            });
        var source = new TimelinePropSource("Monster Prop", "Monster Prop", "chara/monster/m8044/obj/body/b0001/model/m8044b0001.mdl", 9001, 9000,
            ImmutableDictionary<string, string>.Empty
                .Add("chara/weapon/w9001/obj/body/b9000/model/w9001b9000.mdl", @"file:C:\mods\Monster Prop\m8044b0001.mdl")
                .Add("chara/weapon/w9001/obj/body/b9000/texture/d.tex", "game:chara/monster/m8044/obj/body/b0001/texture/d.tex"),
            ImmutableDictionary<string, string>.Empty.Add("chara/monster/m8044/obj/body/b0001/texture/d.tex", "chara/weapon/w9001/obj/body/b9000/texture/d.tex"));
        // A prop from a mod that also has a place: both come back.
        var prop = new TimelineEvent("n2", "C198", TimelineLane.Prop, 0, 60, true, "", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty.Add("Model", 9001).Add("Body", 9000).Add("SummonId", 1), Group: "p1",
            Place: new TimelinePropPlace(1, true, "n_buki_l", new Vector3(.1f, 0, 0), new Vector3(0, 0, .5f), 1.25f), Source: source);
        var sound = new TimelineSoundEdit([new TimelineSoundAlternative("own0", 0, null, 50, 0, 0, null, null),
            new TimelineSoundAlternative("new1", -1, "instant_edit/step.scd", 50, 0, 1, .8f, 100)], false, Volume: .5f, VolumeDb: 4.5f, Gain: 2.5f);
        var doc = new TimelineDocument(90, 100, "emot/laugh", [step, effect, prop], 3)
        {
            Motion = [layer],
            NextMotionKey = 2,
            Cuts = new MotionCuts(100, [new(0, 40), new(60, 100)], [MotionJoin.ForCut]),
            Replacement = new MotionReplacement([4, 5, 6], "print", "hash", 45, "Walk", "Body", new BlenderMotionReport(4, 1, 0, false), ReplacementKind.Blender),
            ExcludedBones = ["j_ude_a_l"],
            SoundCuts = ImmutableDictionary<string, bool>.Empty.Add("t1", true),
            SoundEdits = ImmutableDictionary<TimelineSoundKey, TimelineSoundEdit>.Empty.Add(new TimelineSoundKey("sound/foot/step.scd", 1), sound),
            Expression = true,
            HeaderLength = 30,
        };
        var import = new TimelineImport("instant_edit/step.scd",
            ImmutableDictionary<string, byte[]>.Empty.Add("instant_edit/step.scd", [1, 2, 3]), 1.5f,
            Rebuild: ImmutableDictionary<string, Func<byte[], byte[]>>.Empty.Add("instant_edit/step.scd", b => b));
        return new TimelineAutosave(capture, true, "file", "base", doc, [.. doc.SoundEdits.Select(p => (p.Key, p.Value))], [import], DateTime.UtcNow,
            TimelineAutosave.PlacesFormat);
    }
}
