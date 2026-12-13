using InstantEdit.Services.ItemEffects;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using InstantEdit.TestSupport;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The effect an item's set-up gives it: its number per set across the items, the IMC rows it is written
/// with (with and without materials, the default row, a number a mod's rows already name), what a part
/// toggle group carries then, the file and rows a live save compiles, the session's edits and the nodes,
/// and an open mod read back: the number its rows name, a new file, an EQP edit and Remove effect against
/// the rows the mod holds.
/// </summary>
internal static class SetupEffectScenarios
{
    private static readonly RaceGender HyurM = new(PlayerRace.Midlander, PlayerGender.Male);

    private static readonly GearSubject Top     = Gear(1, "Top", 6000, EquipSlot.Body);
    private static readonly GearSubject Bottoms = Gear(2, "Bottoms", 6000, EquipSlot.Legs);
    private static readonly GearSubject DyedTop = Gear(7, "Dyed Top", 6000, EquipSlot.Body);
    private static readonly GearSubject Ring    = Gear(9, "Ring", 6100, EquipSlot.RingRight);

    private static readonly ItemEffectTarget Body   = new(6000, ItemEffectSlot.Body);
    private static readonly ItemEffectTarget Legs   = new(6000, ItemEffectSlot.Legs);
    private static readonly ItemEffectTarget Finger = new(6100, ItemEffectSlot.RFinger);

    private const string TopModel   = "chara/equipment/e6000/model/c0101e6000_top.mdl";
    private const string LegsModel  = "chara/equipment/e6000/model/c0101e6000_dwn.mdl";
    private const string RingModel  = "chara/accessory/a6100/model/c0101a6100_rir.mdl";
    private const string GameEffect = "vfx/test/eff/glow.avfx";
    private const string Texture    = "vfx/test/texture/glow_t.atex";
    private const string Sources    = @"C:\made\up";
    private const string SomeMod    = @"C:\Mods\Some Mod";

    private static readonly (byte Material, byte Vfx, byte Sound) Plain = (1, 0, 0);

    private static readonly IReadOnlyDictionary<string, ResourceReplacement?> NoneBefore = new Dictionary<string, ResourceReplacement?>();
    private static readonly IReadOnlyDictionary<string, (OptionRef Option, string GamePath)> NoneApplied = new Dictionary<string, (OptionRef Option, string GamePath)>();
    private static readonly IReadOnlySet<string> NoneShared = new HashSet<string>();

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "SetupEffects");
        Directory.CreateDirectory(root);
        Scenarios.Run(NumbersPerSet);
        Scenarios.Run(RowsWithoutMaterials);
        Scenarios.Run(RowsWithMaterials);
        Scenarios.Run(RowsWithMaterialsKeepTheModsFields);
        Scenarios.Run(NumberTheRowsName);
        Scenarios.Run(Refusals);
        Scenarios.Run(PartTogglesWithAnEffect);
        Scenarios.Run(LeftOutPartsLetAnEffectPass);
        Scenarios.Run(CompilesFileAndRows);
        Scenarios.Run(HeldAndUnplaced);
        Scenarios.Run(ItemsOfOneModelInOnePlace);
        Scenarios.Run(() => TheSessionSetsAndRemoves(root));
        Scenarios.Run(NodesOfTheSetUp);
        Scenarios.Run(() => AnOpenModsEffect(root));
        Scenarios.Run(() => GameOnlyAndSharedEffects(root));
        Scenarios.Run(() => ThePartToggleGroupMadeHere(root));
        Scenarios.Run(() => AnEffectWithoutAModel(root));
    }

    // ── Numbers ──────────────────────────────────────────────────────────────

    private static void NumbersPerSet()
    {
        var plain = ImcOf(Body.Part, [Plain, Plain, Plain]);
        var top = Item(Top, Disk());
        var bottoms = Item(Bottoms, Disk("spark.avfx"));
        var hair = Item(new FeatureSubject(SubjectKind.Hair, HyurM, 5), Disk());

        var numbers = SetupEffectPlan.Numbers([top, bottoms, Item(DyedTop), hair], Game(plain));
        Require(numbers.Count == 2 && numbers[top.Key] is { Number: 1, Fixed: false, Problem: null } first && first.GamePath == Body.EffectPath(1)
                && numbers[bottoms.Key] is { Number: 2, Fixed: false, Problem: null } second && second.GamePath == Legs.EffectPath(2),
            $"set-up effect: two slots of one set get two numbers, and only gear with an effect gets one ({string.Join(", ", numbers.Select(n => $"{n.Key}:{n.Value.Number}"))})");

        var shared = SetupEffectPlan.Numbers([top, Item(DyedTop, Disk())], Game(plain));
        Require(shared[top.Key].Number == 1 && shared[DyedTop.Key].Number == 1, "set-up effect: two items of one set and slot share a number");

        var own = SetupEffectPlan.Numbers([top], Game(ImcOf(Body.Part, [Plain, (1, 3, 0), Plain])));
        Require(own[top.Key].Number == 3, $"set-up effect: a number only the slot's own rows use is taken ({own[top.Key].Number})");

        // The top's rows and the gloves' use 1, the bottoms' use 2.
        var taken = SetupEffectPlan.Numbers([top, bottoms], Game(ImcOf(Body.Part, [Plain, (1, 1, 0), Plain], (2, 1), (3, 2))));
        Require(taken[top.Key].Number == 3 && taken[bottoms.Key].Number == 2,
            $"set-up effect: a number another slot of the set uses is skipped ({taken[top.Key].Number}, {taken[bottoms.Key].Number})");

        var read = Item(Top, Disk(number: 1));
        var beside = SetupEffectPlan.Numbers([bottoms, read], Game(plain));
        Require(beside[read.Key] is { Number: 1, Fixed: true, Problem: null } && beside[bottoms.Key] is { Number: 2, Fixed: false },
            "set-up effect: a number the open mod's rows name stays, and the set's other slots keep off it");

        var unread = SetupEffectPlan.Numbers([top], Game(null))[top.Key];
        var unreadFixed = SetupEffectPlan.Numbers([read], Game(null))[read.Key];
        Require(unread is { Number: 0, Rows: null, Problem: SetupEffectPlan.NoImc } && unreadFixed is { Number: 1, Fixed: true, Problem: SetupEffectPlan.NoImc },
            "set-up effect: without the set's IMC file there is no number to give, and a read one can't be written");

        var entry = new ImcEntry(1, 0, 0x3FF, 0, 0, 0);
        var full = new ItemEffectRows(Body, [new ItemEffectRow(0, entry), new ItemEffectRow(1, entry)], Enumerable.Range(1, 255).Select(id => (byte)id).ToHashSet());
        var none = SetupEffectPlan.Numbers([top], (_, _) => full)[top.Key];
        Require(none is { Number: 0, Rows: not null, Problem.Length: > 0 } && none.Problem != SetupEffectPlan.NoImc,
            "set-up effect: a set with every number taken says so");
    }

    // ── Rows ─────────────────────────────────────────────────────────────────

    private static void RowsWithoutMaterials()
    {
        // A top whose variants read different material folders and play a sound; a ring.
        var game = Game(ImcOf(Body.Part, [(1, 0, 2), (1, 0, 2), (2, 0, 2), (3, 0, 2)]), ImcOf(Finger.Part, [Plain, Plain, (2, 0, 0)]));
        foreach (var (subject, target) in new[] { (Top, Body), (Ring, Finger) })
        {
            var item = Item(subject, Disk());
            var request = Request(item, game);
            var rows = game(item, target)!;
            Require(request.Effect is { Problem: null, Number: 1, GameSource: "" } effect && effect.GamePath == target.EffectPath(1)
                    && effect.SourcePath == item.Meta.Effect!.File,
                $"set-up effect: {subject.DisplayName}'s file goes under the number in the set's effect folder");
            Require(request.WritesImc && request.ImcRows.Select(row => (row.Variant, row.MaterialId, row.VfxId, row.SoundId))
                    .SequenceEqual(rows.Rows.Select(row => (row.Variant, row.Entry.MaterialId, (byte)1, row.Entry.SoundId))),
                $"set-up effect: without materials every row of {subject.DisplayName} keeps its own folder and sound and names the number");

            var window = ItemEffectPlan.Write(rows, new ItemEffectChange([1, 2, 3], false, new Dictionary<string, byte[]>(), null));
            Require(window.VfxId == 1 && SameEntries(Jsons(request.ImcRows), ItemEffectModWrite.Manipulations(window)),
                $"set-up effect: those are the rows the effect window writes for {subject.DisplayName}, field for field");
        }
    }

    private static void RowsWithMaterials()
    {
        // The game's default row reads folder 2; a build points every variant at v0001.
        var game = Game(ImcOf(Body.Part, [(2, 0, 2), (2, 0, 2), (3, 0, 1)]));
        var rows = Request(Item(Top, Disk()), game, materials: true).ImcRows;
        Require(rows.Count == 3 && rows.All(row => row.VfxId == 1), $"set-up effect: with materials every row names the number ({rows.Count})");
        Require(rows.Skip(1).Select(row => (row.Variant, row.MaterialId, row.SoundId)).SequenceEqual([((byte)1, (byte)1, (byte)2), ((byte)2, (byte)1, (byte)1)]),
            "set-up effect: the variants stay pointed at v0001 with their own fields");
        Require(rows[0] is { Variant: 0, MaterialId: 2, SoundId: 2, AttributeMask: 0x3FF, DecalId: 0 },
            "set-up effect: variant 0 is the game's row with only the number changed");

        var plain = Request(Item(Top), game, materials: true);
        Require(plain.ImcRows.Count == 2 && plain.ImcRows.All(row => row is { MaterialId: 1, VfxId: 0 } && row.Variant != 0),
            "set-up effect: without an effect an item with materials writes the rows it wrote before");
        Require(!Request(Item(Top), game).WritesImc, "set-up effect: without either it writes none");
    }

    /// <summary>
    /// An open mod whose rows have a sound, decals, part masks and animations of their own (as the effect window saves them,
    /// effect 4 included): rows written for materials keep them, only the folder forced, when an effect is added and when
    /// the first material is set up. Without an effect the number stays the game's, so Remove effect takes it out.
    /// </summary>
    private static void RowsWithMaterialsKeepTheModsFields()
    {
        var game = Game(ImcOf(Body.Part, [(2, 0, 2), (2, 0, 2), (3, 0, 1)]));
        static ImcEntry Own(byte material, byte decal, ushort mask, byte animation) => new(material, decal, mask, 7, 4, animation);
        var modRows = new ItemEffectRows(Body, [new ItemEffectRow(0, Own(2, 0, 0x3FF, 0)), new ItemEffectRow(1, Own(2, 5, 0x1F, 3)), new ItemEffectRow(2, Own(3, 6, 0x2F, 4))],
            new HashSet<byte>());
        Func<PortItem, ItemEffectTarget, ItemEffectRows?> mod = (_, _) => modRows;
        var forced = Forced(game(Item(Top), Body)!, EquipSlot.Body);
        (byte, byte, ushort, byte, byte)[] kept = [(1, 5, 0x1F, 7, 3), (2, 6, 0x2F, 7, 4)];
        static (byte, byte, ushort, byte, byte) Fields(ModImcOverride row) => (row.Variant, row.DecalId, row.AttributeMask, row.SoundId, row.MaterialAnimationId);
        static string Said(IEnumerable<ModImcOverride> rows) => string.Join(" ", rows.Select(row => $"{Fields(row)}/{row.MaterialId}/{row.VfxId}"));

        var item = Item(Top, Disk());
        var (effect, variants) = SetupEffectPlan.Build(item.Meta.Effect!, Number(item, mod), EquipSlot.Body, true, forced);
        Require(effect.Problem == null && variants is { Count: 2 } && variants.Select(Fields).SequenceEqual(kept)
                && variants.All(row => row.MaterialId == 1 && row.VfxId == effect.Number),
            $"set-up effect: with materials the rows keep the mod's own sound, decals, masks and animations ({(variants == null ? "" : Said(variants))})");

        // Through the session, as a mod window saves: a first material set up on an item without an effect.
        var data = new ItemRequestData(_ => 0, (_, _) => Forced(game(item, Body)!, EquipSlot.Body), _ => null, _ => null,
            (_, _) => [HyurM], (_, race) => race, (_, _, _) => null, _ => new HashSet<RaceGender> { HyurM }, (_, _, _) => 0,
            (_, _) => null, (_, _) => true, (_, _) => null, _ => false, _ => null, _ => null, _ => []);
        PortItem WithMaterial()
        {
            var top = Item(Top);
            top.Materials.Add(new MaterialSetup { Name = "mt_c0101e6000_top_a" });
            return top;
        }
        var open = Session(mod);
        var first = WithMaterial();
        open.Items.Add(first);
        var rows = open.ItemRequest(first, data)?.ImcRows ?? [];
        Require(rows.Select(Fields).SequenceEqual(kept) && rows.All(row => row is { MaterialId: 1, VfxId: 0 }),
            $"set-up effect: in an open mod the first material keeps the mod's own fields, and the game's number ({Said(rows)})");

        var draft = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        var built = WithMaterial();
        draft.Items.Add(built);
        var drafted = draft.ItemRequest(built, data)?.ImcRows ?? [];
        Require(drafted.Select(row => (row.Variant, row.DecalId, row.SoundId)).SequenceEqual([((byte)1, (byte)0, (byte)2), ((byte)2, (byte)0, (byte)1)]),
            $"set-up effect: a build writes the game's own fields ({Said(drafted)})");
    }

    private static void NumberTheRowsName()
    {
        // An open mod whose variants show different effects: 3 on the first, none on the second, 4 on the third.
        var game = Game(ImcOf(Body.Part, [Plain, (1, 3, 0), Plain, (1, 4, 0)]));
        var named = Request(Item(Top, Disk(number: 3)), game);
        Require(named.Effect is { Number: 3, Problem: null } && named.ImcRows.Select(row => row.VfxId).SequenceEqual(new byte[] { 0, 3, 0, 4 }),
            $"set-up effect: a number the rows name leaves every row's own number ({string.Join(", ", named.ImcRows.Select(row => row.VfxId))})");

        var moved = Request(Item(Top, Disk(number: 7)), game);
        Require(moved.Effect is { Number: 7, Problem: null } && moved.Effect.GamePath == Body.EffectPath(7) && moved.ImcRows.Count == 4 && moved.ImcRows.All(row => row.VfxId == 7),
            "set-up effect: a number no row names goes onto every row");

        var withMaterials = Request(Item(Top, Disk(number: 3)), game, materials: true);
        Require(withMaterials.ImcRows.Select(row => (row.VfxId, row.MaterialId))
                .SequenceEqual([((byte)0, (byte)1), ((byte)3, (byte)1), ((byte)0, (byte)1), ((byte)4, (byte)1)]),
            "set-up effect: with materials too, each row keeps the number it has");
    }

    private static void Refusals()
    {
        var game = Game(ImcOf(Body.Part, [Plain, Plain, Plain]));
        var item = Item(Top, Disk());
        var forced = Forced(game(item, Body)!, EquipSlot.Body);

        var (noImc, kept) = SetupEffectPlan.Build(item.Meta.Effect!, Number(item, Game(null)), EquipSlot.Body, false, forced);
        Require(noImc is { Problem: SetupEffectPlan.NoImc, Number: 0, GamePath: "", DefaultRow: null } && ReferenceEquals(kept, forced),
            "set-up effect: without the IMC file the effect is refused and the item's rows stay as they were");

        var number = Number(item, game);
        var (noFile, _) = SetupEffectPlan.Build(new ItemEffectSetup(), number, EquipSlot.Body, false, forced);
        Require(noFile.Problem is { Length: > 0 } && noFile.Problem != SetupEffectPlan.NoImc, "set-up effect: an effect with no file is refused");

        var glow = new ItemEffectSetup { GamePath = GameEffect, Label = "Glow" };
        var (unread, _) = SetupEffectPlan.Build(glow, number, EquipSlot.Body, false, forced, _ => null);
        Require(unread.Problem?.Contains("glow.avfx", StringComparison.Ordinal) == true && unread.Label == "Glow",
            "set-up effect: a game effect a build can't read is refused by name");
        var (copied, _) = SetupEffectPlan.Build(glow, number, EquipSlot.Body, false, forced, path => path == GameEffect ? new byte[] { 9, 8, 7 } : null);
        Require(copied is { Problem: null, GameSource: GameEffect, SourcePath: "", Content: [9, 8, 7] }, "set-up effect: a build takes a game effect's bytes with it");
        var (later, _) = SetupEffectPlan.Build(glow, number, EquipSlot.Body, false, forced);
        Require(later is { Problem: null, GameSource: GameEffect, Content: null }, "set-up effect: an open mod's writer reads a game effect itself");

        // Nothing of a refused effect is written: no file, and no row but the ones materials force.
        var refused = Request(Item(Top, new ItemEffectSetup()), game);
        var compile = Compile(refused);
        Require(refused.Effect?.Problem != null && !refused.WritesImc && refused.ImcRows.Count == 0 && compile.Files.Count == 0 && compile.Manipulations.Count == 0,
            "set-up effect: a refused effect writes no file and no row");
        var withMaterials = Request(Item(Top, new ItemEffectSetup()), game, materials: true);
        Require(withMaterials.ImcRows.Count == 2 && withMaterials.ImcRows.All(row => row is { VfxId: 0, MaterialId: 1 } && row.Variant != 0),
            "set-up effect: beside materials, a refused effect leaves the rows the materials need");
    }

    // ── Part toggles ─────────────────────────────────────────────────────────

    private static void PartTogglesWithAnEffect()
    {
        string[] tags = ["atr_tv_a", "atr_tv_b"];
        PartTogglePlan Plan(ItemBuildRequest request, bool inOption = false)
            => PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, tags, request.ImcOverrides, request.WritesImc, 1, inOption);

        // Every variant reads folder 2, so the group can carry the whole entry.
        var agreeing = Request(Item(Top, Disk()), Game(ImcOf(Body.Part, [(2, 0, 0), (2, 0, 0), (2, 0, 0)])), parts: tags);
        var plan = Plan(agreeing);
        Require(plan.Problem == null && plan.Group?.Imc is { OnlyAttributes: false, Entry: { VfxId: 1, MaterialId: 2 } },
            "set-up effect: with an effect the part toggle group carries the item's entry, number and folder included");
        var json = plan.Group == null ? new JObject() : JObject.Parse(ModMetaWriter.GroupJson(plan.Group));
        Require((int?)json["DefaultEntry"]?["MaterialId"] == 2 && (int?)json["DefaultEntry"]?["VfxId"] == 1 && (bool?)json["OnlyAttributes"] == false,
            $"set-up effect: and writes them into the group ({json["DefaultEntry"]})");
        var compiled = Compile(agreeing);
        Require(compiled.Groups.SingleOrDefault()?.Imc?.Entry is { VfxId: 1, MaterialId: 2 } && compiled.Manipulations.Count == 3,
            "set-up effect: a live save makes that group beside the item's rows");

        // Variants reading different folders: the group would point them all at one.
        var folders = Game(ImcOf(Body.Part, [Plain, Plain, (2, 0, 0)]));
        var differing = Request(Item(Top, Disk()), folders, parts: tags);
        Require(Plan(differing) is { Group: null, Problem: not null } && Compile(differing).Groups.Count == 0,
            "set-up effect: an item whose variants read different material folders gets no part toggle group once it has an effect");
        var without = Request(Item(Top), folders, parts: tags);
        Require(!without.WritesImc && Compile(without).Groups.SingleOrDefault()?.Imc is { OnlyAttributes: true },
            "set-up effect: without the effect it keeps the group, which changes the mask alone");

        // Variants showing different effects of the mod's own.
        var effects = Request(Item(Top, Disk(number: 3)), Game(ImcOf(Body.Part, [Plain, (1, 3, 0), Plain])), parts: tags);
        Require(Plan(effects) is { Group: null, Problem: not null }, "set-up effect: variants naming different effects get no group");

        // In an option the group would show the effect with the option off.
        Require(Plan(agreeing, inOption: true) is { Group: null, Problem: not null }, "set-up effect: an item in an option gets no group once it has an effect");
    }

    /// <summary>A Parts group left out is not made, so it can't stand in an effect's way: the session lets the effect pass.</summary>
    private static void LeftOutPartsLetAnEffectPass()
    {
        var game = Game(ImcOf(Body.Part, [Plain, Plain, Plain]));
        var session = Session(game);
        var top = Item(Top, Disk());
        top.Meta.Option = "made-up-place";
        top.Meta.Parts  = new PartToggleSetup { LeftOut = true };
        var dyed = Item(DyedTop, Disk());   // the same model, with no set-up of its own
        session.Items.AddRange([top, dyed]);
        var number = SetupEffectPlan.Numbers([top], game)[top.Key];
        Require(!SetupEffectPlan.PartsCarry(number, EquipSlot.Body, false, null, inOption: true)
                && session.PartsCarryEffect(top, inOption: true) && session.PartsCarryEffect(dyed, inOption: true),
            "set-up effect: a group in an option can't carry an effect, but one left out, also by another item of the model, lets it pass");
    }

    // ── Live compile ─────────────────────────────────────────────────────────

    private static void CompilesFileAndRows()
    {
        var game = Game(ImcOf(Body.Part, [Plain, Plain, Plain]));
        string Key(string path) => WriteConflict.KeyFor(OptionRef.Default, path);

        // A library effect: its file under the number, and the texture it needs beside it.
        var library = Disk();
        library.Files[Texture] = Path.Combine(Sources, "glow_t.atex");
        var request = Request(Item(Top, library), game);
        var compile = Compile(request);
        Require(compile.Files.Count == 2 && compile.Files.GetValueOrDefault(Key(Body.EffectPath(1))) is { GameSource: "" } file && file.SourcePath == library.File
                && compile.Files.GetValueOrDefault(Key(Texture))?.SourcePath == library.Files[Texture],
            $"set-up effect: a live save writes the effect's file under its number and the files it needs ({string.Join(", ", compile.Files.Keys)})");
        Require(compile.Manipulations.Count == 3 && SameEntries(compile.Manipulations.Select(m => m.Json), Jsons(request.ImcRows))
                && compile.Manipulations.All(m => m.Option == OptionRef.Default && (string?)m.Json["Type"] == "Imc"),
            "set-up effect: and the rows a build writes, and no other entry");
        Require(compile.Files.Values.All(recipe => SourceLinks.LinksOutside(recipe, SomeMod)), "set-up effect: files of the user's own are let go of once written");

        // A game effect: a copy of the game's file, let go of once written too.
        var copy = Compile(Request(Item(Top, new ItemEffectSetup { GamePath = GameEffect }), game)).Files;
        Require(copy.Count == 1 && copy.GetValueOrDefault(Key(Body.EffectPath(1))) is { GameSource: GameEffect, SourcePath: "" } made && SourceLinks.LinksOutside(made, SomeMod),
            "set-up effect: a game effect is a copy of the game's file, let go of once written");

        // The mod's own file, as the reader gives it: nothing to let go of.
        var own = Compile(Request(Item(Top, new ItemEffectSetup { File = Path.Combine(SomeMod, "vfx", "ve0001.avfx"), Number = 1 }),
            Game(ImcOf(Body.Part, [(1, 1, 0), (1, 1, 0)])))).Files;
        Require(own.Count == 1 && !SourceLinks.LinksOutside(own.Values.Single(), SomeMod), "set-up effect: the mod's own effect file stays the mod's");
    }

    private static void HeldAndUnplaced()
    {
        var game = Game(ImcOf(Body.Part, [Plain, Plain, Plain]));
        var library = Disk();
        library.Files[Texture] = Path.Combine(Sources, "glow_t.atex");
        var request = Request(Item(Top, library), game);

        // A problem with the effect (a file that is gone) holds its files back, and the item's metadata with them.
        const string why = "glow.avfx not found.";
        var held = Compile(request, held: new Dictionary<Target, string> { [new Target(TargetKind.Effect, Top.Key)] = why });
        Require(held.Files.Count == 0 && held.HeldPaths.SetEquals([Body.EffectPath(1), Texture]) && held.Held.SequenceEqual([why]),
            $"set-up effect: a held effect makes no recipe ({string.Join(", ", held.HeldPaths)})");
        Require(LiveReconciler.Plan(Compile(Request(Item(Top), game)), held, NoneBefore, NoneApplied, NoneShared).IsEmpty,
            "set-up effect: and writes no row while it is held");

        // In an option: the file and the rows go where the item goes.
        var red = new OptionRef("g", "red");
        var inOption = Item(Top, Disk());
        inOption.Meta.Option = "made-up-place";
        var placed = Compile(Request(inOption, game), place => place == "made-up-place" ? red : place == PackPlace.Default ? OptionRef.Default : null);
        Require(placed.Files.Keys.SequenceEqual([WriteConflict.KeyFor(red, Body.EffectPath(1))]) && placed.Manipulations.Count == 3 && placed.Manipulations.All(m => m.Option == red),
            "set-up effect: an item in an option has its effect and rows there");
        var unplaced = Compile(Request(inOption, game));
        Require(unplaced.Files.Count == 0 && unplaced.Manipulations.Count == 0 && unplaced.Unplaced.Contains(Body.EffectPath(1))
                && unplaced.Unplaced.Any(path => path.StartsWith("meta:", StringComparison.Ordinal)),
            "set-up effect: an option the mod doesn't have yet keeps both back");
    }

    /// <summary>
    /// Two items of one set and slot in one place: rows that differ (an effect beside materials) are an error on the later
    /// item, since Penumbra keeps the first; rows that agree, or that go into different places, are fine.
    /// </summary>
    private static void ItemsOfOneModelInOnePlace()
    {
        var game = Game(ImcOf(Body.Part, [Plain, Plain, Plain]));
        var top = Item(Top, Disk());
        var dyed = Item(DyedTop);
        var glowing = Request(top, game, materials: true).ImcRows;
        List<PortIssue> Check(IReadOnlyList<ModImcOverride> rows, string? place = null)
        {
            var writtenBy = new Dictionary<string, (PortItem Item, JObject Row)>(StringComparer.Ordinal);
            var issues = new List<PortIssue>();
            PortValidator.ValidateImcAcrossItems(top, PackPlace.Default, glowing, writtenBy, issues);
            PortValidator.ValidateImcAcrossItems(dyed, place ?? PackPlace.Default, rows, writtenBy, issues);
            return issues;
        }

        var plain = Request(dyed, game, materials: true).ImcRows;
        var differ = Check(plain);
        Require(differ is [{ Severity: Severity.Error } issue] && issue.Target == new Target(TargetKind.Item, DyedTop.Key)
                && issue.Message.Contains(Path.GetFileName(TopModel), StringComparison.Ordinal),
            $"set-up effect: two items of one model writing different rows in one place is an error on the later one ({string.Join("; ", differ.Select(i => i.Message))})");
        Require(Check(Request(Item(DyedTop, Disk()), game, materials: true).ImcRows).Count == 0, "set-up effect: two items writing the same rows is fine");
        Require(Check(plain, "made-up-place").Count == 0, "set-up effect: rows in different places are fine");
    }

    // ── The session and the nodes ────────────────────────────────────────────

    private static PortSession Session(Func<PortItem, ItemEffectTarget, ItemEffectRows?> rows)
        => new(null!, new DraftStore(new StudioSettings(), () => { })) { EffectRows = rows };

    private static void TheSessionSetsAndRemoves(string root)
    {
        var plain = ImcOf(Body.Part, [Plain, Plain]);
        var rows = Game(plain);
        int stamp = 0;
        var session = Session((item, target) => rows(item, target));
        session.EffectRowsStamp = () => stamp;
        var top = Item(Top);
        var bottoms = Item(Bottoms);
        var hair = Item(new FeatureSubject(SubjectKind.Hair, HyurM, 5));
        session.Items.AddRange([top, bottoms, hair]);

        Require(!top.HasWork && top.Meta.IsEmpty && session.EffectNumber(top) == null, "set-up effect: an item starts without one");
        Require(session.SetEffect(top, Disk()) && top.HasWork && !top.ReplacesFiles && !top.Meta.IsEmpty,
            "set-up effect: an effect alone is a set-up, of an item that replaces no file");
        Require(!session.SetEffect(hair, Disk()) && hair.Meta.Effect == null, "set-up effect: anything but gear takes none");
        Require(session.SetEffect(bottoms, Disk("spark.avfx")) && session.EffectNumber(top)?.Number == 1 && session.EffectNumber(bottoms)?.Number == 2,
            "set-up effect: the session numbers its items' effects across the set");
        Require(session.EffectNumber(Item(Bottoms, Disk()))?.Number == 1, "set-up effect: what the mod has of an item, as read, is numbered on its own");

        // The open mod's rows change without an edit here: the numbers follow.
        rows = Game(ImcOf(Body.Part, [Plain, Plain], (0, 1)));
        Require(session.EffectNumber(top)?.Number == 1, "set-up effect: the numbers are kept while nothing changed");
        stamp++;
        Require(session.EffectNumber(top)?.Number == 2 && session.EffectNumber(bottoms)?.Number == 3, "set-up effect: and worked out again when the mod's rows change");
        rows = Game(plain);
        stamp++;

        // A place that takes no effect: nothing is set, and the user is told why.
        var before = top.Meta.Effect;
        session.EffectProblem = (item, _) => item.Key == Top.Key ? "made-up reason" : null;
        Require(!session.SetEffect(top, Disk("other.avfx")) && ReferenceEquals(top.Meta.Effect, before) && session.LiveStatus is { Text: "made-up reason", Severity: Severity.Warning }
                && session.EffectRefusal(top) != null && session.EffectRefusal(bottoms) == null && session.EffectRefusal(hair) == null,
            "set-up effect: a place that can't take one refuses it with its reason");

        // What the validator says of an effect: a refusal is a warning, a file that is gone an error (it holds the effect back).
        var issues = new List<PortIssue>();
        PortValidator.ValidateEffect(session, top, issues);
        var effectTarget = new Target(TargetKind.Effect, Top.Key);
        Require(issues.Count == 2 && issues.All(issue => issue.Target == effectTarget) && issues.Count(issue => issue.Severity == Severity.Warning) == 1
                && issues.Count(issue => issue.Severity == Severity.Error) == 1,
            $"set-up effect: a refused effect warns and a missing file is an error ({string.Join("; ", issues.Select(issue => $"{issue.Severity}: {issue.Message}"))})");
        session.EffectProblem = null;
        var onDisk = Path.Combine(root, "real.avfx");
        File.WriteAllBytes(onDisk, [1, 2, 3]);
        session.SetEffect(top, new ItemEffectSetup { File = onDisk });
        issues.Clear();
        PortValidator.ValidateEffect(session, top, issues);
        PortValidator.ValidateEffect(session, hair, issues);
        Require(issues.Count == 0, "set-up effect: an effect whose file is there has nothing to say");

        var library = Disk();
        library.Files[Texture] = "one";
        var clone = new ItemMeta { Effect = library }.Clone();
        clone.Effect!.Files[Texture] = "two";
        clone.Effect.Number = 5;
        Require(!ReferenceEquals(clone.Effect, library) && library.Files[Texture] == "one" && library.Number == 0 && clone.Effect.File == library.File,
            "set-up effect: a copied set-up has an effect of its own");

        session.RemoveEffect(top);
        Require(top.Meta.Effect == null && !top.HasWork && session.EffectNumber(top) == null && session.EffectNumber(bottoms)?.Number == 1,
            "set-up effect: Remove effect takes it out, and the set's other slot gets the free number");
    }

    private static void NodesOfTheSetUp()
    {
        var session = Session(Game(ImcOf(Body.Part, [Plain, Plain])));
        var top = Item(Top);
        top.Models.Add(new RaceModelEntry { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = Path.Combine(Sources, "top.mdl") });
        var hair = Item(new FeatureSubject(SubjectKind.Hair, HyurM, 5));
        hair.Models.Add(new RaceModelEntry { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = Path.Combine(Sources, "hair.mdl") });
        session.Items.AddRange([top, hair]);
        var source = new SetupSource
        {
            ModelFacts   = _ => new ModelFileFacts { Materials = ["/mt_c0101e6000_top_a.mtrl"] },
            MaterialRace = (_, race) => race,
        };
        const SetupAction S = SetupAction.Separator;
        var whole = new Target(TargetKind.Item, Top.Key);

        // Gear without an effect: a node that adds one, on the model's Effect socket.
        var bare = SetupSceneBuilder.ForItem(top, session, source);
        var add = bare.Find(SetupSceneBuilder.AddEffectId);
        Require(add is { Kind: NodeKind.Add, Origin: NodeOrigin.Add } && add.Tag is SetupPart { Kind: SetupPartKind.AddEffect } tagged && tagged.Item == Top.Key
                && add.Column == FileSceneBuilder.ColumnOf(NodeKind.Effect) && bare.Find(SetupSceneBuilder.EffectId) == null,
            "set-up effect: gear without an effect has a node that adds one, in the effects' column");
        Require(!bare.Tops.Contains(SetupSceneBuilder.AddEffectId)
                && bare.Find("model0")?.Sockets.Any(socket => socket.To.SequenceEqual([SetupSceneBuilder.AddEffectId])) == true,
            "set-up effect: it hangs off the model's Effect socket");
        Require(add != null && SetupActions.For(add, bare, session).Select(entry => entry.Action).SequenceEqual([SetupAction.AddEffect])
                && SetupSceneBuilder.SelectionFor(top, bare, add, -1, session) == whole && SetupActions.GamePath(add, -1, session, source).Length == 0,
            "set-up effect: its menu adds an effect, and a click leaves the item selected");
        var hairScene = SetupSceneBuilder.ForItem(hair, session, source);
        Require(hairScene.Find(SetupSceneBuilder.AddEffectId) == null && hairScene.Find(SetupSceneBuilder.EffectId) == null,
            "set-up effect: anything but gear has no effect node");
        Require(SetupSceneBuilder.ForPlace(PackPlace.Default, session, source).Cards.All(card => card.Kind != NodeKind.Add),
            "set-up effect: the options have no node that adds one");

        // The effect set up here: a node of the item's own, before whatever the mod has there.
        session.SetEffect(top, new ItemEffectSetup { File = Path.Combine(Sources, "glow.avfx"), Label = "Glow" });
        var scene = SetupSceneBuilder.ForItem(top, session, source with { EffectOf = _ => new SetupEffect("vfx/test/eff/own.avfx") });
        var node = scene.Find(SetupSceneBuilder.EffectId);
        var effect = new Target(TargetKind.Effect, Top.Key);
        Require(node is { Kind: NodeKind.Effect, Origin: NodeOrigin.Here } && node.Title == top.Meta.Effect!.DisplayName && node.Tag is Target tag && tag == effect
                && scene.Find(SetupSceneBuilder.AddEffectId) == null && !scene.Tops.Contains(SetupSceneBuilder.EffectId),
            "set-up effect: the effect set up here is a node of the item's own, named for it");
        Require(node != null && SetupSceneBuilder.Find(scene, effect) == SetupSceneBuilder.EffectId && SetupSceneBuilder.IdOf(effect) == SetupSceneBuilder.EffectId
                && SetupSceneBuilder.SelectionFor(top, scene, node, -1, session) == effect,
            "set-up effect: it is found and selected as the item's effect");
        Require(node != null && SetupActions.For(node, scene, session).Select(entry => entry.Action).SequenceEqual(
                [SetupAction.CopyGamePath, S, SetupAction.ChooseEffect, SetupAction.EditItemEffect, S, SetupAction.RemoveEffect])
                && SetupActions.For(node, scene, session).Single(entry => entry.Action == SetupAction.RemoveEffect).Danger,
            "set-up effect: its menu copies its path, chooses another, opens the effect editor and removes it");
        Require(node != null && SetupActions.GamePath(node, -1, session, source) == Body.EffectPath(1), "set-up effect: its game path is where it is written");

        var place = SetupSceneBuilder.ForPlace(PackPlace.Default, session, source);
        var placed = place.Find(SetupSceneBuilder.InPack(Top.Key, SetupSceneBuilder.EffectId));
        Require(placed is { Kind: NodeKind.Effect } && placed.Tag is Target inPlace && inPlace == effect
                && SetupActions.For(placed, place, session).Select(entry => entry.Action).Contains(SetupAction.OpenInItem),
            "set-up effect: the options show it where the item goes, and open it in its item");

        // An effect alone, on an item with no model yet: still a node of its own.
        var bottoms = Item(Bottoms, Disk());
        session.Items.Add(bottoms);
        var alone = SetupSceneBuilder.ForItem(bottoms, session, source);
        Require(alone.Find(SetupSceneBuilder.EffectId) is { Kind: NodeKind.Effect } && alone.Tops.Contains(SetupSceneBuilder.EffectId),
            "set-up effect: an item with only an effect shows it");
    }

    // ── An open mod ──────────────────────────────────────────────────────────

    private static void AnOpenModsEffect(string root)
    {
        foreach (var (subject, target, model, name) in new[] { (Top, Body, TopModel, "top"), (Ring, Finger, RingModel, "ring") })
        {
            // The game's rows: two material folders, a sound on the body. Other slots of the set use effects 1 and 2 already.
            byte sound = (byte)(target.HasSound ? 2 : 0);
            var gameImc = ImcOf(target.Part, [(1, 0, sound), (1, 0, sound), (2, 0, sound), (1, 0, sound)], (0, 1), (2, 2));
            var game = Game(gameImc, gameImc);
            var gameRows = ItemEffectRows.From(target, gameImc, [])!;

            // What the effect window saved into the mod: the file under number 3, a row per variant.
            // The mod holds the rows of variants 0 to 2; variant 3 stays the game's.
            var saved = ItemEffectPlan.Write(gameRows, new ItemEffectChange([1, 2, 3], false, new Dictionary<string, byte[]>(), null));
            var mod = new ModItemReaderScenarios.TestMod(root, $"effect-{name}")
                .File(model, ModCheckFixtures.Mdl([$"/mt_c0101{(target.IsAccessory ? 'a' : 'e')}{target.Set:D4}_made_up_a.mtrl"]))
                .File(target.EffectPath(3), [1, 2, 3]);
            mod.Defaults["Manipulations"] = new JArray(ItemEffectModWrite.Manipulations(saved).Take(3));
            var vanilla = new FakeVanillaFiles().Add(target.ImcPath, gameImc);
            (ModItems Read, PenumbraModMeta Meta) Open()
            {
                var opened = mod.Open(vanilla: vanilla, catalog: new Catalog());
                return (opened.Items, opened.Meta);
            }
            PortItem? ItemOf(ModItems items) => items.Items.SingleOrDefault(i => i.Key == subject.Key);

            var (read, meta) = Open();
            var item = ItemOf(read);
            var effectFile = Path.GetFullPath(Path.Combine(mod.Folder, target.EffectPath(3)));
            Require(saved.VfxId == 3 && item?.Meta.Effect is { Number: 3, GamePath: "" } effect && Path.GetFullPath(effect.File) == effectFile && item.Materials.Count == 0,
                $"set-up effect: {name}: the number read is the one the mod's rows name, with the mod's file ({item?.Meta.Effect?.Number}, {item?.Meta.Effect?.File})");
            if (item == null)
                continue;

            // The rows the item's place gives it: the game's under the mod's, as the mod window reads them.
            Func<PortItem, ItemEffectTarget, ItemEffectRows?> place = (_, t) => ItemEffectRows.From(t, gameImc, ItemEffectModWrite.Overrides(meta, OptionRef.Default));
            LiveCompile CompileOf(PortItem of, ulong? eqp = null) => Compile(Request(of, place, eqp: eqp, game: game), read.Ids.OptionOf);

            var holds = (read.ManipulationsByItem.GetValueOrDefault(item.Key) ?? []).Select(h => ModMetaMerger.ManipulationKey(h.Option, h.Identity)).ToHashSet();
            var state = new LiveMetaState { Holds = holds };
            var baseline = CompileOf(item);
            var inMod = meta.Manipulations(OptionRef.Default).ToDictionary(PenumbraModMeta.IdentityOf);
            string KeyOf(LiveManipulation m) => ModMetaMerger.ManipulationKey(m.Option, m.Identity);
            Require(holds.Count == 3 && baseline.Manipulations.Count == 4 && baseline.Manipulations.Count(m => holds.Contains(KeyOf(m))) == 3
                    && baseline.Manipulations.All(m => inMod.TryGetValue(m.Identity, out var has) ? JToken.DeepEquals(has, m.Json) : (int?)m.Json["Manipulation"]?["Entry"]?["VfxId"] == 0),
                $"set-up effect: {name}: the read item compiles to the rows the mod holds, field for field, and the game's own for the variant it leaves alone ({holds.Count} held, {baseline.Manipulations.Count} rows)");
            var fileKey = WriteConflict.KeyFor(OptionRef.Default, target.EffectPath(3));
            Require(baseline.Files.GetValueOrDefault(fileKey) is { } own && Path.GetFullPath(own.SourcePath) == effectFile && !SourceLinks.LinksOutside(own, mod.Folder),
                $"set-up effect: {name}: and to the mod's own effect file");
            Require(LiveReconciler.Plan(baseline, CompileOf(ItemOf(Open().Read)!), NoneBefore, NoneApplied, NoneShared, state).IsEmpty,
                $"set-up effect: {name}: an item as read writes nothing");

            // Another effect: the number stays, so only the file changes.
            var edited = ItemOf(Open().Read)!;
            var session = Session(place);
            session.Items.Add(edited);
            Require(session.SetEffect(edited, new ItemEffectSetup { File = Path.Combine(Sources, "spark.avfx") }) && edited.Meta.Effect is { Number: 3 }
                    && session.EffectNumber(edited) is { Number: 3, Fixed: true, Problem: null },
                $"set-up effect: {name}: another effect keeps the number the mod's rows name");
            var newFile = LiveReconciler.Plan(baseline, CompileOf(edited), NoneBefore, NoneApplied, NoneShared, state);
            Require(newFile.Set.Count == 1 && newFile.Set[0] is { Removes: false } set && set.GamePath == target.EffectPath(3) && set.SourcePath == edited.Meta.Effect!.File
                    && newFile.Write.Count == 0 && newFile.Unwrite.Count == 0 && newFile.Clear.Count == 0,
                $"set-up effect: {name}: a new effect file plans one file at that number's path and no row write ({newFile.Set.Count} files, {newFile.Write.Count} rows)");

            // An EQP edit: that entry alone.
            var eqpEdit = LiveReconciler.Plan(baseline, CompileOf(ItemOf(Open().Read)!, eqp: 0x3F), NoneBefore, NoneApplied, NoneShared, state);
            Require(eqpEdit.Write.Count == 1 && eqpEdit.Write[0] is { Removes: false } entry && (string?)entry.Json["Type"] == "Eqp" && eqpEdit.Set.Count == 0,
                $"set-up effect: {name}: an EQP edit plans no IMC write ({string.Join(", ", eqpEdit.Write.Select(m => m.Identity))})");

            // Remove effect: the rows the mod holds and the file, nothing else.
            var removed = ItemOf(Open().Read)!;
            removed.Meta.Effect = null;
            var gone = LiveReconciler.Plan(baseline, CompileOf(removed), NoneBefore, NoneApplied, NoneShared, state);
            Require(gone.Write.Count == 3 && gone.Write.All(m => m.Removes) && gone.Write.Select(KeyOf).ToHashSet().SetEquals(holds),
                $"set-up effect: {name}: Remove effect takes out the rows the mod holds, and not the game's own ({string.Join(", ", gone.Write.Select(m => m.Identity))})");
            Require(gone.Set.Count == 1 && gone.Set[0] is { Removes: true } file && file.GamePath == target.EffectPath(3) && gone.Clear.Count == 0 && gone.Unwrite.Count == 0,
                $"set-up effect: {name}: and the effect's file; the model stays ({string.Join(", ", gone.Set.Select(s => s.GamePath))})");
            Require(LiveReconciler.Plan(baseline, CompileOf(removed), NoneBefore, NoneApplied, NoneShared).Write.Count == 0,
                $"set-up effect: {name}: a row the mod doesn't hold is never taken out");
        }
    }

    private static void GameOnlyAndSharedEffects(string root)
    {
        // The game gives the top effect 1; the mod has only the model.
        var gameImc = ImcOf(Body.Part, [(1, 1, 0), (1, 1, 0)]);
        var vanilla = new FakeVanillaFiles().Add(Body.ImcPath, gameImc).Add(Body.EffectPath(1), [4, 5, 6]);
        byte[] Model() => ModCheckFixtures.Mdl(["/mt_c0101e6000_made_up_a.mtrl"]);
        JObject Row(ItemEffectTarget target, byte variant, byte vfx, byte sound = 0)
            => JObject.Parse(ImcManipulation.Gear(target.Set, variant, target.IsAccessory, target.EquipSlot, 1, 0, 0x3FF, sound, vfx, 0).Json());

        var plain = new ModItemReaderScenarios.TestMod(root, "effect-game-only").File(TopModel, Model());
        var top = plain.Read(vanilla: vanilla).Items.SingleOrDefault();
        Require(top != null && top.Meta.Effect == null && top.Meta.IsEmpty, "set-up effect: an item whose effect is only the game's keeps an empty set-up");

        // Rows of the mod's that name the game's own number (a sound edit), with no effect file of the mod's.
        var rows = new ModItemReaderScenarios.TestMod(root, "effect-rows-only").File(TopModel, Model());
        rows.Defaults["Manipulations"] = new JArray(Row(Body, 0, 1, 2), Row(Body, 1, 1, 2));
        var sounded = rows.Read(vanilla: vanilla);
        Require(sounded.Items.SingleOrDefault() is { Meta.Effect: null } holder && sounded.ManipulationsByItem.GetValueOrDefault(holder.Key)?.Count == 2,
            "set-up effect: rows that name the game's effect with no file of the mod's are held, and no set-up effect");

        // A file under a number no row of the mod's names.
        var stray = new ModItemReaderScenarios.TestMod(root, "effect-file-only").File(TopModel, Model()).File(Body.EffectPath(4), [1]);
        Require(stray.Read(vanilla: vanilla).Items.SingleOrDefault() is { Meta.Effect: null }, "set-up effect: an effect file no row of the mod's names is none either");

        // Two slots of a set whose rows name one effect file: the set has one effect folder.
        var both = new ModItemReaderScenarios.TestMod(root, "effect-shared")
            .File(TopModel, Model())
            .File(LegsModel, Model())
            .File(Body.EffectPath(3), [1, 2, 3]);
        both.Defaults["Manipulations"] = new JArray(Row(Body, 0, 3), Row(Body, 1, 3), Row(Legs, 0, 3), Row(Legs, 1, 3));
        var items = both.Read(vanilla: vanilla).Items;
        Require(items.Count == 2 && items.Count(i => i.Meta.Effect is { Number: 3 }) == 1,
            $"set-up effect: two slots of a set naming one effect file: one item holds it ({items.Count(i => i.Meta.Effect != null)} of {items.Count})");

        // In an option: the effect is read where the item is.
        var optioned = new ModItemReaderScenarios.TestMod(root, "effect-option");
        var group = optioned.Group("Look", "Single", "Glowing", "Plain");
        var glowing = ModItemReaderScenarios.TestMod.Option(group, 0);
        optioned.File(TopModel, Model(), glowing).File(Body.EffectPath(3), [1, 2, 3], glowing);
        glowing["Manipulations"] = new JArray(Row(Body, 0, 3), Row(Body, 1, 3));
        var inOption = optioned.Read(vanilla: vanilla).Items.SingleOrDefault();
        Require(inOption?.Meta is { Effect.Number: 3, Option: not null }, $"set-up effect: an item in an option has its effect read there ({inOption?.Meta.Effect?.Number})");
    }

    /// <summary>
    /// What an open mod's IMC groups say to an effect in an item's set-up: the item's part toggle group at the id a
    /// build gives it is no reason to refuse one (a set-up rewrites it with the rows); any other IMC group on the item is.
    /// </summary>
    private static void ThePartToggleGroupMadeHere(string root)
    {
        var id = PartToggleGroups.IdFor(EquipSlot.Body, 6000);
        string made = id.ToString();
        byte[] Model() => ModCheckFixtures.Mdl(["/mt_c0101e6000_made_up_a.mtrl"]);

        // As Penumbra may have written the id back: in another case.
        var mod = new ModItemReaderScenarios.TestMod(root, "effect-parts-made-here").File(TopModel, Model());
        mod.ImcGroup("Top Parts", 6000, "Body", 1, 2)["Id"] = made.ToUpperInvariant();
        var (items, _, meta) = mod.Open(catalog: new Catalog());
        Require(items.PartToggles.GetValueOrDefault(Top.Key) is { } own && Guid.TryParse(own, out var read) && read == id,
            $"set-up effect: a part toggle group at the id a build gives it reads as the item's ({items.PartToggles.GetValueOrDefault(Top.Key)})");
        Require(ItemEffectModWrite.Problem(meta, OptionRef.Default, Body, made) == null,
            "set-up effect: the item's part toggle group made here is no reason to refuse an effect");
        Require(ItemEffectModWrite.Problem(meta, OptionRef.Default, Body)?.Contains("Top Parts", StringComparison.Ordinal) == true
                && ItemEffectModWrite.Problem(meta, OptionRef.Default, Body, PartToggleGroups.IdFor(EquipSlot.Legs, 6000).ToString())?.Contains("Top Parts", StringComparison.Ordinal) == true,
            "set-up effect: without that id, or with another item's, the group refuses it by name");
        Require(ItemEffectModWrite.Problem(meta, OptionRef.Default, Legs) == null, "set-up effect: a group on another slot of the set refuses nothing");

        // A group of the mod's own on the item, alone or beside the one made here.
        var theirs = new ModItemReaderScenarios.TestMod(root, "effect-parts-own").File(TopModel, Model());
        theirs.ImcGroup("Parts", 6000, "Body", 1, 2);
        Require(ItemEffectModWrite.Problem(theirs.Open(catalog: new Catalog()).Meta, OptionRef.Default, Body, made)?.Contains("Parts", StringComparison.Ordinal) == true,
            "set-up effect: a part toggle group of the mod's own refuses it");
        mod.ImcGroup("Mixed", 6000, "Body", 3);
        Require(ItemEffectModWrite.Problem(mod.Open(catalog: new Catalog()).Meta, OptionRef.Default, Body, made)?.Contains("Mixed", StringComparison.Ordinal) == true,
            "set-up effect: and so does another IMC group on the item beside the one made here");
    }

    /// <summary>
    /// A top with an effect and no model file of the mod's: added in a mod window (its models listed as the game's),
    /// and as a build writes it (no record of the item). Either reads back as the top with its effect and its rows.
    /// </summary>
    private static void AnEffectWithoutAModel(string root)
    {
        var gameImc = ImcOf(Body.Part, [Plain, Plain]);
        var vanilla = new FakeVanillaFiles().Add(Body.ImcPath, gameImc).Add(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_made_up_a.mtrl"]));
        JObject Row(byte variant) => JObject.Parse(ImcManipulation.Gear(Body.Set, variant, false, Body.EquipSlot, 1, 0, 0x3FF, 0, 1, 0).Json());
        var mod = new ModItemReaderScenarios.TestMod(root, "effect-no-model").File(Body.EffectPath(1), [1, 2, 3]);
        mod.Defaults["Manipulations"] = new JArray(Row(0), Row(1));

        foreach (var (added, how) in new[]
                 {
                     (new List<AddedItem> { new() { Key = Top.Key, Name = "Top", Models = [TopModel] } }, "added in a mod window"),
                     (new List<AddedItem>(), "made by a build"),
                 })
        {
            var read = mod.Read(added, vanilla, new Catalog());
            var top = read.Items.SingleOrDefault(i => i.Key == Top.Key);
            Require(top?.Meta.Effect is { Number: 1 } effect && Path.GetFullPath(effect.File) == Path.GetFullPath(Path.Combine(mod.Folder, Body.EffectPath(1))),
                $"set-up effect: an effect without a model, {how}: read back as the item's effect ({string.Join(", ", read.Items.Select(i => i.Subject.DisplayName))}; {top?.Meta.Effect?.Number})");
            Require(top != null && read.ManipulationsByItem.GetValueOrDefault(top.Key)?.Count == 2,
                $"set-up effect: an effect without a model, {how}: the item holds its rows ({(top == null ? 0 : read.ManipulationsByItem.GetValueOrDefault(top.Key)?.Count)})");
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static GearSubject Gear(uint key, string name, ushort model, EquipSlot slot)
        => new(new GameDataService.GameItem { RowId = key, Name = name, ModelId = model, Slot = slot });

    private static PortItem Item(PortSubject subject, ItemEffectSetup? effect = null)
    {
        var item = new PortItem(subject);
        item.Meta.Effect = effect;
        return item;
    }

    /// <summary>An effect file of the user's own; <paramref name="number"/> as the reader gives one a mod's rows name.</summary>
    private static ItemEffectSetup Disk(string name = "glow.avfx", byte number = 0) => new() { File = Path.Combine(Sources, name), Number = number };

    /// <summary>
    /// A set's IMC file: <paramref name="rows"/> for one part (variant 0 first); every other part reads folder 1 and
    /// shows no effect, but for the parts given an effect id in <paramref name="others"/>.
    /// </summary>
    private static byte[] ImcOf(int part, (byte Material, byte Vfx, byte Sound)[] rows, params (int Part, byte Vfx)[] others)
        => ItemEffectScenarios.Imc(rows.Select(row => Enumerable.Range(0, 5)
            .Select(p => p == part ? row : ((byte)1, others.Where(o => o.Part == p).Select(o => o.Vfx).FirstOrDefault(), (byte)0)).ToArray()).ToArray());

    /// <summary>The game's rows of an item, from the equipment set's or the accessory set's IMC file; null without one.</summary>
    private static Func<PortItem, ItemEffectTarget, ItemEffectRows?> Game(byte[]? equipment, byte[]? accessory = null)
        => (_, target) => (target.IsAccessory ? accessory : equipment) is { } imc ? ItemEffectRows.From(target, imc, []) : null;

    private static SetupEffectNumber Number(PortItem item, Func<PortItem, ItemEffectTarget, ItemEffectRows?> rows)
        => SetupEffectPlan.Numbers([item], rows)[item.Key];

    /// <summary>The game's variants pointed at v0001, as <c>GameDataService.GetImcOverridesForcingV1</c> reads them.</summary>
    private static List<ModImcOverride> Forced(ItemEffectRows rows, EquipSlot slot)
        => rows.Rows.Where(row => row.Variant != 0).Select(row => new ModImcOverride
        {
            Slot = slot, SetId = rows.Target.Set, Variant = row.Variant, DecalId = row.Entry.DecalId, VfxId = row.Entry.VfxId,
            MaterialAnimationId = row.Entry.MaterialAnimationId, AttributeMask = row.Entry.AttributeMask, SoundId = row.Entry.SoundId,
        }).ToList();

    /// <summary>
    /// A gear item's request as <c>PortSession.ItemRequest</c> makes it, as far as its effect, rows, models and
    /// metadata go. <paramref name="rows"/> are the rows the item's place gives it; <paramref name="game"/> the
    /// game's, where an open mod's differ.
    /// </summary>
    private static ItemBuildRequest Request(PortItem item, Func<PortItem, ItemEffectTarget, ItemEffectRows?> rows, bool materials = false,
        IReadOnlyCollection<string>? parts = null, ulong? eqp = null, Func<PortItem, ItemEffectTarget, ItemEffectRows?>? game = null)
    {
        var gear = (GearSubject)item.Subject;
        var target = SetupEffectPlan.TargetOf(gear)!;
        var imc = (game ?? rows)(item, target) is { } gameRows ? Forced(gameRows, gear.Item.Slot) : null;
        // In an open mod, rows written for materials keep the mod's own fields.
        if (game != null && materials && imc != null && rows(item, target) is { } placeRows)
            imc = SetupEffectPlan.KeepPlace(imc, placeRows);
        ItemEffectBuild? effect = null;
        if (item.Meta.Effect is { } setup && SetupEffectPlan.Numbers([item], rows).GetValueOrDefault(item.Key) is { } number)
            (effect, imc) = SetupEffectPlan.Build(setup, number, gear.Item.Slot, materials, imc);

        var place = item.Meta.Option ?? PackPlace.Default;
        var models = item.Models.Select(model => model.Clone()).ToList();
        foreach (var model in models)
            model.Option ??= place;
        return new ItemBuildRequest
        {
            Option             = place,
            Subject            = item.Subject,
            Models             = models,
            Materials          = materials ? [new MaterialSetup { Name = "mt_c0101e6000_top_a", Option = place }] : [],
            ModelMaterialSlots = [],
            NativeRaces        = new HashSet<RaceGender> { HyurM },
            ImcOverrides       = imc,
            Effect             = effect,
            EqpOverride        = eqp is { } entry ? new ModEqpOverride { Slot = gear.Item.Slot, SetId = gear.Item.ModelId, Entry = entry } : null,
            PartAttributes     = parts ?? [],
        };
    }

    private static LiveCompile Compile(ItemBuildRequest request, Func<string?, OptionRef?>? optionOf = null, IReadOnlyDictionary<Target, string>? held = null)
        => LiveCompiler.Compile(request, new LiveCompileInputs
        {
            OptionOf   = optionOf ?? (place => place == PackPlace.Default ? OptionRef.Default : null),
            PresetPath = _ => null,
            Held       = held ?? new Dictionary<Target, string>(),
        });

    private static List<JObject> Jsons(IReadOnlyList<ModImcOverride> rows) => ModMetaWriter.ManipulationJsons([], rows, [], []).Select(JObject.Parse).ToList();

    /// <summary>Two sets of manipulations hold the same entries: one per identity, each equal.</summary>
    private static bool SameEntries(IEnumerable<JObject> made, IEnumerable<JObject> expected)
    {
        var a = made.ToDictionary(PenumbraModMeta.IdentityOf);
        var b = expected.ToDictionary(PenumbraModMeta.IdentityOf);
        return a.Count == b.Count && a.All(entry => b.TryGetValue(entry.Key, out var other) && JToken.DeepEquals(entry.Value, other));
    }

    /// <summary>The game's items as far as these scenarios need them: the top and the ring.</summary>
    private sealed class Catalog : IItemCatalog
    {
        public bool Ready => true;

        public GameDataService.GameItem? Gear(EquipSlot slot, ushort setId)
            => new[] { Top.Item, Ring.Item }.FirstOrDefault(item => item.Slot == slot && item.ModelId == setId);

        public WeaponModel? Weapon(ushort id, ushort body) => null;

        public CreatureModel? Creature(GameModelKind kind, ushort id, ushort body, EquipSlot? part) => null;

        public AnimationTarget? AnimationFor(string timelineKey) => null;

        public PortSubject? Subject(uint key) => key == Top.Key ? Top : key == Ring.Key ? Ring : null;
    }
}
