using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Combining and IMC groups made and changed in a mod window: a combining group keeps one set of files per combination
/// of its options, whichever option is added, moved or taken out, and an IMC group stays one Penumbra reads.
/// </summary>
internal static class GroupChoiceScenarios
{
    private const string Tex = "chara/equipment/e6000/texture/v01_c0201e6000_top_d.tex";

    public static void Run()
    {
        CombinationsFollowTheirOptions();
        ImcGroupsSwitchParts();
        ImcGroupsTakeTheItemsLook();
    }

    /// <summary>A mod's IMC group can take over the material folder and effect the mod's default files give its item.</summary>
    private static void ImcGroupsTakeTheItemsLook()
    {
        var meta = Empty();
        var imc = MetaEntryForm.New(MetaType.Imc);
        MetaEntryForm.SetItem(imc, 6000, 1);
        var group = meta.AddImcGroup("Parts", imc);
        void Row(int variant, long vfx)
        {
            var row = (Newtonsoft.Json.Linq.JObject)imc.DeepClone();
            row["Manipulation"]!["Variant"] = variant;
            row["Manipulation"]!["Entry"]!["VfxId"] = vfx;
            meta.UpsertManipulation(OptionRef.Default, row);
        }
        var plain = new ImcEntry(1, 0, 0x3FF, 0, 0, 0);
        IReadOnlyList<ImcEntry> Game(Newtonsoft.Json.Linq.JObject _) => [plain, plain];
        Require(ImcGroupLook.InMod(meta, group, Game) == null, "item look: nothing to take without rows for the item");
        Row(1, 0);
        Row(2, 0);
        Require(ImcGroupLook.InMod(meta, group, Game) == null, "item look: nor with rows that say what the game does");
        Require(ImcGroupLook.InMod(meta, group, _ => [plain, plain with { MaterialId = 2 }]) != null, "item look: but one variant with another folder in the game is enough");
        Row(1, 7);
        Row(2, 7);
        Require(ImcGroupLook.InMod(meta, group, _ => [plain, plain, plain]) == null, "item look: nor with rows for some of its variants");
        Row(2, 8);
        Require(ImcGroupLook.InMod(meta, group, Game) == null, "item look: nor with rows that differ");
        Row(2, 7);
        Require(ImcGroupLook.InMod(meta, group, Game) is { } look && (int)look["Manipulation"]!["Entry"]!["VfxId"]! == 7 && meta.SetImcOf(group, look) && ImcGroupLook.InMod(meta, group, Game) != null
                && meta.SetImcFlag(group, "OnlyAttributes", false) && ImcGroupLook.InMod(meta, group, Game) == null, "item look: rows that agree are taken once, with Parts only off");
        meta.SetImcFlag(group, "AllVariants", false);
        Row(2, 9);
        Require(ImcGroupLook.InMod(meta, group, Game) == null, "item look: a group for one variant follows that one only");
        Row(1, 9);
        Require(ImcGroupLook.InMod(meta, group, Game) != null, "item look: and is offered it again once it changed");
    }

    private static PenumbraModMeta Empty() => PenumbraModMeta.Parse("""{ "FileVersion": 4, "Name": "Choice Mod", "Groups": [] }""");

    private static string FileOf(PenumbraModMeta meta, string group, int container)
        => meta.TryGetFile(new OptionRef(group, $"c#{container}"), Tex, out var rel) ? rel : "-";

    private static string Files(PenumbraModMeta meta, string group)
        => string.Join(" ", Enumerable.Range(0, meta.FindGroupView(group)!.FileSets.Count).Select(c => FileOf(meta, group, c)));

    private static void CombinationsFollowTheirOptions()
    {
        var meta = Empty();
        var group = meta.AddGroup("Layers", ModGroupType.Combining);
        Require(meta.FindGroupView(group) is { Type: ModGroupType.Combining, Options.Count: 0, FileSets.Count: 1 }, "combining group: a new one has the combination of none");

        Require(meta.AddChoice(group, "Belt") && meta.AddChoice(group, "Cape"), "combining group: options are added");
        var view = meta.FindGroupView(group)!;
        Require(view.FileSets.Select(f => f.Name).SequenceEqual(["(none)", "Belt", "Cape", "Belt + Cape"]), $"combining group: every combination is there ({string.Join(", ", view.FileSets.Select(f => f.Name))})");
        foreach (var (container, rel) in new[] { (0, "none"), (1, "belt"), (2, "cape"), (3, "both") })
            meta.SetFile(view.FileSets[container].Ref, Tex, rel);

        Require(meta.AddChoice(group, "Gem") && Files(meta, group) == "none belt cape both none belt cape both",
            $"combining group: with the new option each combination starts as it was ({Files(meta, group)})");
        meta.SetFile(new OptionRef(group, "c#4"), Tex, "gem");
        Require(FileOf(meta, group, 0) == "none", "combining group: and has files of its own");

        meta.SetOptionDefault(group, 0, true);
        Require(meta.MoveChoice(group, 0, 1, out var moved) && Files(meta, group) == "none cape belt both gem cape belt both"
                && meta.FindGroupView(group)!.Options.Select(o => o.Name).SequenceEqual(["Cape", "Belt", "Gem"]),
            $"combining group: an option moved takes its combinations along ({Files(meta, group)})");
        Require(moved[new OptionRef(group, "c#1")] == new OptionRef(group, "c#2") && moved[new OptionRef(group, "c#2")] == new OptionRef(group, "c#1")
                && meta.IsOptionDefault(meta.FindGroupView(group)!, 1) && !meta.IsOptionDefault(meta.FindGroupView(group)!, 0),
            "combining group: where they are now is said, and the default pick follows");

        Require(meta.RemoveChoice(group, 0, out var gone, out moved) && Files(meta, group) == "none belt gem belt",
            $"combining group: an option taken out leaves the combinations without it ({Files(meta, group)})");
        Require(gone.SequenceEqual([1, 3, 5, 7], g => new OptionRef(group, $"c#{g}")) && moved[new OptionRef(group, "c#6")] == new OptionRef(group, "c#3")
                && meta.IsOptionDefault(meta.FindGroupView(group)!, 0),
            $"combining group: the ones gone and moved are said ({string.Join(", ", gone)})");
        Require(meta.RenameChoice(group, 1, "Jewel") && meta.FindGroupView(group)!.FileSets[2].Name == "Jewel", "combining group: a renamed option renames its combinations");

        for (int i = 0; i < 6; i++)
            Require(meta.AddChoice(group, $"More {i}"), "combining group: up to eight options");
        Require(!meta.AddChoice(group, "Ninth") && PenumbraModMeta.WhyNoNewChoice(meta.FindGroupView(group)!) != null && meta.FindGroupView(group)!.FileSets.Count == 256,
            "combining group: a ninth is refused");
        var read = PenumbraModMeta.Parse(meta.Serialize());
        Require(read.FindGroupView(group)!.FileSets.Count == 256 && Files(read, group) == Files(meta, group), "combining group: read again it is the same");
    }

    private static bool SequenceEqual(this List<OptionRef> refs, int[] numbers, Func<int, OptionRef> of) => refs.SequenceEqual(numbers.Select(of));

    private static void ImcGroupsSwitchParts()
    {
        var meta = Empty();
        var imc = MetaEntryForm.New(MetaType.Imc);
        MetaEntryForm.SetItem(imc, 6000, 2);
        imc["Manipulation"]!["Entry"]!["MaterialId"] = 0L;
        var group = meta.AddImcGroup("Parts", imc);
        Require(meta.ImcFlag(group, "AllVariants") && meta.ImcFlag(group, "OnlyAttributes"), "IMC group: a new one covers every variant and changes parts only");
        Require(meta.ImcOf(group) is { } read && PenumbraModMeta.IdentityOf(read) == PenumbraModMeta.IdentityOf(imc) && (int)read["Manipulation"]!["Entry"]!["MaterialId"]! == 1,
            "IMC group: it is about the item, with a material set, as Penumbra needs one");
        Require(CheckModel.Build(meta, Path.GetTempPath()).ImcGroups.Single() is { AllVariants: true, OnlyAttributes: true }, "IMC group: the checks read it");

        Require(meta.AddChoice(group, "Belt") && meta.AddChoice(group, "Cape") && meta.PartsOf(group, 0) == 0, "IMC group: options start with no part");
        Require(meta.SetPartsOf(group, 0, 0b11) && !meta.SetPartsOf(group, 1, 0b10) && meta.SetPartsOf(group, 1, 0b100) && meta.OtherParts(group, 0) == 0b100,
            "IMC group: a part belongs to one option");
        Require(meta.SetChoiceDescription(group, 0, "A belt") && !meta.SetChoiceDescription(group, 0, "A belt") && meta.ChoiceDescription(group, 0) == "A belt" && meta.ChoiceDescription(group, 1) == "",
            "IMC group: an option takes a description");
        Require(meta.MoveChoice(group, 1, -1, out _) && meta.PartsOf(group, 0) == 0b100 && meta.RemoveChoice(group, 0, out var gone, out _) && gone.Count == 0 && meta.PartsOf(group, 0) == 0b11,
            "IMC group: options move and go with their parts");
        Require(meta.SetImcFlag(group, "AllVariants", false) && !meta.ImcFlag(group, "AllVariants") && !meta.SetImcFlag(group, "AllVariants", false), "IMC group: it can cover one variant");
        Require(!meta.SetImcOf(group, meta.ImcOf(group)!), "IMC group: the same item again changes nothing");
    }
}
