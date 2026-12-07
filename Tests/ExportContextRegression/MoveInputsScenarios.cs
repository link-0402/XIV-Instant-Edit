using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows.Studio;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// What a drop in the builder works a move out from, besides meta.json: what a dragged file uses
/// from its option, what the files staying there use, and what is set up here for the target.
/// </summary>
internal static class MoveInputsScenarios
{
    private static readonly OptionRef Shine = new("8d41c2e7-3b90-4f5a-9e16-c07a2b5d4e10", "8d41c2e7-3b90-4f5a-9e16-c07a2b5d4e11");
    private static readonly OptionRef Plain = new("8d41c2e7-3b90-4f5a-9e16-c07a2b5d4e10", "8d41c2e7-3b90-4f5a-9e16-c07a2b5d4e12");

    private const string Model    = "chara/equipment/e0101/model/c0201e0101_top.mdl";
    private const string Material = "chara/equipment/e0101/material/v0001/mt_c0201e0101_top_a.mtrl";
    private const string Texture  = "chara/equipment/e0101/texture/v01_c0201e0101_top_norm.tex";
    private const string Mask     = "chara/equipment/e0101/texture/v01_c0201e0101_top_mask.tex";
    private const string Other    = "chara/equipment/e0101/model/c0101e0101_top.mdl";

    public static void Run()
    {
        AFileTakesWhatItUsesFromItsOption();
        WhatStaysUsesIsFollowedThroughKeptFiles();
        TheDraggedFileIsNotFollowed();
        ADefaultTextureAnotherOptionUsesStays();
        AnEntryOfAnotherModIsNotThisOnes();
        FilesOfYourOwnAndMetadataEditsCount();
        LedgerOriginalsAreRelKeys();
        ClashesAreListedOnce();
    }

    private static ResourceNode Node(string gamePath, OptionRef option, OriginKind origin = OriginKind.ModFile, string? rel = null)
        => new()
        {
            Id       = $"{option.Serialize()}|{gamePath}",
            GamePath = gamePath,
            Kind     = gamePath.EndsWith(".mdl") ? ResourceKind.Model : gamePath.EndsWith(".mtrl") ? ResourceKind.Material : ResourceKind.Texture,
            Origin   = origin,
            Option   = option,
            RelPath  = rel ?? (origin is OriginKind.ModFile or OriginKind.Added ? $"shine/{System.IO.Path.GetFileName(gamePath)}" : string.Empty),
        };

    private static void Link(ResourceNode parent, params ResourceNode[] children)
    {
        foreach (var child in children)
            parent.Children.Add(new ResourceLink(child, null));
    }

    private static void AFileTakesWhatItUsesFromItsOption()
    {
        var model    = Node(Model, Shine);
        var material = Node(Material, Shine);
        var texture  = Node(Texture, Shine);
        var vanilla  = Node(Material, default, OriginKind.Vanilla);
        var mask     = Node(Mask, Shine);
        var elsewhere = Node(Texture, OptionRef.Default);
        Link(model, material, vanilla);
        Link(material, texture, elsewhere, model);   // a loop back up is walked once
        Link(vanilla, mask);

        var uses = MoveInputs.Uses(model);
        Require(uses.SequenceEqual(new[] { material, texture, mask }),
            "a dragged file takes what it uses from its own option, through the game's files too, in tree order");
        Require(!uses.Contains(model) && !uses.Contains(elsewhere) && !uses.Contains(vanilla),
            "neither itself, the game's files nor another option's come along");
        Require(!MoveInputs.Carried(Node(Texture, Shine, OriginKind.Swap), Shine) && !MoveInputs.Carried(Node(Texture, Shine, rel: string.Empty), Shine),
            "a swap or a file without a place in the mod folder is not carried");
    }

    private static void WhatStaysUsesIsFollowedThroughKeptFiles()
    {
        var dragged  = Node(Model, Shine);
        var material = Node(Material, Shine);
        var texture  = Node(Texture, Shine);
        var staying  = Node(Other, Shine);
        var plain    = Node(Other, Plain);
        var plainMask = Node(Mask, Shine);
        Link(dragged, material);
        Link(material, texture);
        Link(staying, material);
        Link(plain, plainMask);   // another option's file: not one staying here

        var used = MoveInputs.UsedByStaying(new[] { dragged, material, texture, staying, plain, plainMask }, dragged, MoveInputs.Uses(dragged));
        Require(used.Contains(PathNormalizer.GamePath(Material)) && used.Contains(PathNormalizer.GamePath(Texture)),
            "a material a staying model also uses counts, and so does its texture, through it");
        Require(!used.Contains(PathNormalizer.GamePath(Model)) && !used.Contains(PathNormalizer.GamePath(Mask)),
            "the dragged file and what only another option uses don't count");
    }

    private static void TheDraggedFileIsNotFollowed()
    {
        var staying  = Node(Model, Shine);
        var dragged  = Node(Material, Shine);
        var texture  = Node(Texture, Shine);
        Link(staying, dragged);
        Link(dragged, texture);

        var used = MoveInputs.UsedByStaying(new[] { staying, dragged, texture }, dragged, MoveInputs.Uses(dragged));
        Require(used.Count == 0, "what a dragged material uses goes with it, though a staying model uses the material");
    }

    private static void ADefaultTextureAnotherOptionUsesStays()
    {
        // The default files' material and texture; Shine's own material has no texture of its own at that path, so it loads the default one.
        var dragged  = Node(Material, OptionRef.Default);
        var texture  = Node(Texture, OptionRef.Default);
        var mask     = Node(Mask, OptionRef.Default);
        var shine    = Node(Material, Shine);
        var shineTop = Node(Model, Shine);
        Link(dragged, texture, mask);
        Link(shine, texture);
        Link(shineTop, dragged);   // Shine's model loads the dragged material too: that goes anyway

        var used = MoveInputs.UsedByStaying(new[] { dragged, texture, mask, shine, shineTop }, dragged, MoveInputs.Uses(dragged));
        Require(used.Contains(PathNormalizer.GamePath(Texture)),
            "a default texture another option's material uses stays in the default files");
        Require(!used.Contains(PathNormalizer.GamePath(Mask)) && !used.Contains(PathNormalizer.GamePath(Material)),
            "what only the dragged default material uses still goes with it");

        var plain = Node(Material, Plain);
        var plainTexture = Node(Texture, Plain);
        var shineModel = Node(Model, Shine);
        Link(plain, plainTexture);
        Link(shineModel, plainTexture);
        Require(MoveInputs.UsedByStaying(new[] { plain, plainTexture, shineModel }, plain, MoveInputs.Uses(plain)).Count == 0,
            "an option's file move doesn't look at what other options use");
    }

    private static void AnEntryOfAnotherModIsNotThisOnes()
    {
        var root = Path.Combine(Path.GetTempPath(), "ie-move-mods");
        var dress = Path.Combine(root, "Dress Mod");
        Require(MoveInputs.SameMod(dress, Path.Combine(root, "dress mod") + Path.DirectorySeparatorChar),
            "an entry of this mod is this mod's, whatever case and trailing slash its folder has");
        Require(!MoveInputs.SameMod(dress, Path.Combine(root, "Ring Mod")) && !MoveInputs.SameMod(string.Empty, dress)
                && !MoveInputs.SameMod(dress, null),
            "an entry of another mod, of none, or with no mod open is refused");
    }
    private static void FilesOfYourOwnAndMetadataEditsCount()
    {
        var sidecar = new StudioProject();
        sidecar.Replacements.Add(new ResourceReplacement { Option = Shine.Serialize(), GamePath = Material.ToUpperInvariant().Replace('/', '\\') });
        sidecar.Replacements.Add(new ResourceReplacement { Option = Shine.Serialize(), GamePath = Texture, Removes = true });
        sidecar.Manipulations.Add(new ManipulationEdit { Option = Shine.Serialize(), Identity = "Eqp|SetId=101|Slot=Body", Removes = true });
        sidecar.Manipulations.Add(new ManipulationEdit { Option = Shine.Serialize(), Identity = "Imc|PrimaryId=101", Json = "{}" });

        Require(MoveInputs.Replaced(sidecar, Shine, Material), "a file of your own counts, whatever case and slashes its path has");
        Require(MoveInputs.Replaced(sidecar, Shine, Texture), "a removal of yours counts");
        Require(MoveInputs.Replaced(sidecar, Shine, "Eqp|SetId=101|Slot=Body") && MoveInputs.Replaced(sidecar, Shine, "Imc|PrimaryId=101"),
            "a metadata edit counts, a removal or one not written yet too");
        Require(!MoveInputs.Replaced(sidecar, Plain, Material) && !MoveInputs.Replaced(sidecar, Shine, Mask)
                && !MoveInputs.Replaced(sidecar, Shine, "Eqp|SetId=102|Slot=Body"),
            "another option's, another path's and another entry's don't");
    }

    private static void LedgerOriginalsAreRelKeys()
    {
        var sidecar = new StudioProject();
        sidecar.Ledger.Files.Add(new LedgerFile { GamePath = Texture, Option = Shine.Serialize(), RelPath = "shine/new.tex", OriginalRelPath = "Shine\\Old.tex" });
        sidecar.Ledger.Files.Add(new LedgerFile { GamePath = Mask, Option = Shine.Serialize(), RelPath = "shine/mask.tex" });
        sidecar.Ledger.Files.Add(new LedgerFile { GamePath = Model, Option = Shine.Serialize(), RelPath = "shine/top.mdl", OriginalRelPath = string.Empty });

        var originals = MoveInputs.LedgerOriginals(sidecar);
        Require(originals.SetEquals(new[] { "shine/old.tex" }), "the ledger's originals are read as rel keys, the lines without one left out");
    }

    private static void ClashesAreListedOnce()
    {
        var listed = MoveInputs.Listed(new[] { Material, Material.Replace('/', '\\').ToUpperInvariant(), "Eqp|SetId=101|Slot=Body", Texture });
        Require(listed.Count == 3, "a path listed for its file and its swap counts once");

        var text = MoveInputs.ClashText("Body › Less Glossy", listed);
        Require(text.Contains(System.IO.Path.GetFileName(Material)) && text.Contains("2 more") && !text.Contains("chara/"),
            "the prompt names the first file and counts the rest");
        Require(MoveInputs.ClashText("Body › Less Glossy", new[] { "Eqp|SetId=101|Slot=Body" }).Contains("Eqp|SetId=101|Slot=Body")
                && !MoveInputs.ClashText("Body › Less Glossy", new[] { Texture }).Contains("more"),
            "a metadata entry is named as it is, and one alone has no count");
    }
}
