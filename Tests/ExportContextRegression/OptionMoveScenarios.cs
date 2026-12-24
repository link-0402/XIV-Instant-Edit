using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Dragging options and files between option groups in the builder, worked out before anything is
/// written: a dress mod whose four material variant groups each have Original and Less Glossy, so
/// the Less Glossy options can be merged into one; group drops that join the option of the same
/// name; refused targets; a file that brings what it uses; shared files that stay where they are;
/// clashes, files of your own, file swaps and manipulations.
/// </summary>
internal static partial class OptionMoveScenarios
{
    private const string TopId      = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f610";
    private const string TopOrigId  = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f611";
    private const string TopLessId  = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f612";
    private const string DwnId      = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f620";
    private const string DwnLessId  = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f622";
    private const string ShoId      = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f630";
    private const string GlvId      = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f640";
    private const string ExtrasId   = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f650";
    private const string ShineId    = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f651";
    private const string ShineTooId = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f652";
    private const string BodyId     = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f660";
    private const string FittedId   = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f661";
    private const string ImcId      = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f670";
    private const string CombineId  = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f680";
    private const string PartsId    = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f690";
    private const string GlovesId   = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f6a0";
    private const string LongId     = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f6a1";
    private const string ShortId    = "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f6a2";

    private const string TopMaterial = "chara/equipment/e0101/material/v0001/mt_c0201e0101_top_a.mtrl";
    private const string DwnMaterial = "chara/equipment/e0101/material/v0001/mt_c0201e0101_dwn_a.mtrl";
    private const string ShoMaterial = "chara/equipment/e0101/material/v0001/mt_c0201e0101_sho_a.mtrl";
    private const string GlvMaterial = "chara/equipment/e0101/material/v0001/mt_c0201e0101_glv_a.mtrl";
    private const string ShineNorm   = "chara/equipment/e0101/texture/v01_c0201e0101_top_norm.tex";
    private const string ShineSwap   = "chara/equipment/e0101/model/c0201e0101_glv.mdl";
    private const string DefaultTex  = "chara/equipment/e0303/texture/v01_c0201e0303_top_norm.tex";

    private const string FitModel    = "chara/equipment/e0202/model/c0201e0202_top.mdl";
    private const string FitMaterial = "chara/equipment/e0202/material/v0001/mt_c0201e0202_top_a.mtrl";
    private const string FitOther    = "chara/equipment/e0202/material/v0001/mt_c0201e0202_top_b.mtrl";
    private const string FitTexture  = "chara/equipment/e0202/texture/v01_c0201e0202_top_norm.tex";

    private static readonly OptionRef TopOriginal = new(TopId, TopOrigId);
    private static readonly OptionRef TopLess     = new(TopId, TopLessId);
    private static readonly OptionRef DwnLess     = new(DwnId, DwnLessId);
    private static readonly OptionRef Shine       = new(ExtrasId, ShineId);
    private static readonly OptionRef ShineToo    = new(ExtrasId, ShineTooId);
    private static readonly OptionRef Fitted      = new(BodyId, FittedId);
    private static readonly OptionRef GlovesLong  = new(GlovesId, LongId);

    public static void Run(string testRoot)
    {
        using var mod = DressMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        AnOptionGoesIntoAnOptionOfAnotherGroup(meta, mod);
        AGroupDropJoinsItsSameNamedOption(meta);
        AGroupWithoutThatNameRefuses(meta);
        DroppingWhereItCameFromIsRefused(meta);
        TheDefaultFilesTakeAMoveButDontLeave(meta, mod);
        AFileBringsWhatItUsesFromItsOption(meta, mod);
        ASharedFileStaysWhereItIs(meta, mod);
        AClashIsListed(meta, mod);
        AFileOfYourOwnBlocks(meta, mod);
        SwapsAndManipulationsComeAlong(meta, mod);
        AMoveWithinTheGroupKeepsTheGroup(meta, mod);
        SwapsCanBeListedAndTakenOut(meta);
        ASwapAndAFileAtOnePathClash(meta, mod);
        ALedgersOriginalStaysPut(meta, mod);
        AFileThatEmptiesItsOptionTakesItOut(meta, mod);
        ATakenPlaceGetsACopyName(meta, mod);

        // Each of these writes into a mod of its own.
        TheFourBecomeOne();
        APositionalTargetAfterTheSourceStillGetsTheEntries();
        AMoveWhoseSourceChangedMeanwhileIsRefused();
        AClashNeedsTheGoAhead();
        ASetUpFollowsItsFile();
        AnOptionMoveDropsItsRemovalsAndTakesItsItems();
        AWriteThatFailsLeavesNothing();
        TwoPathsOnOneFileCopyItOnce();
        AKeptFileIsInBothOptions();
        AFileThatEmptiesItsOptionTakesItsSetUps();
        AFileAndASwapAtOnePathBothMove();
        AMoveIntoAnOptionThatWentIsRefused();
        TheTargetsOwnRecordsGiveWayToTheMovedEntry();
        AReplacementMadeFromAMovedFileUsesTheCopy();
        ATargetThatTookSomethingMeanwhileIsRefused();
        AReplacedMetadataEntryLeavesNoConflict();
        AGroupThatGainedSomethingMeanwhileStays();
        AnItemWhoseModelsMovedFollowsThem();
        APositionalTargetAfterARemovedGroupIsRefused();
        ASetUpAtAnotherFileKeepsItsPlace();
    }

    private static void APositionalTargetAfterARemovedGroupIsRefused()
    {
        using var mod = DressMod();
        StripIds(mod);
        var meta = PenumbraModMeta.Load(mod.Path);
        OptionRef dwn = new("#1", "#1"), glv = new("#3", "#1");
        var plan = Plan(meta, mod, new MoveSource(dwn, null), glv);
        meta.RemoveGroup("#2", out _);   // sho variants, between the source and the target: #3/#1 is Extras' second option now
        Require(meta.OptionExists(glv) && meta.FindGroupView("#3")?.Name != "glv variants",
            "the target's address names an option of another group now");
        Require(ErrorOf(() => OptionMove.Apply(meta, plan, replaceClashes: false)) != null
                && meta.TryGetFile(dwn, DwnMaterial, out _) && !meta.TryGetFile(glv, DwnMaterial, out _),
            "a move whose target address names another option since is refused, with nothing moved");
    }

    private static void ASetUpAtAnotherFileKeepsItsPlace()
    {
        using var mod = DressMod();
        const string Elsewhere = @"dwn variants\Less Glossy\elsewhere.mtrl";
        var sidecar = new StudioProject();
        sidecar.Ledger.Files.Add(new LedgerFile { Option = DwnLess.Serialize(), GamePath = DwnMaterial, RelPath = Elsewhere });
        sidecar.AdoptedCopies.Add(new AdoptedCopy { Option = DwnLess.Serialize(), GamePath = DwnMaterial, RelPath = Elsewhere });
        var (plan, result) = Move(mod, new MoveSource(DwnLess, null), TopLess);
        OptionMove.Retarget(sidecar, mod.Path, plan, result);
        Require(plan.Entries.Single().FromRel != Elsewhere && sidecar.Ledger.Files.Single().RelPath == Elsewhere
                && sidecar.AdoptedCopies.Single().RelPath == Elsewhere,
            "a ledger line or adopted copy at another file than the moved entry's keeps its place");
    }

    private static void AReplacedMetadataEntryLeavesNoConflict()
    {
        using var mod = DressMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        var theirs = meta.Manipulations(Shine).Single();
        var identity = PenumbraModMeta.IdentityOf(theirs);
        var ours = (JObject)theirs.DeepClone();
        ours["Manipulation"]!["Entry"]!["MaterialId"] = 5;
        meta.UpsertManipulation(TopLess, ours);   // written into the target by an earlier update
        meta.Save(mod.Path, backupFirst: false);

        // The source's edit was written; the target's line is left from an edit taken back since.
        var sidecar = new StudioProject();
        sidecar.Manipulations.Add(new ManipulationEdit { Option = Shine.Serialize(), Identity = identity, Json = theirs.ToString(Newtonsoft.Json.Formatting.None) });
        sidecar.Ledger.Manipulations.Add(new LedgerManipulation { Option = Shine.Serialize(), Identity = identity, Written = theirs.ToString(Newtonsoft.Json.Formatting.None) });
        sidecar.Ledger.Manipulations.Add(new LedgerManipulation { Option = TopLess.Serialize(), Identity = identity, Written = ours.ToString(Newtonsoft.Json.Formatting.None) });
        bool Edited(OptionRef option, string key) => sidecar.Manipulations.Any(m => OptionRef.Parse(m.Option) == option && m.Identity == key);

        var plan = Plan(PenumbraModMeta.Load(mod.Path), mod, new MoveSource(Shine, null), TopLess, replaced: Edited);
        Require(plan.Clashes.Contains(identity) && plan.Blocked.Count == 0, "a metadata entry the target has is a clash");
        var fresh = PenumbraModMeta.Load(mod.Path);
        var result = OptionMove.Apply(fresh, plan, replaceClashes: true);
        OptionMove.Retarget(sidecar, mod.Path, plan, result);
        Require(sidecar.Ledger.Manipulations.Count == 1 && sidecar.Ledger.Manipulations[0].Written == theirs.ToString(Newtonsoft.Json.Formatting.None),
            "the target's own ledger line for that entry gives way to the moved one");
        var merged = global::InstantEdit.Studio.Services.ModMetaMerger.ApplyMeta(fresh, sidecar.Manipulations, [], sidecar.Ledger,
            new Dictionary<string, global::InstantEdit.Studio.Services.ConflictChoice>());
        Require(merged.Conflicts.Count == 0, "and the next update finds nothing changed elsewhere");

        // An edit of the target's own there blocks the move, as a file of your own does.
        sidecar.Manipulations.Add(new ManipulationEdit { Option = TopLess.Serialize(), Identity = identity, Json = ours.ToString(Newtonsoft.Json.Formatting.None) });
        var blocked = Plan(PenumbraModMeta.Load(mod.Path), mod, new MoveSource(Shine, null), TopLess, replaced: Edited);
        Require(blocked.Blocked.Contains(identity), "a metadata edit of the target's own at that entry blocks the move");

        // A removal of the target's own, written already, leaves no entry there to clash with: it blocks all the same.
        using var removed = DressMod();
        var removal = new StudioProject();
        removal.Manipulations.Add(new ManipulationEdit { Option = TopLess.Serialize(), Identity = identity, Removes = true });
        removal.Ledger.Manipulations.Add(new LedgerManipulation { Option = TopLess.Serialize(), Identity = identity, Original = ours.ToString(Newtonsoft.Json.Formatting.None) });
        var noClash = Plan(PenumbraModMeta.Load(removed.Path), removed, new MoveSource(Shine, null), TopLess,
            replaced: (option, key) => removal.Manipulations.Any(m => OptionRef.Parse(m.Option) == option && m.Identity == key));
        Require(!noClash.Clashes.Contains(identity) && noClash.Blocked.Contains(identity),
            "a metadata removal of the target's own at that entry blocks the move, though nothing clashes");
    }

    private static void AGroupThatGainedSomethingMeanwhileStays()
    {
        using var mod = DressMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        var plan = Plan(meta, mod, new MoveSource(DwnLess, null), TopLess);
        var changed = meta.Clone();
        changed.SetFile(new OptionRef(DwnId, DwnId[..^1] + "1"), DwnMaterial, @"dwn variants\Original\mine.mtrl");
        Require(plan.RemovesGroup == DwnId && ErrorOf(() => OptionMove.Apply(changed, plan, replaceClashes: false)) != null
                && changed.FindGroupView(DwnId) != null && changed.TryGetFile(DwnLess, DwnMaterial, out _),
            "a group that gained a file in another option since the plan isn't taken out, and nothing moves");
    }

    private static void AnItemWhoseModelsMovedFollowsThem()
    {
        using var mod = DressMod();
        var sidecar = new StudioProject();
        sidecar.AddedItems.Add(new AddedItem { Key = 4243, Name = "Ring Mod", Option = Fitted.Serialize(), Models = [FitModel.ToUpperInvariant()] });
        sidecar.AddedItems.Add(new AddedItem { Key = 4244, Name = "Ring Mod Two", Option = Fitted.Serialize(), Models = [FitModel, FitOther] });
        var plan = Plan(PenumbraModMeta.Load(mod.Path), mod, new MoveSource(Fitted, FitModel), TopOriginal, [FitMaterial, FitTexture]);
        OptionMove.Write(mod.Path, plan);
        var fresh = PenumbraModMeta.Load(mod.Path);
        var result = OptionMove.Apply(fresh, plan, replaceClashes: false);
        Require(!plan.RemovesOption && OptionMove.Retarget(sidecar, mod.Path, plan, result)
                && sidecar.AddedItems[0].Option == TopOriginal.Serialize() && sidecar.AddedItems[1].Option == Fitted.Serialize(),
            "on a file move, an added item goes along when all its models moved, and stays when one stays");
    }

    private static void TheTargetsOwnRecordsGiveWayToTheMovedEntry()
    {
        using var mod = DressMod();
        var originalRel = @"top variants\Original\" + TopMaterial.Replace('/', '\\');
        mod.File(originalRel, [13]);
        var meta = PenumbraModMeta.Load(mod.Path);
        meta.SetFile(TopOriginal, TopMaterial, originalRel);
        meta.Save(mod.Path, backupFirst: false);
        meta.TryGetFile(TopLess, TopMaterial, out var lessRel);

        var sidecar = new StudioProject();
        sidecar.Ledger.Files.Add(new LedgerFile { Option = TopLess.Serialize(), GamePath = TopMaterial, RelPath = lessRel, OriginalRelPath = @"top variants\old.mtrl" });
        sidecar.AdoptedCopies.Add(new AdoptedCopy { Option = TopLess.Serialize(), GamePath = TopMaterial, RelPath = lessRel });
        sidecar.Ledger.Files.Add(new LedgerFile { Option = TopLess.Serialize(), GamePath = DwnMaterial, RelPath = @"top variants\Less Glossy\other.mtrl" });
        sidecar.Ledger.Files.Add(new LedgerFile { Option = TopOriginal.Serialize(), GamePath = TopMaterial, RelPath = originalRel });

        var plan = Plan(PenumbraModMeta.Load(mod.Path), mod, new MoveSource(TopOriginal, null), TopLess);
        OptionMove.Write(mod.Path, plan);
        var fresh = PenumbraModMeta.Load(mod.Path);
        var result = OptionMove.Apply(fresh, plan, replaceClashes: true);
        var entry = plan.Entries.Single();
        Require(plan.Clashes.Count == 1 && fresh.TryGetFile(TopLess, TopMaterial, out var now) && now == entry.ToRel && entry.ToRel != lessRel,
            "a replaced clash points the target at the moved file");
        Require(OptionMove.Retarget(sidecar, mod.Path, plan, result) && sidecar.AdoptedCopies.Count == 0 && sidecar.Ledger.Files.Count == 2
                && sidecar.Ledger.Files.Single(f => PathNormalizer.SameGamePath(f.GamePath, TopMaterial)) is { } line
                && line.Option == TopLess.Serialize() && line.RelPath == entry.ToRel,
            "the target's own ledger line and adopted copy at that path give way to the moved entry's");
        Require(sidecar.Ledger.Files.Any(f => PathNormalizer.SameGamePath(f.GamePath, DwnMaterial) && f.Option == TopLess.Serialize()),
            "the target's records at other paths stay");
    }

    private static void AReplacementMadeFromAMovedFileUsesTheCopy()
    {
        using var mod = DressMod();
        var plan = Plan(PenumbraModMeta.Load(mod.Path), mod, new MoveSource(DwnLess, null), TopLess);
        var entry = plan.Entries.Single();
        var from = PathNormalizer.ToDiskPath(mod.Path, entry.FromRel);
        var to = PathNormalizer.ToDiskPath(mod.Path, entry.ToRel);
        var outside = Path.Combine(Path.GetTempPath(), "Ring Mod", "diffuse.png");
        var sidecar = new StudioProject();
        sidecar.Replacements.Add(new ResourceReplacement { Option = ShineToo.Serialize(), GamePath = ShineNorm, SourcePath = from.Replace('\\', '/').ToUpperInvariant() });
        var material = new InstantEdit.Studio.Models.MaterialSetup();
        material.Textures.Add(new InstantEdit.Studio.Models.TextureSlot { SourcePath = from });
        material.Textures.Add(new InstantEdit.Studio.Models.TextureSlot { SourcePath = outside });
        sidecar.Replacements.Add(new ResourceReplacement { Option = TopOriginal.Serialize(), GamePath = TopMaterial, Authored = material });

        OptionMove.Write(mod.Path, plan);
        var fresh = PenumbraModMeta.Load(mod.Path);
        var result = OptionMove.Apply(fresh, plan, replaceClashes: false);
        Require(OptionMove.Retarget(sidecar, mod.Path, plan, result) && sidecar.Replacements[0].SourcePath == to,
            "a replacement made from a moved file is made from its copy, however its path is spelled");
        Require(material.Textures[0].SourcePath == to && material.Textures[1].SourcePath == outside,
            "so is a texture slot's image, and a file from elsewhere stays");
    }

    private static void ATargetThatTookSomethingMeanwhileIsRefused()
    {
        using var mod = DressMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        var plan = Plan(meta, mod, new MoveSource(DwnLess, null), TopLess);
        var clashing = meta.Clone();
        clashing.SetFile(TopLess, DwnMaterial, @"top variants\Less Glossy\mine.mtrl");
        Require(ErrorOf(() => OptionMove.Apply(clashing, plan, replaceClashes: true)) != null
                && clashing.TryGetFile(DwnLess, DwnMaterial, out _),
            "a target that took something at a moved path since the plan is refused, even with the go-ahead");
        var blocked = Plan(meta, mod, new MoveSource(DwnLess, null), TopLess, replaced: (option, path) => option == TopLess);
        Require(blocked.Blocked.Count == 1 && ErrorOf(() => OptionMove.Apply(meta.Clone(), blocked, replaceClashes: true)) is { Length: > 0 },
            "a move a file of your own blocks is refused");
    }

    private static void AKeptFileIsInBothOptions()
    {
        using var mod = DressMod();
        var plan = Plan(PenumbraModMeta.Load(mod.Path), mod, new MoveSource(Fitted, FitModel), TopOriginal, [FitMaterial, FitTexture],
            usedByStaying: new HashSet<string> { FitTexture });
        var texture = plan.Entries.Single(e => PathNormalizer.SameGamePath(e.GamePath, FitTexture));
        var written = OptionMove.Write(mod.Path, plan);
        var fresh = PenumbraModMeta.Load(mod.Path);
        var result = OptionMove.Apply(fresh, plan, replaceClashes: false);
        Require(written.Count == 2 && fresh.TryGetFile(Fitted, FitTexture, out var kept) && kept == texture.FromRel
                && fresh.TryGetFile(TopOriginal, FitTexture, out var shared) && shared == texture.FromRel
                && !fresh.TryGetFile(Fitted, FitModel, out _),
            "a used file something staying also uses stays in the source, and the target points at the same file");
        var sidecar = new StudioProject();
        sidecar.Ledger.Files.Add(new LedgerFile { Option = Fitted.Serialize(), GamePath = FitTexture, RelPath = texture.FromRel });
        Require(!OptionMove.Retarget(sidecar, mod.Path, plan, result) && sidecar.Ledger.Files[0].Option == Fitted.Serialize(),
            "and its ledger line stays with the source");
    }

    private static void AFileThatEmptiesItsOptionTakesItsSetUps()
    {
        using var mod = DressMod();
        var sidecar = new StudioProject();
        sidecar.Replacements.Add(new ResourceReplacement { Option = DwnLess.Serialize(), GamePath = DwnMaterial.Replace("_a.mtrl", "_b.mtrl"), IsNew = true });
        var (plan, result) = Move(mod, new MoveSource(DwnLess, DwnMaterial), TopLess);
        Require(plan.RemovesOption && OptionMove.Retarget(sidecar, mod.Path, plan, result) && sidecar.Replacements.Single().Option == TopLess.Serialize(),
            "a file that empties its option takes what else was set up for it along, as the option goes");
    }

    private static void AFileAndASwapAtOnePathBothMove()
    {
        using var mod = DressMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        meta.SetSwap(DwnLess, DwnMaterial, TopMaterial);
        meta.Save(mod.Path, backupFirst: false);
        var (_, result) = Move(mod, new MoveSource(DwnLess, null), TopLess);
        var after = PenumbraModMeta.Load(mod.Path);
        Require(after.TryGetFile(result.Target, DwnMaterial, out _) && after.SwapsOf(result.Target).Any(s => PathNormalizer.SameGamePath(s.GamePath, DwnMaterial)),
            "an option with a file and a swap at one path brings both");
    }

    private static void AMoveIntoAnOptionThatWentIsRefused()
    {
        using var mod = DressMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        var plan = Plan(meta, mod, new MoveSource(DwnLess, null), TopLess);
        meta.RemoveOption(TopLess, out _);
        Require(ErrorOf(() => OptionMove.Apply(meta, plan, replaceClashes: false)) != null
                && meta.TryGetFile(DwnLess, DwnMaterial, out _),
            "a move into an option that went meanwhile is refused");
    }

    private static readonly OptionRef ShoLess = new(ShoId, ShoId[..^1] + "2");
    private static readonly OptionRef GlvLess = new(GlvId, GlvId[..^1] + "2");

    private static void TheFourBecomeOne()
    {
        using var mod = DressMod();
        foreach (var from in new[] { DwnLess, ShoLess, GlvLess })
            Move(mod, new MoveSource(from, null), TopLess);
        var after = PenumbraModMeta.Load(mod.Path);
        var materials = new[] { (TopMaterial, (byte)1), (DwnMaterial, (byte)2), (ShoMaterial, (byte)3), (GlvMaterial, (byte)4) };
        Require(materials.All(m => after.TryGetFile(TopLess, m.Item1, out _)), "top › Less Glossy maps all four materials");
        Require(after.FindGroupView(DwnId) == null && after.FindGroupView(ShoId) == null && after.FindGroupView(GlvId) == null,
            "the dwn, sho and glv groups are gone");
        Require(materials.All(m => after.TryGetFile(TopLess, m.Item1, out var rel)
                                   && rel.StartsWith(@"top variants\Less Glossy\", StringComparison.Ordinal)
                                   && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod.Path, rel)).SequenceEqual(new[] { m.Item2 })),
            "each material sits in top variants\\Less Glossy with its old bytes");
        Require(mod.Exists(@"dwn variants\Less Glossy\" + DwnMaterial) && mod.Exists(@"sho variants\Less Glossy\" + ShoMaterial)
                && mod.Exists(@"glv variants\Less Glossy\" + GlvMaterial),
            "the old files are still there (deleting them is the caller's)");
    }

    private static void APositionalTargetAfterTheSourceStillGetsTheEntries()
    {
        using var mod = DressMod();
        StripIds(mod);
        OptionRef dwn = new("#1", "#1"), glv = new("#3", "#1"), shine = new("#4", "#0");
        var (plan, result) = Move(mod, new MoveSource(dwn, null), glv);
        var after = PenumbraModMeta.Load(mod.Path);
        Require(result.Target == new OptionRef("#2", "#1") && after.OptionName(result.Target) == "Less Glossy"
                && after.TryGetFile(result.Target, DwnMaterial, out _) && after.TryGetFile(result.Target, GlvMaterial, out _),
            "a target after the removed group is found at its new place, and has the file");
        Require(result.RemovedGroupName == "dwn variants" && result.Gone.Count == 2 && result.Gone.Contains(dwn) && result.Gone.Contains(new OptionRef("#1", "#0")),
            "the source option and its group's other option are gone, by their old addresses");
        Require(result.Moved.TryGetValue(glv, out var now) && now == result.Target
                && result.Moved.TryGetValue(shine, out var shineNow) && shineNow == new OptionRef("#3", "#0"),
            "options after the removed group are moved up, keyed by their old addresses");

        var sidecar = new StudioProject();
        sidecar.Ledger.Files.Add(new LedgerFile { Option = dwn.Serialize(), GamePath = DwnMaterial, RelPath = plan.Entries.Single().FromRel });
        sidecar.Ledger.Files.Add(new LedgerFile { Option = shine.Serialize(), GamePath = ShineNorm, RelPath = @"Extras\shared\v01_c0201e0101_top_norm.tex" });
        sidecar.Replacements.Add(new ResourceReplacement { Option = glv.Serialize(), GamePath = GlvMaterial });
        sidecar.Replacements.Add(new ResourceReplacement { Option = "#1/#0", GamePath = DwnMaterial, Removes = true });
        Require(OptionMove.Retarget(sidecar, mod.Path, plan, result), "the set-ups change");
        Require(sidecar.Replacements.Count == 1, "set-ups of the other option that went with the group go too");
        // The old sho option was #2/#1 and is #1/#1 now: the moved line is at #2/#1 and must not be moved on to #1/#1.
        Require(sidecar.Ledger.Files[0].Option == "#2/#1" && sidecar.Ledger.Files[0].RelPath == plan.Entries.Single().ToRel,
            "the moved entry's ledger line goes to the target, mapped once");
        Require(sidecar.Ledger.Files[1].Option == "#3/#0" && sidecar.Replacements[0].Option == "#2/#1",
            "set-ups of options that moved up follow them");
    }

    private static void AMoveWhoseSourceChangedMeanwhileIsRefused()
    {
        using var mod = DressMod();
        var project = ModProject.Load(mod.Path);
        var plan = Plan(project.Meta, mod, new MoveSource(DwnLess, null), TopLess);
        project.EditStructure(m => m.SetFile(DwnLess, DwnMaterial.Replace("_a.mtrl", "_b.mtrl"), @"dwn variants\Less Glossy\b.mtrl"));
        var before = mod.ReadMeta();
        var error = ErrorOf(() => project.EditStructure(m => OptionMove.Apply(m, plan, replaceClashes: false)));
        Require(error != null, "a move whose source changed since it was worked out is refused");
        Require(mod.ReadMeta() == before && project.Meta.TryGetFile(DwnLess, DwnMaterial, out _) && !project.Meta.TryGetFile(TopLess, DwnMaterial, out _),
            "and the mod is left as it was");
    }

    private static void AClashNeedsTheGoAhead()
    {
        using var mod = DressMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        var plan = Plan(meta, mod, new MoveSource(GlovesLong, null), Shine);
        Require(plan.Clashes.Count > 0 && ErrorOf(() => OptionMove.Apply(meta.Clone(), plan, replaceClashes: false)) != null,
            "a move onto something the target has already needs the go-ahead");
        OptionMove.Write(mod.Path, plan);
        var result = OptionMove.Apply(meta, plan, replaceClashes: true);
        var entry = plan.Entries.Single();
        Require(meta.TryGetFile(Shine, ShineSwap, out var rel) && rel == entry.ToRel && !meta.SwapsOf(Shine).Any() && result.Target == Shine,
            "with it, the moved file takes the place of the target's swap");
        Require(meta.FindGroupView(GlovesId) is { } gloves && gloves.Options.Count == 1 && result.RemovedGroupName == null,
            "the emptied option goes and its group keeps the other one");

        using var same = DressMod();
        var sameMeta = PenumbraModMeta.Load(same.Path);
        var samePlan = Plan(sameMeta, same, new MoveSource(Shine, null), ShineToo);
        OptionMove.Apply(sameMeta, samePlan, replaceClashes: true);
        Require(sameMeta.TryGetFile(ShineToo, ShineNorm, out var sameRel) && sameRel == @"Extras\shared\v01_c0201e0101_top_norm.tex"
                && sameMeta.SwapsOf(ShineToo).Any() && sameMeta.Manipulations(ShineToo).Any() && !sameMeta.OptionExists(Shine),
            "a clash with the very same file just keeps it, and the rest comes along");
    }

    private static void ASetUpFollowsItsFile()
    {
        using var mod = DressMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        var plan = Plan(meta, mod, new MoveSource(Fitted, FitModel), TopOriginal, [FitMaterial, FitTexture]);
        MoveEntry Of(string gamePath) => plan.Entries.Single(e => PathNormalizer.SameGamePath(e.GamePath, gamePath));
        var model = Of(FitModel);
        var source = PathNormalizer.ToDiskPath(mod.Path, model.FromRel);
        File.SetLastWriteTimeUtc(source, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        var info = new FileInfo(source);

        var sidecar = new StudioProject();
        sidecar.Replacements.Add(new ResourceReplacement { Option = Fitted.Serialize(), GamePath = FitModel });
        sidecar.Ledger.Files.Add(new LedgerFile
        {
            Option = Fitted.Serialize(), GamePath = FitModel, RelPath = model.FromRel, OriginalRelPath = @"Body\Fitted\old.mdl",
            Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source))),
            Length = info.Length, WrittenTicks = info.LastWriteTimeUtc.Ticks,
        });
        sidecar.AdoptedCopies.Add(new AdoptedCopy { Option = Fitted.Serialize(), GamePath = FitMaterial, RelPath = Of(FitMaterial).FromRel });
        sidecar.Ledger.Files.Add(new LedgerFile { Option = Fitted.Serialize(), GamePath = FitOther, RelPath = @"Body\Fitted\" + FitOther.Replace('/', '\\') });
        sidecar.Replacements.Add(new ResourceReplacement { Option = Fitted.Serialize(), GamePath = DwnMaterial, Removes = true });

        var written = OptionMove.Write(mod.Path, plan);
        var fresh = PenumbraModMeta.Load(mod.Path);
        var result = OptionMove.Apply(fresh, plan, replaceClashes: false);
        fresh.Save(mod.Path, backupFirst: false);
        Require(written.Count == 3 && OptionMove.Retarget(sidecar, mod.Path, plan, result), "the files are copied and the set-ups change");

        var line = sidecar.Ledger.Files[0];
        Require(sidecar.Replacements[0].Option == TopOriginal.Serialize() && line.Option == TopOriginal.Serialize()
                && line.RelPath == model.ToRel && line.OriginalRelPath == @"Body\Fitted\old.mdl",
            "the replacement and its ledger line follow the file to the target, keeping what the entry pointed at before");
        Require(sidecar.AdoptedCopies[0].Option == TopOriginal.Serialize() && sidecar.AdoptedCopies[0].RelPath == Of(FitMaterial).ToRel,
            "so does a copy adopted for a moved entry");
        var copy = new FileInfo(PathNormalizer.ToDiskPath(mod.Path, model.ToRel));
        Require(copy.Exists && copy.Length == line.Length && copy.LastWriteTimeUtc.Ticks == line.WrittenTicks,
            "the copy keeps the size and time the ledger has, so it doesn't count as changed elsewhere");
        Require(sidecar.Ledger.Files[1].Option == Fitted.Serialize() && sidecar.Replacements[1] is { Removes: true } removal && removal.Option == Fitted.Serialize(),
            "what stays in the source, and a file move's removals, are left as they are");
    }

    private static void AnOptionMoveDropsItsRemovalsAndTakesItsItems()
    {
        using var mod = DressMod();
        const string Mask = "chara/equipment/e0101/texture/v01_c0201e0101_top_mask.tex";
        var imc = PenumbraModMeta.IdentityOf(PenumbraModMeta.Load(mod.Path).Manipulations(Shine).Single());
        var sidecar = new StudioProject();
        sidecar.Replacements.Add(new ResourceReplacement { Option = Shine.Serialize(), GamePath = Mask, Removes = true });
        sidecar.Ledger.Files.Add(new LedgerFile { Option = Shine.Serialize(), GamePath = Mask, Removed = true, OriginalRelPath = @"Extras\shared\mask.tex" });
        sidecar.Manipulations.Add(new ManipulationEdit { Option = Shine.Serialize(), Identity = "Eqp|SetId=101|Slot=Hands", Removes = true });
        sidecar.Manipulations.Add(new ManipulationEdit { Option = Shine.Serialize(), Identity = imc, Json = "{}" });
        sidecar.Ledger.Manipulations.Add(new LedgerManipulation { Option = Shine.Serialize(), Identity = imc, Written = "{}" });
        sidecar.Ledger.Manipulations.Add(new LedgerManipulation { Option = Shine.Serialize(), Identity = "Eqp|SetId=101|Slot=Hands", Original = "{}" });
        sidecar.AddedItems.Add(new AddedItem { Key = 4242, Name = "Ring Mod", Option = Shine.Serialize(), Models = [ShineSwap] });
        sidecar.Replacements.Add(new ResourceReplacement { Option = ShineToo.Serialize(), GamePath = ShineNorm });

        var (plan, result) = Move(mod, new MoveSource(Shine, null), TopLess);
        Require(OptionMove.Retarget(sidecar, mod.Path, plan, result), "the set-ups change");
        Require(sidecar.Replacements.Count == 1 && sidecar.Replacements[0].Option == ShineToo.Serialize() && !sidecar.Ledger.Files.Any()
                && sidecar.Manipulations.Count == 1 && !sidecar.Manipulations[0].Removes,
            "the removals set up for a moved option are dropped, and other options' set-ups stay");
        Require(sidecar.AddedItems.Single().Option == TopLess.Serialize() && sidecar.Manipulations[0].Option == TopLess.Serialize()
                && sidecar.Ledger.Manipulations.Single() is { Written: not null } line && line.Option == TopLess.Serialize(),
            "its added items and metadata edits go with it, and a metadata entry it took out is forgotten");
        Require(!OptionMove.Retarget(new StudioProject(), mod.Path, plan, result), "a sidecar with nothing for the move doesn't change");
    }

    private static void AWriteThatFailsLeavesNothing()
    {
        using var mod = DressMod();
        var before = mod.ReadMeta();
        var plan = Plan(PenumbraModMeta.Load(mod.Path), mod, new MoveSource(Fitted, FitModel), TopOriginal, [FitMaterial, FitTexture]);
        var copies = plan.Entries.Where(e => e.CopiesFile).ToList();
        Directory.CreateDirectory(PathNormalizer.ToDiskPath(mod.Path, copies[^1].ToRel));   // a folder where the last file goes
        Require(copies.Count == 3 && ErrorOf(() => OptionMove.Write(mod.Path, plan)) != null
                && copies.SkipLast(1).All(e => !File.Exists(PathNormalizer.ToDiskPath(mod.Path, e.ToRel)))
                && !Directory.EnumerateFiles(mod.Path, "*" + PenumbraModMeta.TempSuffix, SearchOption.AllDirectories).Any()
                && mod.ReadMeta() == before,
            "when one file can't be written, those written are deleted again and meta.json is untouched");
    }

    private static void TwoPathsOnOneFileCopyItOnce()
    {
        using var mod = DressMod();
        var second = DwnMaterial.Replace("_a.mtrl", "_b.mtrl");
        var meta = PenumbraModMeta.Load(mod.Path);
        meta.TryGetFile(DwnLess, DwnMaterial, out var shared);
        meta.SetFile(DwnLess, second, shared);
        meta.Save(mod.Path, backupFirst: false);

        var plan = Plan(PenumbraModMeta.Load(mod.Path), mod, new MoveSource(DwnLess, null), TopLess);
        var written = OptionMove.Write(mod.Path, plan);
        var fresh = PenumbraModMeta.Load(mod.Path);
        OptionMove.Apply(fresh, plan, replaceClashes: false);
        Require(written.Count == 1 && plan.Entries.Count == 2 && fresh.TryGetFile(TopLess, DwnMaterial, out var a) && fresh.TryGetFile(TopLess, second, out var b) && a == b,
            "two game paths on one file copy it once, and both point at the copy");
    }

    /// <summary>Works out a move against the mod on disk, writes its files, and saves it.</summary>
    private static (MovePlan Plan, MoveResult Result) Move(TestModFolder mod, MoveSource source, OptionRef target)
    {
        var plan = Plan(PenumbraModMeta.Load(mod.Path), mod, source, target);
        OptionMove.Write(mod.Path, plan);
        var fresh = PenumbraModMeta.Load(mod.Path);
        var result = OptionMove.Apply(fresh, plan, replaceClashes: false);
        fresh.Save(mod.Path, backupFirst: false);
        return (plan, result);
    }

    /// <summary>The same mod as meta.json without ids, so its groups and options are addressed by position.</summary>
    private static void StripIds(TestModFolder mod)
    {
        var root = JObject.Parse(mod.ReadMeta());
        foreach (var group in ((JArray)root["Groups"]!).OfType<JObject>())
        {
            group.Remove("Id");
            foreach (var option in (group["Options"] as JArray ?? []).OfType<JObject>())
                option.Remove("Id");
        }
        mod.Meta(root.ToString());
    }

    private static string? ErrorOf(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static void ASwapAndAFileAtOnePathClash(PenumbraModMeta meta, TestModFolder mod)
    {
        Require(Plan(meta, mod, new MoveSource(Shine, null), GlovesLong).Clashes.Any(c => PathNormalizer.SameGamePath(c, ShineSwap)),
            "a moved swap where the target has a file is a clash");
        Require(Plan(meta, mod, new MoveSource(GlovesLong, null), Shine).Clashes.Any(c => PathNormalizer.SameGamePath(c, ShineSwap)),
            "a moved file where the target has a swap is a clash");
        var blocked = Plan(meta, mod, new MoveSource(Shine, null), GlovesLong,
            replaced: (option, path) => option == GlovesLong && PathNormalizer.SameGamePath(path, ShineSwap));
        Require(blocked.Blocked.Count == 1 && PathNormalizer.SameGamePath(blocked.Blocked[0], ShineSwap),
            "a moved swap where a file of your own is set up in the target blocks the move");
    }

    private static void ALedgersOriginalStaysPut(PenumbraModMeta meta, TestModFolder mod)
    {
        var rel = @"dwn variants\Less Glossy\chara\equipment\e0101\material\v0001\mt_c0201e0101_dwn_a.mtrl";
        var entry = Plan(meta, mod, new MoveSource(DwnLess, null), TopLess, ledgerOriginals: new HashSet<string> { PathNormalizer.RelKey(rel) }).Entries.Single();
        Require(entry.FromRel == rel && entry.ToRel == entry.FromRel && !entry.CopiesFile,
            "a file a set-up made here keeps as its original stays where it is");
    }

    private static void AFileThatEmptiesItsOptionTakesItOut(PenumbraModMeta meta, TestModFolder mod)
    {
        var last = Plan(meta, mod, new MoveSource(DwnLess, DwnMaterial), TopLess);
        Require(last.RemovesOption && last.RemovesGroup == DwnId,
            "a file that was all its option had takes the option out, and the group when the rest is empty");
        var notLast = Plan(meta, mod, new MoveSource(GlovesLong, ShineSwap), TopLess);
        Require(notLast.RemovesOption && notLast.RemovesGroup == null,
            "the group stays while another option of it carries a file");
    }

    private static void ATakenPlaceGetsACopyName(PenumbraModMeta meta, TestModFolder mod)
    {
        var natural = @"top variants\Less Glossy\chara\equipment\e0101\material\v0001\mt_c0201e0101_dwn_a.mtrl";
        var entry = Plan(meta, mod, new MoveSource(DwnLess, null), TopLess, inUse: new HashSet<string> { PathNormalizer.RelKey(natural) }).Entries.Single();
        Require(entry.ToRel == @"top variants\Less Glossy\chara\equipment\e0101\material\v0001\mt_c0201e0101_dwn_a_copy.mtrl" && entry.CopiesFile,
            "a file whose place is taken goes beside it as _copy");
    }

    private static void AnOptionGoesIntoAnOptionOfAnotherGroup(PenumbraModMeta meta, TestModFolder mod)
    {
        var source = new MoveSource(DwnLess, null);
        Require(OptionMove.WhyNot(meta, source, new MoveDrop(TopLess, null)) == null, "an option can be dropped on an option of another group");
        var plan = Plan(meta, mod, source, TopLess);
        var entry = plan.Entries.Single();
        Require(PathNormalizer.SameGamePath(entry.GamePath, DwnMaterial) && entry.ToRel.StartsWith(@"top variants\Less Glossy\", StringComparison.Ordinal)
                && entry.CopiesFile && !entry.KeepInSource,
            "the option's file goes into the target option's folder");
        Require(plan.RemovesOption && plan.RemovesGroup == DwnId,
            "the emptied option goes, and its group too, since Original carries nothing");
        Require(plan.Clashes.Count == 0 && plan.Blocked.Count == 0 && plan.Name == "Less Glossy" && plan.Target == TopLess,
            "no clashes, and the plan says what moves where");
        Require(plan.SourceFingerprint.Contains("mt_c0201e0101_dwn_a.mtrl", StringComparison.Ordinal),
            "the plan keeps what the source looked like, to check it before writing");
    }

    private static void AGroupDropJoinsItsSameNamedOption(PenumbraModMeta meta)
    {
        var source = new MoveSource(DwnLess, null);
        Require(OptionMove.Resolve(meta, source, new MoveDrop(null, TopId)) == TopLess,
            "a drop on a group joins its option of the same name");
        Require(OptionMove.WhyNot(meta, source, new MoveDrop(null, TopId)) == null, "that group drop is allowed");
        Require(OptionMove.Resolve(meta, source, new MoveDrop(TopOriginal, null)) == TopOriginal,
            "a drop on an option is that option");
    }

    private static void AGroupWithoutThatNameRefuses(PenumbraModMeta meta)
    {
        var source = new MoveSource(DwnLess, null);
        var extras = meta.FindGroupView(ExtrasId)!;
        Require(OptionMove.WhyNot(meta, source, new MoveDrop(null, ExtrasId)) == null
                && OptionMove.Resolve(meta, source, new MoveDrop(null, ExtrasId)) == null
                && OptionMove.Place(meta, source, new MoveDrop(null, ExtrasId)) == (ExtrasId, extras.Options.Count),
            "a group with no option of that name takes a whole option as its last one");
        Require(OptionMove.WhyNot(meta, new MoveSource(DwnLess, DwnMaterial), new MoveDrop(null, ExtrasId)) is { Length: > 0 },
            "but not a file, which needs an option to go into");
        Require(OptionMove.WhyNot(meta, source, new MoveDrop(TopOriginal, null, InstantEdit.Studio.Models.DropAt.After)) is { Length: > 0 },
            "nor does a group take an option beside others when it has one of that name");
        Require(OptionMove.WhyNot(meta, source, new MoveDrop(null, ImcId)) is { Length: > 0 }
                && OptionMove.WhyNot(meta, source, new MoveDrop(null, CombineId)) is { Length: > 0 }
                && OptionMove.WhyNot(meta, source, new MoveDrop(null, PartsId)) is { Length: > 0 },
            "IMC, combining and attribute groups take no move, even with an option of that name");
        var combined = meta.FindGroupView(CombineId)!;
        Require(OptionMove.WhyNot(meta, source, new MoveDrop(combined.FileSets[1].Ref, null)) is { Length: > 0 }
                && OptionMove.WhyNot(meta, source, new MoveDrop(meta.FindGroupView(PartsId)!.Options[0].Ref, null)) is { Length: > 0 },
            "nor do their options and combinations");
        Require(OptionMove.WhyNot(meta, new MoveSource(meta.FindGroupView(PartsId)!.Options[0].Ref, null), new MoveDrop(TopLess, null)) is { Length: > 0 },
            "an attribute group's option can't be moved out either");
    }

    private static void DroppingWhereItCameFromIsRefused(PenumbraModMeta meta)
    {
        var source = new MoveSource(DwnLess, null);
        Require(OptionMove.WhyNot(meta, source, new MoveDrop(DwnLess, null)) is { Length: > 0 },
            "an option can't be dropped on itself");
        Require(OptionMove.WhyNot(meta, source, new MoveDrop(null, DwnId)) is { Length: > 0 }
                && OptionMove.Resolve(meta, source, new MoveDrop(null, DwnId)) == null,
            "nor on its own group, whose option of that name is itself");
        Require(OptionMove.WhyNot(meta, new MoveSource(DwnLess, DwnMaterial), new MoveDrop(DwnLess, null)) is { Length: > 0 },
            "a file can't be dropped on its own option");
    }

    private static void TheDefaultFilesTakeAMoveButDontLeave(PenumbraModMeta meta, TestModFolder mod)
    {
        var intoDefault = new MoveSource(DwnLess, null);
        Require(OptionMove.WhyNot(meta, intoDefault, new MoveDrop(OptionRef.Default, null)) == null, "the default files take a move");
        var plan = Plan(meta, mod, intoDefault, OptionRef.Default);
        Require(plan.Entries.Single().ToRel == @"chara\equipment\e0101\material\v0001\mt_c0201e0101_dwn_a.mtrl" && plan.RemovesOption,
            "moved into the default files, the file goes at its game path");

        Require(OptionMove.WhyNot(meta, new MoveSource(OptionRef.Default, null), new MoveDrop(TopLess, null)) is { Length: > 0 },
            "the default files themselves stay where they are");
        var file = new MoveSource(OptionRef.Default, DefaultTex);
        Require(OptionMove.WhyNot(meta, file, new MoveDrop(null, TopId)) is { Length: > 0 },
            "a file of the default files goes on an option, not a group (they have no option name to match)");
        Require(OptionMove.WhyNot(meta, file, new MoveDrop(TopOriginal, null)) == null, "a file of the default files can be moved into an option");
        var fromDefault = Plan(meta, mod, file, TopOriginal);
        Require(fromDefault.Entries.Count == 1 && fromDefault.Entries[0].ToRel.StartsWith(@"top variants\Original\", StringComparison.Ordinal)
                && !fromDefault.RemovesOption && fromDefault.RemovesGroup == null && fromDefault.Name == "v01_c0201e0303_top_norm.tex",
            "it moves into the option's folder, and the default files stay");
    }

    private static void AFileBringsWhatItUsesFromItsOption(PenumbraModMeta meta, TestModFolder mod)
    {
        // The second material stays in Fitted and uses the texture, as the resource tree says.
        var plan = Plan(meta, mod, new MoveSource(Fitted, FitModel), TopOriginal, [FitMaterial, FitTexture],
            usedByStaying: new HashSet<string> { FitTexture.ToUpperInvariant() });
        MoveEntry Of(string gamePath) => plan.Entries.Single(e => PathNormalizer.SameGamePath(e.GamePath, gamePath));
        Require(plan.Entries.Count == 3, "the model brings its material and texture");
        Require(Of(FitModel) is { KeepInSource: false, CopiesFile: true } model && model.ToRel.StartsWith(@"top variants\Original\", StringComparison.Ordinal)
                && Of(FitMaterial) is { KeepInSource: false, CopiesFile: true },
            "the model and its material move into the target's folder");
        var texture = Of(FitTexture);
        Require(texture.KeepInSource && !texture.CopiesFile && texture.ToRel == texture.FromRel,
            "a texture another material there still uses stays in the source too, and its file stays put");
        Require(!plan.RemovesOption && plan.RemovesGroup == null, "the option keeps what stays in it");
        var unused = Plan(meta, mod, new MoveSource(Fitted, FitModel), TopOriginal, [FitMaterial, FitTexture]);
        Require(unused.Entries.All(e => !e.KeepInSource && e.CopiesFile),
            "a used file nothing staying uses moves out with the rest");
        Require(OptionMove.WhyNot(meta, new MoveSource(Fitted, FitModel), new MoveDrop(null, TopId)) is { Length: > 0 },
            "a file dropped on a group needs an option named like its own");
    }

    private static void ASharedFileStaysWhereItIs(PenumbraModMeta meta, TestModFolder mod)
    {
        var plan = Plan(meta, mod, new MoveSource(Shine, null), TopLess);
        var entry = plan.Entries.Single();
        Require(!entry.CopiesFile && entry.ToRel == entry.FromRel && !entry.KeepInSource,
            "a file another option points at stays where it is, and the target points at it too");
        Require(plan.RemovesOption && plan.RemovesGroup == null, "the option goes; its group keeps the other one");
    }

    private static void AClashIsListed(PenumbraModMeta meta, TestModFolder mod)
    {
        var plan = Plan(meta, mod, new MoveSource(Shine, null), ShineToo);
        Require(plan.Clashes.Any(c => PathNormalizer.SameGamePath(c, ShineNorm)) && plan.Blocked.Count == 0,
            "a game path the target maps already is a clash");
        Require(Plan(meta, mod, new MoveSource(DwnLess, null), TopLess).Clashes.Count == 0, "other paths are not");
    }

    private static void AFileOfYourOwnBlocks(PenumbraModMeta meta, TestModFolder mod)
    {
        var plan = Plan(meta, mod, new MoveSource(Shine, null), ShineToo,
            replaced: (option, path) => option == ShineToo && PathNormalizer.SameGamePath(path, ShineNorm));
        Require(plan.Blocked.Count == 1 && PathNormalizer.SameGamePath(plan.Blocked[0], ShineNorm),
            "a file of your own set up at that path in the target blocks the move");
    }

    private static void SwapsAndManipulationsComeAlong(PenumbraModMeta meta, TestModFolder mod)
    {
        var plan = Plan(meta, mod, new MoveSource(Shine, null), TopLess);
        Require(plan.Swaps.Count == 1 && PathNormalizer.SameGamePath(plan.Swaps[0].GamePath, ShineSwap),
            "the option's file swap comes along");
        Require(plan.Manipulations.Count == 1 && (string?)plan.Manipulations[0]["Type"] == "Imc",
            "and its manipulation");
        var file = Plan(meta, mod, new MoveSource(Shine, ShineNorm), TopLess);
        Require(file.Swaps.Count == 0 && file.Manipulations.Count == 0 && !file.RemovesOption,
            "a file leaves the option's swaps and manipulations, so the option stays");
    }

    private static void AMoveWithinTheGroupKeepsTheGroup(PenumbraModMeta meta, TestModFolder mod)
    {
        Require(OptionMove.WhyNot(meta, new MoveSource(Shine, null), new MoveDrop(ShineToo, null)) == null,
            "an option can move into another option of its own group");
        var plan = Plan(meta, mod, new MoveSource(Shine, null), ShineToo);
        Require(plan.RemovesOption && plan.RemovesGroup == null, "the option goes and the group stays");
    }

    private static void SwapsCanBeListedAndTakenOut(PenumbraModMeta original)
    {
        var meta = original.Clone();
        Require(meta.SwapsOf(Shine).Single().Target == "chara/equipment/e0102/model/c0201e0102_glv.mdl", "an option's swaps are listed");
        var revision = meta.Revision;
        Require(meta.RemoveSwap(Shine, ShineSwap.ToUpperInvariant()) && meta.Revision > revision && !meta.SwapsOf(Shine).Any(),
            "a swap is taken out by its game path");
        Require(!meta.RemoveSwap(Shine, ShineSwap) && !meta.RemoveSwap(TopLess, ShineSwap), "taking out a swap that isn't there changes nothing");
    }

    private static MovePlan Plan(PenumbraModMeta meta, TestModFolder mod, MoveSource source, OptionRef target,
        IReadOnlyList<string>? withUses = null, Func<OptionRef, string, bool>? replaced = null, IReadOnlySet<string>? usedByStaying = null,
        IReadOnlySet<string>? inUse = null, IReadOnlySet<string>? ledgerOriginals = null)
        => OptionMove.Plan(meta, mod.Path, source, target, withUses ?? [], usedByStaying ?? new HashSet<string>(), inUse ?? new HashSet<string>(),
            ledgerOriginals ?? new HashSet<string>(), replaced ?? ((_, _) => false));

    /// <summary>
    /// A dress mod: four variant groups with Original and Less Glossy, a multi-select group whose two
    /// options share a texture (one with a file swap), a model option whose two materials share a
    /// texture, a gloves group with a file where that swap points, and groups of kinds a move can't go into.
    /// </summary>
    private static TestModFolder DressMod()
    {
        string Less(string group, string gamePath) => $@"{group}\Less Glossy\{gamePath.Replace('/', '\\')}";
        string Fit(string gamePath) => $@"Body\Fitted\{gamePath.Replace('/', '\\')}";
        string Variants(string id, string name, string material, string lessId) => $$"""
            { "Type": "Single", "Id": "{{id}}", "Name": "{{name}}", "Options": [
              { "Id": "{{id[..^1]}}1", "Name": "Original" },
              { "Id": "{{lessId}}", "Name": "Less Glossy", "Files": { "{{material}}": "{{Less(name, material).Replace(@"\", @"\\")}}" } }
            ] }
            """;
        string J(string rel) => rel.Replace(@"\", @"\\");
        var prefix = global::InstantEdit.Services.PenumbraMods.AttributeGroupService.AttributeGroupDescriptionPrefix;

        return new TestModFolder()
            .File(Less("top variants", TopMaterial), [1])
            .File(Less("dwn variants", DwnMaterial), [2])
            .File(Less("sho variants", ShoMaterial), [3])
            .File(Less("glv variants", GlvMaterial), [4])
            .File(@"Extras\shared\v01_c0201e0101_top_norm.tex", [5])
            .File(DefaultTex, [6])
            .File(Fit(FitModel), [7])
            .File(Fit(FitMaterial), [8])
            .File(Fit(FitOther), [9])
            .File(Fit(FitTexture), [10])
            .File($@"Gloves\Long\{ShineSwap.Replace('/', '\\')}", [11])
            .File(@"Gloves\Short\chara\equipment\e0104\model\c0201e0104_glv.mdl", [12])
            .Meta($$"""
            {
              "FileVersion": 4,
              "Identifier": "5b2e9c47-1d3a-4f86-a0c2-7e4d18b3f600",
              "Name": "Dress Mod",
              "DefaultData": { "Files": { "{{DefaultTex}}": "{{J(DefaultTex.Replace('/', '\\'))}}" } },
              "Groups": [
                {{Variants(TopId, "top variants", TopMaterial, TopLessId)}},
                {{Variants(DwnId, "dwn variants", DwnMaterial, DwnLessId)}},
                {{Variants(ShoId, "sho variants", ShoMaterial, ShoId[..^1] + "2")}},
                {{Variants(GlvId, "glv variants", GlvMaterial, GlvId[..^1] + "2")}},
                { "Type": "Multi", "Id": "{{ExtrasId}}", "Name": "Extras", "Options": [
                  { "Id": "{{ShineId}}", "Name": "Shine",
                    "Files": { "{{ShineNorm}}": "Extras\\shared\\v01_c0201e0101_top_norm.tex" },
                    "FileSwaps": { "{{ShineSwap}}": "chara/equipment/e0102/model/c0201e0102_glv.mdl" },
                    "Manipulations": [ { "Type": "Imc", "Manipulation": { "ObjectType": "Equipment", "PrimaryId": 101, "SecondaryId": 0, "Variant": 1,
                      "EquipSlot": "Hands", "BodySlot": "Unknown", "Entry": { "MaterialId": 2, "DecalId": 0, "VfxId": 0, "MaterialAnimationId": 0, "AttributeMask": 1023, "SoundId": 0 } } } ] },
                  { "Id": "{{ShineTooId}}", "Name": "Shine too", "Files": { "{{ShineNorm}}": "Extras\\shared\\v01_c0201e0101_top_norm.tex" } }
                ] },
                { "Type": "Single", "Id": "{{BodyId}}", "Name": "Body", "Options": [
                  { "Id": "{{FittedId}}", "Name": "Fitted", "Files": {
                    "{{FitModel}}": "{{J(Fit(FitModel))}}",
                    "{{FitMaterial}}": "{{J(Fit(FitMaterial))}}",
                    "{{FitOther}}": "{{J(Fit(FitOther))}}",
                    "{{FitTexture}}": "{{J(Fit(FitTexture))}}" } }
                ] },
                { "Type": "Single", "Id": "{{GlovesId}}", "Name": "Gloves", "Options": [
                  { "Id": "{{LongId}}", "Name": "Long", "Files": { "{{ShineSwap}}": "{{J($@"Gloves\Long\{ShineSwap.Replace('/', '\\')}")}}" } },
                  { "Id": "{{ShortId}}", "Name": "Short", "Files": { "chara/equipment/e0104/model/c0201e0104_glv.mdl": "Gloves\\Short\\chara\\equipment\\e0104\\model\\c0201e0104_glv.mdl" } }
                ] },
                { "Type": "Imc", "Id": "{{ImcId}}", "Name": "Toggles", "Options": [ { "Name": "Less Glossy" } ] },
                { "Type": "Combining", "Id": "{{CombineId}}", "Name": "Layers", "Options": [ { "Name": "Less Glossy" } ],
                  "Containers": [ {}, { "Files": { "{{ShoMaterial}}": "{{J(Less("Layers", ShoMaterial))}}" } } ] },
                { "Type": "Multi", "Id": "{{PartsId}}", "Name": "Parts (ATR)", "Description": "{{prefix}}atr|{{FitModel}}", "Options": [
                  { "Id": "{{PartsId[..^1]}}1", "Name": "Less Glossy" } ] }
              ]
            }
            """);
    }
}
