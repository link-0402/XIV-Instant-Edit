using System.Globalization;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.FaceAsymmetry;
using InstantEdit.Services.History;
using InstantEdit.Services.PreviewMods;
using InstantEdit.Services.TextureEditor;
using InstantEdit.Ui;
using InstantEdit.Ui.Main;
using InstantEdit.Ui.TextureEditing;
using InstantEdit.Ui.Timeline;
using Lumina.Data.Files;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The window view models: kind filters, search, expansion keys, the status feed, session
/// grouping and the row builders. None of these touch ImGui or Dalamud.
/// </summary>
internal static class UiViewModelScenarios
{
    private static ResourceNode Node(string type, string name, string gamePath, string actualPath,
        ResourceSourceState state = ResourceSourceState.LoadedMod, string? modDirectory = "ModDir",
        ResourceSection section = ResourceSection.Gear, int order = 0, ResourceNode[]? children = null)
        => new()
        {
            Type = type,
            Icon = "",
            Name = name,
            GamePath = gamePath,
            ActualPath = actualPath,
            Children = children ?? [],
            SourceState = state,
            SourceLabel = state == ResourceSourceState.GameData ? "Game data" : "Loaded from: Mod",
            SourceModName = state == ResourceSourceState.LoadedMod ? "Mod" : null,
            SourceModDirectory = state == ResourceSourceState.LoadedMod ? modDirectory : null,
            SlotLabel = "Body",
            ResourceSection = section,
            SortOrder = order,
        };

    public static void Run()
    {
        const string safeModelPath = "chara/equipment/e0001/model/c0101e0001_top.mdl";
        var texture = Node("Tex", "skin_d.tex", "chara/skin_d.tex", @"C:\mods\Mod\skin_d.tex");
        var material = Node("Mtrl", "skin.mtrl", "chara/skin.mtrl", @"C:\mods\Mod\skin.mtrl", children: [texture]);
        var model = Node("Mdl", "body.mdl", safeModelPath, @"C:\mods\Mod\body.mdl", children: [material]);
        var skeleton = Node("Sklb", "skeleton.sklb", "chara/skeleton.sklb", @"C:\mods\Mod\skeleton.sklb");
        var modelView = ResourceViews.FromNode(model);
        var materialView = modelView.Children[0];
        var textureView = materialView.Children[0];
        var skeletonView = ResourceViews.FromNode(skeleton);

        // ---- Kind selection ----
        var kinds = new ResourceKindSelection();
        Require(kinds.IsAll && !kinds.IsFlat && kinds.Admitted == ResourceKinds.Editable,
            "no selection shows every editable kind as a tree");
        Require(kinds.Admits(modelView) && kinds.Admits(materialView) && kinds.Admits(textureView) && !kinds.Admits(skeletonView),
            "the tree view admits models, materials and textures but not skeletons");
        kinds.Set(ResourceKinds.Texture);
        Require(kinds.IsFlat && kinds.Admits(textureView) && !kinds.Admits(modelView) && !kinds.Admits(materialView),
            "a selected kind flattens to that kind only");
        Require(kinds.AdmitsSubtree(modelView) && kinds.AdmitsChild(materialView) && !kinds.AdmitsChild(textureView),
            "subtree and child admission follow the nested texture");
        kinds.Toggle(ResourceKinds.Model);
        Require(kinds.Contains(ResourceKinds.Model) && kinds.Contains(ResourceKinds.Texture) && kinds.Admits(modelView),
            "toggling adds a second kind");
        kinds.Toggle(ResourceKinds.Model);
        kinds.Toggle(ResourceKinds.Texture);
        Require(kinds.IsAll, "removing the last kind returns to the tree view");

        // ---- Texture roles ----
        Require(textureView.TextureRole == TextureRole.Base && modelView.TextureRole == TextureRole.None &&
                materialView.TextureRole == TextureRole.None,
            "only texture rows have a role; a file name ending in _d is a base texture");
        TextureRole Role(string name, string gamePath)
            => ResourceViews.FromNode(Node("Tex", name, gamePath, @"C:\mods\Mod\" + Path.GetFileName(gamePath))).TextureRole;
        Require(Role("g_SamplerNormal", "chara/x_d.tex") == TextureRole.Normal &&
                Role("g_SamplerMask", "chara/x.tex") == TextureRole.Mask &&
                Role("g_SamplerIndex", "chara/x.tex") == TextureRole.Index &&
                Role("g_SamplerDiffuse", "chara/x.tex") == TextureRole.Base &&
                Role("g_SamplerTileNormal", "chara/common/texture/tile_norm_array.tex") == TextureRole.Normal &&
                Role("g_SamplerWrinklesMask", "chara/x.tex") == TextureRole.Mask &&
                Role("g_SamplerSpecular", "chara/x_m.tex") == TextureRole.Other &&
                Role("g_SamplerCatchlight", "chara/common/texture/sphere_d_array.tex") == TextureRole.Other,
            "Penumbra's sampler names decide the role over the file name");
        string Shown(string name) => ResourceViews.FromNode(Node("Tex", name, "chara/x.tex", @"C:\mods\Mod\x.tex")).DisplayName;
        Require(Shown("g_SamplerNormal") == "Normal" && Shown("g_SamplerDiffuse") == "Diffuse" &&
                Shown("g_SamplerMask") == "Mask" && Shown("g_SamplerIndex") == "Index" &&
                Shown("g_SamplerNormal2") == "Second normal" && Shown("g_SamplerWrinklesMask") == "Wrinkles mask" &&
                Shown("g_SamplerTileNormal") == "Tile normal" && Shown("g_SamplerNormal3") == "Normal 3" &&
                Shown("Texture #2") == "Texture #2" && Shown("") == "x.tex",
            "sampler names show as plain names; other names are kept");
        Require(Role("Texture #2", "chara/equipment/e0001/texture/v01_c0101e0001_top_norm.tex") == TextureRole.Normal &&
                Role("Texture 0x1A2B3C4D", "chara/x_mask.tex") == TextureRole.Mask &&
                Role("x_id.tex", "chara/x_id.tex") == TextureRole.Index &&
                Role("x_base.tex", "chara/x_base.tex") == TextureRole.Base &&
                Role("--c0101e0001_top_n.tex", "chara/--c0101e0001_top_n.tex") == TextureRole.Normal &&
                Role("c0101h0001_hir_m.tex", "chara/c0101h0001_hir_m.tex") == TextureRole.Mask &&
                Role("x_s.tex", "chara/x_s.tex") == TextureRole.Other &&
                Role("vfx.atex", "vfx/common/texture/glow.atex") == TextureRole.Other,
            "unnamed samplers and Mod Browser rows fall back to the file-name suffix");
        Require(TextureRoleClassifier.FromUsage("diffuse") == TextureRole.Base &&
                TextureRoleClassifier.FromUsage("index") == TextureRole.Index &&
                TextureRoleClassifier.FromUsage("specular") == TextureRole.Other,
            "material preview usages map onto the same roles");

        // ---- Tree guide lines ----
        var item = new TreeGuide(18, 0, 0, false);
        var middleMaterial = item.Child(last: false);
        var lastMaterial = item.Child(last: true);
        Require(middleMaterial is { Level: 1, Continues: 0 } && lastMaterial.Last,
            "an item's children start the first guide column; nothing continues before it");
        Require(middleMaterial.Child(true).LineContinues(0) && !lastMaterial.Child(true).LineContinues(0),
            "the item's line runs past a material's textures unless that material is its last child");
        var deep = middleMaterial.Child(false).Child(true);
        Require(deep is { Level: 3, Indent: 18 } && deep.LineContinues(0) && deep.LineContinues(1) &&
                !middleMaterial.Child(true).Child(true).LineContinues(1) && !deep.LineContinues(64),
            "each level adds its own continuation bit and keeps the item indent");

        // ---- Search ----
        var search = new ResourceSearch();
        Require(!search.Active && search.Matches(skeletonView), "an empty search matches everything");
        search.Text = "SKIN";
        Require(search.Active && search.Matches(textureView) && search.Matches(modelView) && !search.Matches(skeletonView),
            "search is case-insensitive and bubbles up from descendants");
        search.Text = "zzz";
        Require(!search.Matches(modelView), "changing the text forgets memoised results");
        search.Text = "  ";
        Require(!search.Active, "whitespace clears the search");
        var entity = new OnScreenObject
        {
            ObjectIndex = 2,
            Address = 0x1A2B,
            Name = "Player Name",
            PresentationCategory = ActorPresentationCategory.Player,
            ResourceRoots = [],
        };
        var actor = new ActorView(entity, "Player", "Player Name", [modelView, skeletonView], 2);
        search.Text = "player";
        Require(search.ActorIdentityMatches(actor), "actor identity matches the category or name");
        Require(actor.Header == "Player  ·  Player Name" && actor.Summary == "1 model · 1 texture · 1 material"
                && new ActorView(null, "Mod", "", [], 0).Summary.Length == 0,
            "actor headers and summaries are built once from the rows");

        // ---- Counter ----
        var counter = new ResourceTypeCounter();
        var groups = new[] { ResourceKinds.Editable, ResourceKinds.Model, ResourceKinds.Texture };
        var counts = counter.Count(new List<ActorView> { actor }, groups);
        Require(counts[0] == 3 && counts[1] == 1 && counts[2] == 1, "counts cover the flattened editable rows per kind");
        Require(ReferenceEquals(counts, counter.Count(new List<ActorView> { actor }, groups)),
            "counts are memoised while the actors are unchanged");
        Require(!ReferenceEquals(counts, counter.Count(new List<ActorView> { actor, actor }, groups)),
            "counts recompute when the actors change");

        // ---- Expansion ----
        var expansion = new ExpansionState();
        Require(!expansion.IsExpanded("k", false) && expansion.IsExpanded("k", true),
            "tree rows start collapsed and flat rows start expanded");
        Require(expansion.IsExpanded("k", false, forceExpanded: true), "an active search forces tree rows open");
        expansion.Toggle("k", false, false);
        Require(expansion.IsExpanded("k", false), "toggling a collapsed tree row opens it");
        expansion.Toggle("k", true, false);
        Require(!expansion.IsExpanded("k", false), "toggling again closes it");
        expansion.Toggle("f", true, true);
        Require(!expansion.IsExpanded("f", true), "toggling an expanded flat row closes it");
        expansion.Toggle("f", false, true);
        Require(expansion.IsExpanded("f", true), "and toggling once more reopens it");
        Require(ExpansionState.ActorKey(entity) == "actor:1A2B:2", "actor keys use the hex address and object index");
        Require(ExpansionState.SectionKey("actor:1A2B:2", ResourceSection.Gear) == "actor:1A2B:2:gear"
                && ExpansionState.SectionKey("a", ResourceSection.CharacterFeatures) == "a:features"
                && ExpansionState.SectionKey("a", ResourceSection.Other) == "a:other",
            "section keys keep their historical suffixes");
        Require(ExpansionState.NodeKey("actor:1A2B:2:gear:0", modelView)
                == @"actor:1A2B:2:gear:0:Mdl:body.mdl:" + safeModelPath + @":C:\mods\Mod\body.mdl",
            "node keys are scope, type, name, game path and actual path");
        var blank = ResourceViews.FromNode(Node("", "", "", "a\0b"));
        Require(ExpansionState.NodeKey("s", blank) == "s:Resource:Unnamed resource::ab",
            "node keys fall back for blank fields and strip embedded nulls");

        // ---- Status feed ----
        var now = new DateTimeOffset(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);
        var feed = new StatusFeed(3, () => now);
        var reported = 0;
        feed.Reported += _ => reported++;
        feed.Report(StatusChannel.Models, FeedbackSeverity.Success, "sent");
        feed.Report(StatusChannel.Textures, FeedbackSeverity.Warning, "paused");
        feed.Report(StatusChannel.Models, FeedbackSeverity.Error, "failed");
        Require(feed.Latest(StatusChannel.Models)!.Text == "failed"
                && feed.Latest(StatusChannel.Textures)!.Severity == FeedbackSeverity.Warning
                && feed.Latest(StatusChannel.Animations) is null,
            "the feed keeps the latest entry per channel");
        Require(feed.History().Select(e => e.Text).SequenceEqual(["failed", "paused", "sent"]), "history lists newest first");
        feed.Report(StatusChannel.Models, FeedbackSeverity.Success, "again");
        Require(feed.History().Select(e => e.Text).SequenceEqual(["again", "failed", "paused"]) && feed.History(2).Count == 2,
            "history is bounded by capacity");
        feed.Report(StatusChannel.Models, FeedbackSeverity.Success, "");
        Require(feed.Latest(StatusChannel.Models) is null && feed.History().Count == 3 && reported == 4,
            "an empty report clears the channel without adding history or notifying");
        Parallel.For(0, 1000, i => feed.Report(StatusChannel.Textures, FeedbackSeverity.Success, $"t{i}"));
        Require(feed.History().Count == 3 && feed.Latest(StatusChannel.Textures) is not null, "concurrent reports keep the feed consistent");

        // ---- Session views ----
        var bgra = (uint)TexFile.TextureFormat.B8G8R8A8;
        var bc7 = (uint)TexFile.TextureFormat.BC7;
        var watching = new TextureEditSession { GamePath = "chara/a.tex", ModDirectory = "ModA", Width = 1024, Height = 512, Format = bgra, SavedFormat = bgra, MipMaps = true };
        var paused = watching with { Paused = true, ModDirectory = "ModB" };
        var pending = new TextureEditSession { GamePath = "chara/b.tex", NeedsMod = true, NewModName = "New Tex" };
        var conflict = watching with { Conflict = true, Paused = true, NeedsMod = true };
        var waiting = pending with { Waiting = true };
        Require(SessionViews.StateOf(watching) == SessionState.Watching && SessionViews.StateOf(paused) == SessionState.Paused
                && SessionViews.StateOf(pending) == SessionState.NeedsMod && SessionViews.StateOf(conflict) == SessionState.Conflict
                && SessionViews.StateOf(waiting) == SessionState.Waiting && SessionViews.StateOf(waiting with { Paused = true }) == SessionState.Paused,
            "session state precedence is conflict, paused, waiting, needs mod, watching");
        Require(SessionViews.Caption(watching) == "1024 × 512 · BGRA32 · Mipmaps", "captions list size, format and mipmaps");
        Require(SessionViews.Caption(watching with { SavedFormat = bc7, MipMaps = false }) == "1024 × 512 · BC7 (originally BGRA32) · No mipmaps",
            "captions mention the original format when it changed");
        Require(SessionViews.DestinationLine(pending) == "First save creates mod: New Tex", "pending sessions describe the mod they will create");
        var grouped = SessionViews.Group([watching, pending, paused, watching with { GamePath = "chara/c.tex" }]);
        Require(grouped.Select(g => g.Group).SequenceEqual(["ModA", "New Tex", "ModB"]) && grouped[0].Sessions.Count == 2,
            "sessions group by target mod in first-seen order");

        // ---- Safety gates, display names, section roots ----
        Require(ResourceViews.IsSafeModel(modelView), "a rooted mod model with a directory is editable");
        Require(ResourceViews.IsSafeModel(ResourceViews.FromNode(Node("Mdl", "v", safeModelPath, safeModelPath, ResourceSourceState.GameData))),
            "a vanilla model with a game path is editable");
        Require(!ResourceViews.IsSafeModel(ResourceViews.FromNode(Node("Mdl", "x", safeModelPath, @"C:\other\x.mdl", ResourceSourceState.ExternalResolvedFile))),
            "externally resolved models are not editable");
        Require(!ResourceViews.IsSafeModel(textureView)
                && !ResourceViews.IsSafeModel(ResourceViews.FromNode(Node("Mdl", "m", safeModelPath, @"C:\mods\Mod\m.mdl", ResourceSourceState.LoadedMod, modDirectory: null))),
            "textures and mod models without a directory are not editable");
        Require(textureView.DisplayName == "skin_d.tex"
                && ResourceViews.FromNode(Node("Tex", "", "", @"C:\mods\Mod\named.tex")).DisplayName == "named.tex",
            "display names fall back to the file name");
        var gearLate = ResourceViews.FromNode(Node("Mdl", "g1", "chara/g1.mdl", @"C:\g1.mdl", section: ResourceSection.Gear, order: 5));
        var gearEarly = ResourceViews.FromNode(Node("Mdl", "g0", "chara/g0.mdl", @"C:\g0.mdl", section: ResourceSection.Gear, order: 1));
        var face = ResourceViews.FromNode(Node("Mdl", "f", "chara/f.mdl", @"C:\f.mdl", section: ResourceSection.CharacterFeatures));
        var sectioned = new ActorView(null, "Player", "P", [gearLate, face, gearEarly], 0);
        Require(sectioned.RootsInSection(ResourceSection.Gear).Select(r => r.Name).SequenceEqual(["g0", "g1"])
                && sectioned.RootsInSection(ResourceSection.CharacterFeatures).Count == 1
                && sectioned.RootsInSection(ResourceSection.Other).Count == 0,
            "section roots are grouped and ordered once per view");
    }

    /// <summary> On Screen lists the body materials gear shares once, under Body Features, not under each model. </summary>
    /// <summary>A new builder item's EQP default: every slot shows everything and hides nothing; a top keeps breast physics on.</summary>
    public static void RunEqpShowAll()
    {
        const ulong otherBits = 0xA5A5_A5A5_A5A5_A5A5ul;
        foreach (var slot in new[] { InstantEdit.Studio.Models.EquipSlot.Body, InstantEdit.Studio.Models.EquipSlot.Legs,
                     InstantEdit.Studio.Models.EquipSlot.Hands, InstantEdit.Studio.Models.EquipSlot.Feet, InstantEdit.Studio.Models.EquipSlot.Head })
        {
            var mask = InstantEdit.Studio.Models.EqpInfo.Mask(slot);
            foreach (var start in new[] { 0ul, ulong.MaxValue, otherBits })
            {
                var result = InstantEdit.Studio.Models.EqpInfo.ShowAll(slot, start);
                Check((result & ~mask) == (start & ~mask), $"{slot}: other slots' bytes stay");
                foreach (var flag in InstantEdit.Studio.Models.EqpInfo.Flags(slot))
                {
                    bool on = (result & flag.Bit) != 0;
                    if (flag.Label.StartsWith("Hide", StringComparison.Ordinal) || flag.Label == "Disable breast physics")
                        Check(!on, $"{slot}: {flag.Label} off");
                    else if (flag.Label.StartsWith("Show", StringComparison.Ordinal) || flag.Label == "Enabled")
                        Check(on, $"{slot}: {flag.Label} on");
                    else
                        Check(on == ((start & flag.Bit) != 0), $"{slot}: {flag.Label} kept");
                }
            }
        }
        Check(InstantEdit.Studio.Models.EqpInfo.ShowAll(InstantEdit.Studio.Models.EquipSlot.Neck, 123ul) == 123ul, "accessories unchanged");
    }

    /// <summary>The Show-all a new builder item starts with is written only once the item has work; an EQP the user set always is.</summary>
    public static void RunEqpDefaultWrite()
    {
        const ulong vanilla = 0x0000_3FE0_0000_00FEul;
        var all = InstantEdit.Studio.Models.EqpInfo.ShowAll(InstantEdit.Studio.Models.EquipSlot.Body, vanilla);
        var fresh = new InstantEdit.Studio.Models.ItemMeta { EqpEntry = all, EqpIsDefault = true };
        Check(all != vanilla && fresh.EqpToBuild(vanilla, hasWork: false) == null, "an untouched item with no set-up writes no EQP");
        Check(fresh.EqpToBuild(vanilla, hasWork: true) == all, "an item with work writes the Show-all default");
        Check(fresh.Clone().EqpIsDefault && fresh.Clone().EqpToBuild(vanilla, hasWork: false) == null, "a copy of the item's metadata stays the default");

        var edited = fresh.Clone();
        edited.SetEqp(all & ~0x0100ul);
        Check(!edited.EqpIsDefault && edited.EqpToBuild(vanilla, hasWork: false) == (all & ~0x0100ul),
            "an EQP the user changed is written for an item with no other set-up");
        var kept = fresh.Clone();
        kept.SetEqp(all);
        Check(kept.EqpToBuild(vanilla, hasWork: false) == all, "a user edit back to Show-all is still written");
        var reset = fresh.Clone();
        reset.SetEqp(null);
        Check(reset.EqpEntry == null && !reset.EqpIsDefault && reset.EqpToBuild(vanilla, hasWork: true) == null, "Reset to vanilla writes nothing");
        Check(new InstantEdit.Studio.Models.ItemMeta { EqpEntry = vanilla }.EqpToBuild(vanilla, hasWork: true) == null, "an entry equal to the game's writes nothing");
    }

    public static void RunBodyFeatures()
    {
        const string bibo = "chara/human/c0201/obj/body/b0001/material/v0001/mt_c0201b0001_bibo.mtrl";
        const string pube = "chara/human/c0201/obj/body/b0001/material/v0001/mt_c0201b0001_bibopube.mtrl";
        ResourceNode Skin(string gamePath, string file)
            => Node("Mtrl", "Skin", gamePath, file, children: [Node("Tex", "skin_base.tex", "chara/x/skin_base.tex", @"C:\mods\Skin\skin_base.tex")]);
        var top = Node("Mdl", "Robe", "chara/equipment/e0039/model/c0201e0039_top.mdl", @"C:\mods\Mod\top.mdl", order: 1, children:
        [
            Skin(bibo, @"C:\mods\Skin\bibo.mtrl"),
            Node("Mtrl", "Material #2", "chara/equipment/e0039/material/v0001/mt_c0201e0039_top_shirt.mtrl", @"C:\mods\Mod\shirt.mtrl"),
        ]);
        var legs = Node("Mdl", "Culottes", "chara/equipment/e0039/model/c0201e0039_dwn.mdl", @"C:\mods\Mod\dwn.mdl", order: 3, children:
        [
            Skin(bibo, @"C:\mods\Skin\bibo.mtrl"),
            Skin(pube, @"C:\mods\Skin\pube.mtrl"),
            Node("Mtrl", "Material #3", "chara/equipment/e0039/material/v0001/mt_c0201e0039_dwn_skirt.mtrl", @"C:\mods\Mod\skirt.mtrl"),
        ]);
        // A vanilla body model with hidden game files leaves its modded skin material as a root of its own.
        var loose = Skin(bibo, @"C:\mods\Skin\bibo.mtrl") with { ResourceSection = ResourceSection.Other };
        var face = Node("Mdl", "Face", "chara/human/c0201/obj/face/f0001/model/c0201f0001_fac.mdl", @"C:\mods\Face\fac.mdl",
            section: ResourceSection.CharacterFeatures, children:
            [Node("Mtrl", "Face", "chara/human/c0201/obj/face/f0001/material/mt_c0201f0001_fac_a.mtrl", @"C:\mods\Face\fac_a.mtrl")]);

        var byModel = new[] { top, legs, loose, face }.Select(ResourceViews.FromNode).ToList();
        var grouped = ResourceViews.GroupBodyFeatures(byModel);
        var group = grouped.SingleOrDefault(ResourceViews.IsGroup);
        Require(group is { SectionValue: ResourceSection.CharacterFeatures, DisplayName: ResourceViews.BodyFeaturesLabel },
            "body materials gather under one Body features row in Character features");
        Require(group!.Children.Select(c => c.GamePath).SequenceEqual([bibo, pube]) && group.Children.All(c => c.Children.Count == 1),
            "each body material is listed once, with its textures");
        Require(grouped.Where(r => !ResourceViews.IsGroup(r)).SelectMany(r => r.Flattened).All(r => !ResourceViews.IsBodyMaterial(r)),
            "no model or section keeps a body material");
        var groupedTop = grouped.Single(r => r.GamePath == top.GamePath);
        Require(groupedTop.Children.Count == 1 && (groupedTop.DescendantKinds & ResourceKinds.Texture) == 0,
            "a model keeps its own materials, and its kinds follow its remaining rows");
        Require(grouped.Single(r => r.GamePath == face.GamePath).Children.Count == 1,
            "face materials stay with the face");
        Require(byModel[0].Children.Count == 2,
            "the by-model roots, which find a material's models, are left as they were");
        var gearOnly = new[] { Node("Mdl", "Ring", "chara/accessory/a0001/model/c0201a0001_rir.mdl", @"C:\mods\Mod\rir.mdl") }
            .Select(ResourceViews.FromNode).ToList();
        Require(ReferenceEquals(ResourceViews.GroupBodyFeatures(gearOnly), gearOnly),
            "without body materials there is no Body features row");
    }

    /// <summary> The Make face asymmetric card: its state from the service's, and its face and apply lines. </summary>
    public static void RunFaceAsymmetry()
    {
        var ready = new FaceCheck(FaceCheckKind.Ready, "", null);
        var asymmetric = new FaceCheck(FaceCheckKind.Asymmetric, "", null);
        var unsupported = new FaceCheck(FaceCheckKind.Unsupported, "", null);
        Require(FaceAsymmetryView.State(false, true, asymmetric, true, true) == FaceCardState.NoFace, "no face wins over everything");
        Require(FaceAsymmetryView.State(true, false, null, false, false) == FaceCardState.Ready, "a face never checked is ready");
        Require(FaceAsymmetryView.State(true, false, ready, false, false) == FaceCardState.Ready, "a face checked ready without a preview is ready");
        Require(FaceAsymmetryView.State(true, true, asymmetric, true, true) == FaceCardState.Working, "a running step wins over the preview and the check");
        Require(FaceAsymmetryView.State(true, false, asymmetric, false, false) == FaceCardState.Asymmetric, "an asymmetric check shows as asymmetric");
        Require(FaceAsymmetryView.State(true, false, unsupported, false, false) == FaceCardState.Unsupported, "a refused check shows as unsupported");
        Require(FaceAsymmetryView.State(true, false, unsupported, true, false) == FaceCardState.Preview, "the preview wins over the last check");
        Require(FaceAsymmetryView.State(true, false, ready, true, true) == FaceCardState.ConfirmApply, "confirming with a preview asks to apply");
        Require(FaceAsymmetryView.State(true, false, ready, false, true) == FaceCardState.Ready, "confirming needs a preview");
        Require(FaceAsymmetryView.UnsupportedLine(unsupported) == FaceAsymmetryView.UnsupportedDefault &&
                FaceAsymmetryView.UnsupportedLine(new FaceCheck(FaceCheckKind.Unsupported, "The face has no main face material.", null)) == "The face has no main face material.",
            "a refusal shows its reason, else the default line");

        const string modelPath = "chara/human/c0801/obj/face/f0002/model/c0801f0002_fac.mdl";
        Require(FaceAsymmetryView.FaceLine(modelPath, "Face Mod") == "c0801 f0002 face · Face Mod" &&
                FaceAsymmetryView.FaceLine("/Chara\\Human\\c1401\\obj\\face\\f0101\\model\\c1401f0101_fac.mdl", null) == "c1401 f0101 face · game data",
            "the face line names the race, the face and the model's mod or game data");
        var faceNode = Node("Mdl", "Face", modelPath, @"C:\mods\Face Mod\fac.mdl", section: ResourceSection.CharacterFeatures);
        var tree = new[] { Node("Mdl", "Top", "chara/equipment/e0001/model/c0801e0001_top.mdl", @"C:\mods\Mod\top.mdl"),
            Node("Mdl", "Human", "chara/human/c0801/obj/body/b0001/model/c0801b0001_top.mdl", @"C:\mods\Mod\b.mdl", children: [faceNode]) };
        Require(ReferenceEquals(FaceAsymmetryPlanner.FaceNode(tree), faceNode) && FaceAsymmetryPlanner.FaceNode([tree[0]]) is null,
            "the face model is found anywhere in the tree, and only a face model");

        // The card shows a check or error only for the face it belongs to.
        const string drawnFile = @"C:\mods\Face Mod\fac.mdl";
        var checkedFace = new FaceKey(modelPath, drawnFile);
        Require(FaceAsymmetryView.ForFace(checkedFace, "/" + modelPath.ToUpperInvariant(), drawnFile.ToLowerInvariant()),
            "a result shows for the face it checked, its game path and file compared as paths");
        Require(!FaceAsymmetryView.ForFace(checkedFace, modelPath, @"C:\mods\Other Face Mod\fac.mdl"),
            "a result doesn't show for another file at the same game path (another face mod)");
        Require(!FaceAsymmetryView.ForFace(checkedFace, "chara/human/c0801/obj/face/f0003/model/c0801f0003_fac.mdl", drawnFile),
            "a result doesn't show for another face");
        Require(!FaceAsymmetryView.ForFace(checkedFace, null, null), "a result doesn't show while no face is drawn");
        Require(FaceAsymmetryView.ForFace(new FaceKey(modelPath, null), modelPath, @"C:\Penumbra\IE - Face Asymmetry Preview\fac.mdl"),
            "a preview's result shows for any file at its model's game path");
        Require(FaceAsymmetryView.ForFace(null, modelPath, drawnFile) && FaceAsymmetryView.ForFace(null, null, null),
            "a result whose face isn't known shows for any face");

        const string materialPath = "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl";
        PreviewSource Mod(string gamePath, string mod = "Face Mod") => new()
        {
            GamePath = gamePath, ActualPath = @"C:\mods\" + mod + @"\" + gamePath.Replace('/', '\\'), State = ResourceSourceState.LoadedMod,
            ModName = mod, ModDirectory = mod, RelativePath = gamePath, Sha256 = "AB",
        };
        PreviewSource Game(string gamePath) => new() { GamePath = gamePath, ActualPath = gamePath, State = ResourceSourceState.GameData, Sha256 = "AB" };
        PreviewModFile Record(string kind, string gamePath, PreviewSource source, bool newFile) => new()
        {
            Kind = kind, GamePath = gamePath, PreviewRelativePath = "Files/" + gamePath, PreviewSha256 = "CD", Source = source, NewFile = newFile,
        };
        // The model's and material's records (each with its source and whether it is a new file there), then the textures beside the texture anchor.
        PreviewMod Preview((PreviewSource Source, bool NewFile) model, (PreviewSource Source, bool NewFile) material, PreviewSource textures, int textureCount) => new()
        {
            Id = Guid.Parse("5b7c1d2e-8f43-4a61-9e0b-3c2d4f6a7b81"), ModDirectory = "IE - Face Asymmetry Preview", ModIdentifier = Guid.Parse("a3e9f0c4-2b6d-4e18-8c7a-91d05f3b2e64"),
            CollectionId = Guid.Parse("e1f4a8b2-6c3d-4f97-a05e-7d2b9c1e4f30"), CollectionName = "Test Collection", ActorName = "Test Player", ObjectIndex = 0,
            Created = DateTimeOffset.UnixEpoch,
            Files =
            [
                Record(FaceAsymmetryPlanner.ModelKind, modelPath, model.Source, model.NewFile),
                Record(FaceAsymmetryPlanner.MaterialKind, materialPath, material.Source, material.NewFile),
                .. new[] { "base", "norm", "mask" }.Take(textureCount)
                    .Select(t => Record("face texture", $"chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_{t}_asym.tex", textures, true)),
            ],
        };
        string Lines(PreviewMod preview) => string.Join(" | ", FaceAsymmetryView.ApplyLines(preview));

        // As the planner's records come for a mod model with a game-data material: the model is written in place, the material and the textures are added beside it.
        var modModel = Preview((Mod(modelPath), false), (Mod(modelPath), true), Mod(modelPath), 3);
        Require(FaceAsymmetryView.ApplyLines(modModel).SequenceEqual(["Face Mod: writes the face model and adds the face material", "Face Mod: adds 3 new textures"]),
            $"a mod model takes its game-data material and the new textures (got {Lines(modModel)})");
        var sameMod = Preview((Mod(modelPath), false), (Mod(materialPath), false), Mod(materialPath), 3);
        Require(FaceAsymmetryView.ApplyLines(sameMod).SequenceEqual(["Face Mod: writes the face model and material", "Face Mod: adds 3 new textures"]),
            $"a mod's own model and material are both written (got {Lines(sameMod)})");
        var otherMod = Preview((Mod(modelPath), false), (Mod(materialPath, "Skin Mod"), false), Mod(materialPath, "Skin Mod"), 1);
        Require(FaceAsymmetryView.ApplyLines(otherMod).SequenceEqual(["Face Mod: writes the face model", "Skin Mod: writes the face material", "Skin Mod: adds 1 new texture"]),
            $"a material from another mod gets a line of its own, with its one new texture (got {Lines(otherMod)})");
        var vanillaModel = Preview((Mod(materialPath, "Skin Mod"), true), (Mod(materialPath, "Skin Mod"), false), Mod(materialPath, "Skin Mod"), 3);
        Require(FaceAsymmetryView.ApplyLines(vanillaModel).SequenceEqual(["Skin Mod: writes the face material and adds the face model", "Skin Mod: adds 3 new textures"]),
            $"a game-data model is added beside the mod's material (got {Lines(vanillaModel)})");
        var gameData = Preview((Game(modelPath), false), (Game(materialPath), false), Game(materialPath), 3);
        Require(FaceAsymmetryView.ApplyLines(gameData).SequenceEqual(["Game data: goes into IE - Face Asymmetry"]),
            "an all game-data face goes into the new mod");
        // A face already split: its model and material stay as they are, the textures are mirrored over their own files.
        var splitFace = Preview((Mod(modelPath), false), (Mod(materialPath, "Skin Mod"), false), Mod(materialPath, "Skin Mod"), 0) with
        {
            Files =
            [
                Record(FaceAsymmetryPlanner.ModelKind, modelPath, Mod(modelPath), false) with { PreviewSha256 = "AB" },
                Record(FaceAsymmetryPlanner.MaterialKind, materialPath, Mod(materialPath, "Skin Mod"), false) with { PreviewSha256 = "AB" },
                .. new[] { "base", "norm", "mask" }.Select(t => $"chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_{t}_asym.tex")
                    .Select(path => Record("face texture", path, Mod(path, "Skin Mod"), false)),
            ],
        };
        Require(FaceAsymmetryView.ApplyLines(splitFace).SequenceEqual(["Skin Mod: writes 3 textures"]),
            $"unchanged files are left out and textures mirrored in place are written (got {Lines(splitFace)})");
        // Brows and lashes: their material joins the model's line, their textures the count.
        const string browsPath = "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_etc_a.mtrl";
        var browsOnly = splitFace with
        {
            Files =
            [
                Record(FaceAsymmetryPlanner.ModelKind, modelPath, Mod(modelPath), false),
                Record(FaceAsymmetryPlanner.BrowsMaterialKind, browsPath, Mod(modelPath), true),
                .. new[] { "norm", "mask" }.Select(t => Record("brows texture", $"chara/human/c0801/obj/face/f0002/texture/c0801f0002_etc_{t}_asym.tex", Mod(modelPath), true)),
            ],
        };
        Require(FaceAsymmetryView.ApplyLines(browsOnly).SequenceEqual(["Face Mod: writes the face model and adds the brows material", "Face Mod: adds 2 new textures"]),
            $"a brows material is named beside the model (got {Lines(browsOnly)})");
        var withBrows = modModel with { Files = [.. modModel.Files, Record(FaceAsymmetryPlanner.BrowsMaterialKind, browsPath, Mod(browsPath), false)] };
        Require(FaceAsymmetryView.ApplyLines(withBrows).SequenceEqual(["Face Mod: writes the face model and the brows material and adds the face material", "Face Mod: adds 3 new textures"]),
            $"a mod's own brows material is written with the model (got {Lines(withBrows)})");
        // A check shows only for the parts ticked now.
        var skinCheck = new FaceCheckResult(asymmetric, null, FaceParts.Skin);
        Require(FaceAsymmetryView.Parts(true, false) == FaceParts.Skin && FaceAsymmetryView.Parts(true, true) == (FaceParts.Skin | FaceParts.Brows) &&
                FaceAsymmetryView.Parts(false, false) == FaceParts.None, "the ticks make the parts");
        Require(FaceAsymmetryView.ShowsCheck(skinCheck, FaceParts.Skin, modelPath, drawnFile) &&
                !FaceAsymmetryView.ShowsCheck(skinCheck, FaceParts.Skin | FaceParts.Brows, modelPath, drawnFile),
            "a check of the skin alone isn't shown once the brows are ticked too");
        Require(!FaceAsymmetryView.ShowsCheck(new FaceCheckResult(asymmetric, checkedFace, FaceParts.Skin), FaceParts.Skin, modelPath, @"C:\mods\Other Face Mod\fac.mdl"),
            "a check of another face isn't shown whatever is ticked");
        Require(FaceAsymmetryView.PreviewLine(modModel) == "Preview mod IE - Face Asymmetry Preview is active in Test Collection.",
            "the banner names the preview mod and its collection");
    }

    /// <summary> The Timeline's key map: every row filled in, and the keys that work on the posed character marked so. </summary>
    public static void RunTimelineKeyMap()
    {
        var rows = InstantEdit.Ui.Timeline.TimelineKeyMap.Sections.SelectMany(section => section.Rows).ToList();
        Require(InstantEdit.Ui.Timeline.TimelineKeyMap.Sections.All(section => section.Heading.Length > 0 && section.Rows.Length > 0) &&
                rows.All(row => row.Keys.Length > 0 && row.Action.Length > 0),
            "key map: every section and row names its keys and what they do");
        Require(rows.All(row => !row.Keys.Contains("...") && !row.Action.Contains("...") && !row.Keys.Contains('…') && !row.Action.Contains('…')),
            "key map: no ellipsis reaches the game font");
        string[] character = ["Space", "Left / Right", "Shift+Left / Right"];
        Require(character.All(keys => rows.Any(row => row.Keys == keys && row.Place == InstantEdit.Ui.Timeline.KeyMapPlace.Everywhere)),
            "key map: the keys that work on the posed character read Everywhere");
        Require(!rows.Any(row => row.Keys is "F" or "G") && rows.Any(row => row.Keys == "Shift+F" && row.Action == "Fit"),
            "key map: F and G pick no gizmo and Shift+F fits");
    }

    /// <summary> An open mod's window: what the centre shows for the item or file picked on the left, and the read-only scope. </summary>
    public static void RunLiveFocus()
    {
        const string setRoot = "set:chara/equipment/e6000";
        var top = new InstantEdit.Studio.Models.PortItem(new InstantEdit.Studio.Models.GearSubject(
            new InstantEdit.Studio.Services.GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = InstantEdit.Studio.Models.EquipSlot.Body }));
        var empty = InstantEdit.Studio.Services.Project.ModItems.Empty;
        var read = empty with
        {
            Items = [top],
            RootsByItem = new Dictionary<uint, IReadOnlyList<string>> { [top.Key] = [setRoot] },
        };
        var gone = empty;

        var focus = new InstantEdit.Studio.Windows.Studio.LiveFocus();
        var cleared = focus.Track(top.Key, null, read);
        Require(focus.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.ItemSetUp && focus.Item == top.Key && !focus.Files
                && cleared == InstantEdit.Studio.Windows.Studio.LiveClear.Root,
            "live focus: picking an item shows its set-up and lets go of the file picked before");

        // The Files half: the whole mod, whatever is picked on the left. A file picked there is its own pick.
        focus.Files = true;
        focus.File = "file|top.mdl";
        cleared = focus.Track(top.Key, null, read);
        Require(focus.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.Files && focus.Item == top.Key && focus.File == "file|top.mdl"
                && cleared == InstantEdit.Studio.Windows.Studio.LiveClear.None,
            "live focus: the Files half keeps the item picked, and a file picked there changes neither pick on the left");

        cleared = focus.Track(top.Key, "file:sound/fake.scd", read);
        Require(focus.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.Files && focus.Item == 0 && focus.File == "file|top.mdl"
                && cleared == InstantEdit.Studio.Windows.Studio.LiveClear.Item,
            "live focus: picking an entry on the left lets go of the item and stays on Files");
        cleared = focus.Track(0, "file:sound/fake.scd", read);
        Require(focus.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.Files && cleared == InstantEdit.Studio.Windows.Studio.LiveClear.None,
            "live focus: nothing more is let go while the picks stay");

        cleared = focus.Track(top.Key, "file:sound/fake.scd", read);
        Require(focus.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.Files && focus.Item == top.Key
                && cleared == InstantEdit.Studio.Windows.Studio.LiveClear.Root,
            "live focus: picking an item again lets go of the entry and stays on Files");
        focus.Files = false;
        Require(focus.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.ItemSetUp, "live focus: back on Set-up the picked item's set-up shows");

        focus.Track(top.Key, null, read);
        cleared = focus.Track(top.Key, setRoot, read);
        Require(focus.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.Root && focus.Item == 0
                && cleared == InstantEdit.Studio.Windows.Studio.LiveClear.Item,
            "live focus: picking an entry shows that entry and lets go of the item, also one the item is made of");

        var again = new InstantEdit.Studio.Windows.Studio.LiveFocus();
        again.Track(top.Key, null, read);
        cleared = again.Track(top.Key, null, gone);
        Require(again.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.Root && again.Item == 0
                && cleared == InstantEdit.Studio.Windows.Studio.LiveClear.Item,
            "live focus: an item the mod no longer has is let go");

        var files = new InstantEdit.Studio.Windows.Studio.LiveFocus { Files = true };
        files.Track(top.Key, null, read);
        cleared = files.Track(top.Key, null, gone);
        Require(files.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.Files && files.Item == 0
                && cleared == InstantEdit.Studio.Windows.Studio.LiveClear.Item,
            "live focus: on Files too, and Files stays");

        // An option picked on the left: Set-up shows what it changes in the items, Files every file of the mod as for any pick.
        const string optionRoot = "option:colour/red";
        var option = new InstantEdit.Studio.Windows.Studio.LiveFocus();
        option.Track(0, optionRoot, read);
        option.OptionPicked = true;
        Require(option.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.OptionSetUp, "live focus: an option opens on what it changes in the items");
        option.Files = true;
        Require(option.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.Files, "live focus: its Files half shows every file of the mod");
        option.Files = false;
        cleared = option.Track(InstantEdit.Studio.Windows.Studio.LiveFocus.PickedItem(top.Key, "colour/red"), optionRoot, read);
        Require(option.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.OptionSetUp && option.Item == 0
                && cleared == InstantEdit.Studio.Windows.Studio.LiveClear.None,
            "live focus: a part picked in the option's view keeps the option picked and its view on");
        cleared = option.Track(InstantEdit.Studio.Windows.Studio.LiveFocus.PickedItem(top.Key, null), optionRoot, read);
        Require(option.Canvas == InstantEdit.Studio.Windows.Studio.LiveCanvas.ItemSetUp && option.Item == top.Key
                && cleared == InstantEdit.Studio.Windows.Studio.LiveClear.Root,
            "live focus: the item picked itself shows its set-up and lets go of the option");

        bool before = InstantEdit.Studio.Windows.UI.ReadOnlyUi.Active;
        bool inner, afterInner;
        using (InstantEdit.Studio.Windows.UI.ReadOnlyUi.Begin())
        {
            using (InstantEdit.Studio.Windows.UI.ReadOnlyUi.Begin())
                inner = InstantEdit.Studio.Windows.UI.ReadOnlyUi.Active;
            afterInner = InstantEdit.Studio.Windows.UI.ReadOnlyUi.Active;
        }
        Require(!before && inner && afterInner && !InstantEdit.Studio.Windows.UI.ReadOnlyUi.Active,
            "read-only scopes nest: the outer one still holds after the inner one ends");
    }

    /// <summary> A face edited over the body's build, which plays on under it (ruling 2026-11-29). </summary>
    public static void RunUnderlay()
    {
        Require(UnderlayRules.CanHandOver(true, false, true, false, false, false, false),
            "underlay: a body build that plays can be handed over");
        Require(!UnderlayRules.CanHandOver(false, false, true, false, false, false, false) &&
                !UnderlayRules.CanHandOver(true, true, true, false, false, false, false) &&
                !UnderlayRules.CanHandOver(true, false, false, false, false, false, false) &&
                !UnderlayRules.CanHandOver(true, false, true, true, false, false, false),
            "underlay: nothing shown, a face's build, no build kept or a build running hands nothing over");
        Require(UnderlayRules.CanHandOver(true, false, true, false, true, true, false) &&
                !UnderlayRules.CanHandOver(true, false, true, false, true, false, false) &&
                !UnderlayRules.CanHandOver(true, false, true, false, true, true, true),
            "underlay: Live over the build hands it over; Live on the clip's own file or with looks of its own doesn't");
        Require(UnderlayRules.HandsOver(true, false) && UnderlayRules.HandsOver(false, true) && !UnderlayRules.HandsOver(false, false),
            "underlay: a face opening hands over a build that can be, or one already under a face; else it stops");
        Require(UnderlayRules.BuildsFirst(false, false, true) && !UnderlayRules.BuildsFirst(true, false, true) &&
                !UnderlayRules.BuildsFirst(false, true, true) && !UnderlayRules.BuildsFirst(false, false, false),
            "underlay: Edit face under Live on the clip's own file builds the body first; a build to hand over, or none and no Live, doesn't");
        Require(UnderlayRules.Waits(true, true) == UnderlayRules.FaceWait.Open && UnderlayRules.Waits(false, true) == UnderlayRules.FaceWait.Wait &&
                UnderlayRules.Waits(false, false) == UnderlayRules.FaceWait.Cancel,
            "underlay: the face waits while the body builds, opens once it plays, and is let go when the build ends without playing");
        Require(UnderlayRules.MemberIsBody(true, true, true) && !UnderlayRules.MemberIsBody(false, true, true) &&
                !UnderlayRules.MemberIsBody(true, false, true) && !UnderlayRules.MemberIsBody(true, true, false),
            "underlay: in the play group a face over the body's build plays on the body's time; a body, a face alone or one out of the group on its own");
        // ---- Save to Library: All races ----
        Require(LibrarySaveRules.Tooltip(true, "My Faces", false, "cfxf_grin", true) != LibrarySaveRules.Tooltip(true, "My Faces", false, "cfxf_grin") &&
                LibrarySaveRules.Tooltip(false, "My Faces", true, "cfxf_grin", true) != LibrarySaveRules.Tooltip(false, "My Faces", true, "cfxf_grin") &&
                LibrarySaveRules.Tooltip(true, "My Faces", false, "cfxf_grin", true).Contains("cfxf_grin"),
            "library save: Save's tooltip says when All races is ticked");
        Require(LibrarySaveRules.Races(null, false) == (null, null) && LibrarySaveRules.Races(null, true) == (null, null),
            "library save: without All races the message adds nothing");
        Require(LibrarySaveRules.Races(12, false) is ({ } twelve, null) && LibrarySaveRules.Races(1, false) is ({ } one, null) && twelve != one &&
                LibrarySaveRules.Races(12, true) is ({ }, { }),
            "library save: All races says how many other faces got it, and when some races got none");
        Require(LibrarySaveRules.Races(0, true) is (null, { }) && LibrarySaveRules.Races(0, false) == (null, null),
            "library save: All races with no other face saved says only that some races got none");
        Require(LibrarySaveRules.FaceRacesWhy(false) == null && LibrarySaveRules.FaceRacesWhy(true) is { Length: > 0 },
            "face save: one All races for every Save to choice, greyed only for a face loaded as another race's");
        Require(LibrarySaveRules.ShowsRaceList(false, true) && !LibrarySaveRules.ShowsRaceList(true, true) && !LibrarySaveRules.ShowsRaceList(false, false),
            "face save: All races never shows the body's race list for a face");
        Require(LibrarySaveRules.HasChange(false, false, false, false, true) && !LibrarySaveRules.HasChange(false, false, false, false, false) &&
                LibrarySaveRules.HasChange(true, false, false, false, false) && LibrarySaveRules.HasChange(false, false, false, true, false),
            "face save: an unedited face with All races on can be saved for every race; with nothing else to write, nothing changed");
        Require(!LibrarySaveRules.FaceRacesTooltip.Contains("...") && !LibrarySaveRules.FaceRacesTooltip.Contains('…'),
            "face save: the All races tooltip has no ellipsis");
        Require(UnderlayRules.Parks(true, false, true, true) && UnderlayRules.Parks(false, true, false, true) &&
                !UnderlayRules.Parks(false, true, true, true) && !UnderlayRules.Parks(true, false, true, false) && !UnderlayRules.Parks(false, false, false, true),
            "underlay: an expression opening sets the body clip aside, or swaps a clean face over it; a dirty face or a body clip still asks");
        Require(UnderlayRules.KeepsPlaying(true, true, false, false, false, false) && UnderlayRules.KeepsPlaying(true, true, false, false, true, true) &&
                !UnderlayRules.KeepsPlaying(true, true, false, false, true, false) && !UnderlayRules.KeepsPlaying(true, false, false, false, false, true) &&
                !UnderlayRules.KeepsPlaying(true, true, true, false, false, true) && !UnderlayRules.KeepsPlaying(false, true, false, false, false, true),
            "underlay: a clip opening keeps what plays, also while a handed-over body's mod still comes down");
        Require(UnderlayRules.Note(null, true, false, false) == null && UnderlayRules.Note("Idle", true, true, false) == "Idle" + UnderlayRules.UnderFace &&
                UnderlayRules.Note("Idle", false, false, false) == UnderlayRules.PlaysOn && UnderlayRules.Note("Idle", false, true, false) == null &&
                UnderlayRules.Note("Idle", false, false, true) == null,
            "underlay: the note names the clip under a face, says it plays on after Back, and goes once the body's own preview runs");
        Require(!UnderlayRules.UnderFace.Contains("...", StringComparison.Ordinal) && !UnderlayRules.PlaysOn.Contains('…'),
            "underlay: the notes have no ellipsis");
    }

    /// <summary> The Material window's pick mode: waiting, cancelling, the click's pick, and what stays held after. </summary>
    public static void RunMaterialPick()
    {
        var session = new object();
        var mode = new InstantEdit.Ui.Material.MaterialPickMode();
        mode.Toggle(session);
        Require(mode.Waiting && mode.HoldsEscape && !mode.Running, "pick: the button starts waiting and keeps Escape from closing the window");
        mode.Toggle(session);
        Require(!mode.Waiting && !mode.HoldsEscape && !mode.HoldsMouse, "pick: the button again cancels with nothing held");

        mode.Toggle(session);
        mode.Cancel(escape: true);
        mode.Release(mouseDown: false, escapeDown: true);
        Require(!mode.Waiting && mode.HoldsEscape, "pick: Escape cancels and keeps the window open while it is down");
        mode.Release(mouseDown: false, escapeDown: false);
        Require(!mode.HoldsEscape, "pick: letting go of Escape gives the close key back");

        mode.Toggle(session);
        mode.Cancel(mouse: true);
        mode.Release(mouseDown: true, escapeDown: false);
        Require(!mode.Waiting && mode.HoldsMouse && !mode.HoldsEscape, "pick: a right click cancels and keeps the mouse until let go");
        mode.Release(mouseDown: false, escapeDown: false);
        Require(!mode.HoldsMouse, "pick: letting go of the mouse gives it back to the game");

        mode.Toggle(session);
        mode.Follow(session);
        Require(mode.Waiting, "pick: the same material keeps waiting");
        mode.Follow(new object());
        Require(!mode.Waiting, "pick: another material ends waiting");

        var clicked = new TaskCompletionSource<InstantEdit.Services.Materials.LookPickResult>();
        mode.Toggle(session);
        mode.Start(clicked.Task);
        Require(!mode.Waiting && mode.Running && mode.HoldsMouse && mode.Poll() == null, "pick: the click ends waiting and runs the pick");
        mode.Toggle(session);
        Require(!mode.Waiting, "pick: the button does nothing while a pick runs");
        clicked.SetResult(new InstantEdit.Services.Materials.LookPickResult(default, null, "Body", 4, InstantEdit.Services.Materials.LookPickFailure.None));
        var copied = mode.Poll();
        Require(copied is { Copied: true } && copied.Text.Contains('5') && !copied.Text.Contains('4') && copied.Text.Contains("Body") && !mode.Running && mode.Poll() == null,
            "pick: a found row is copied once, numbered from 1, with its slot");

        mode.Start(Task.FromResult(InstantEdit.Services.Materials.LookPickResult.Failed(InstantEdit.Services.Materials.LookPickFailure.LegacyShader, "Legs")));
        var refused = mode.Poll();
        Require(refused is { Copied: false } && refused.Text == InstantEdit.Ui.Material.MaterialPickMode.Missed,
            "pick: every miss gives the one nothing-there text");

        mode.Start(Task.FromException<InstantEdit.Services.Materials.LookPickResult>(new InvalidDataException("bad file")));
        var failed = mode.Poll();
        Require(failed is { Copied: false, Error: InvalidDataException } && failed.Text == InstantEdit.Ui.Material.MaterialPickMode.Missed,
            "pick: a pick that throws gives the nothing-there text and its error for the log");

        mode.Start(Task.FromCanceled<InstantEdit.Services.Materials.LookPickResult>(new CancellationToken(true)));
        Require(mode.Poll() == null && !mode.Running, "pick: a pick cancelled with the plugin shows nothing");
    }

    /// <summary> A Fix clipping layer's Body line, its summary, its marks' tip and how a measure lands in the undo steps. </summary>
    public static void RunClipMeasure()
    {
        // ---- Body line ----
        Require(ClipBodyLine.For(false, false, false, null) == new ClipBodyLine("Works on your character only.", ClipLineTone.Muted, false),
            "clip body: a partner workspace says it works on your character only, with no button");
        Require(ClipBodyLine.For(true, false, true, null) == new ClipBodyLine("Measuring your body", ClipLineTone.Busy, false),
            "clip body: a running measure says so, with no button");
        Require(ClipBodyLine.For(true, true, false, null) == new ClipBodyLine("Measured with your outfit", ClipLineTone.Muted, true),
            "clip body: a measured body says it has your outfit, with Measure again");
        Require(ClipBodyLine.For(true, true, false, null, face: false) == new ClipBodyLine("Measured without your face", ClipLineTone.Muted, true),
            "clip body: a body measured without the face says so");
        Require(ClipBodyLine.For(true, false, false, "Your character can't be read.") ==
                new ClipBodyLine("Your character can't be read.", ClipLineTone.Error, true),
            "clip body: a measure's problem shows in the error colour, with Measure again");
        Require(ClipBodyLine.For(true, true, false, "Your character can't be read.").Tone == ClipLineTone.Error,
            "clip body: a measure again that failed shows its problem over the old body");
        Require(ClipBodyLine.For(true, false, false, null) == new ClipBodyLine("", ClipLineTone.Muted, true),
            "clip body: an unmeasured layer with no measure running offers only Measure again");

        // ---- Landed and Amends ----
        var body = new ClipBody(ClipBody.CurrentVersion, [], null, Vector3.One, []);
        var empty = new TimelineDocument(100, 100, null, [], 1);
        var added = MotionEdits.AddFix(empty, new MotionFix(MotionFixKind.Clipping, Clip: ClipChecks.All, Gap: .003f), out var key, out var error);
        Require(error == null && MotionEdits.Find(added, key) is { Fix: { Kind: MotionFixKind.Clipping, Body: null } }, "clip measure: the layer is added unmeasured");
        var landed = ClipMeasure.Landed(added, key, body);
        Require(landed != null && ReferenceEquals(MotionEdits.Find(landed, key)?.Fix?.Body, body), "clip measure: a measure lands as the layer's body");
        Require(ClipMeasure.Landed(MotionEdits.Remove(added, key), key, body) == null, "clip measure: a measure for a deleted layer is dropped");
        Require(ClipMeasure.Amends(added, key, added), "clip measure: right after the add, the measure folds into it");
        var edited = MotionEdits.Replace(added, MotionEdits.Find(added, key)! with { Amount = .5f });
        Require(!ClipMeasure.Amends(edited, key, added), "clip measure: after another commit, the measure is its own step");

        // ---- The measure's flow ----
        var editor = new TimelineEditor(empty);
        Require(editor.AddFix(new MotionFix(MotionFixKind.Clipping, Clip: ClipChecks.All, Gap: .003f)) && editor.SelectedLayer != null, "clip flow: the layer is added and selected");
        var layerKey = editor.SelectedLayer!;
        var added2 = editor.Document;
        var steps = editor.History.UndoCount;
        var measures = new ClipMeasure { Run = run => run() };
        var asked = 0;
        Task<ClipBodyMeasure> Never(CancellationToken _) { asked++; return new TaskCompletionSource<ClipBodyMeasure>().Task; }
        Require(!measures.Start(false, "clip", layerKey, added2, Never) && asked == 0 && !measures.Measuring(layerKey),
            "clip flow: a partner workspace never measures");
        Require(!measures.Start(true, "clip", layerKey, added2, null) && !measures.Measuring(layerKey), "clip flow: without a game nothing is measured");
        var result = new TaskCompletionSource<ClipBodyMeasure>();
        Require(measures.Start(true, "clip", layerKey, added2, _ => result.Task) && measures.Measuring(layerKey), "clip flow: the measure runs");
        measures.Poll(editor, "clip", false);
        Require(measures.Measuring(layerKey) && MotionEdits.Find(editor.Document, layerKey)?.Fix?.Body == null, "clip flow: nothing lands while it runs");
        result.SetResult(new ClipBodyMeasure(body, false));
        measures.Poll(editor, "clip", readOnly: true);
        Require(measures.Measuring(layerKey), "clip flow: a finished measure waits while the document can't change");
        measures.Poll(editor, "clip", false);
        Require(!measures.Measuring(layerKey) && ReferenceEquals(MotionEdits.Find(editor.Document, layerKey)?.Fix?.Body, body) && editor.History.UndoCount == steps,
            "clip flow: a measure landing right after the add folds into it");
        Require(measures.Faceless(body), "clip flow: a body measured without the face is remembered so");
        Require(editor.Undo() && MotionEdits.Find(editor.Document, layerKey) == null, "clip flow: one undo takes the add and its measure away");
        editor.Redo();

        var again = new TaskCompletionSource<ClipBodyMeasure>();
        var other = new ClipBody(ClipBody.CurrentVersion, [], null, Vector3.One, []);
        measures.Start(true, "clip", layerKey, null, _ => again.Task);
        again.SetResult(new ClipBodyMeasure(other, true));
        var before = editor.History.UndoCount;
        measures.Poll(editor, "clip", false);
        Require(ReferenceEquals(MotionEdits.Find(editor.Document, layerKey)?.Fix?.Body, other) && editor.History.UndoCount == before + 1 && !measures.Faceless(other),
            "clip flow: Measure again is its own undo step");

        var late = new TaskCompletionSource<ClipBodyMeasure>();
        measures.Start(true, "clip", layerKey, editor.Document, _ => late.Task);
        editor.Commit(MotionEdits.Remove(editor.Document, layerKey));
        var gone = editor.Document;
        late.SetResult(new ClipBodyMeasure(body, true));
        measures.Poll(editor, "clip", false);
        Require(ReferenceEquals(editor.Document, gone) && !measures.Measuring(layerKey), "clip flow: a measure for a deleted layer is dropped");
        editor.Undo();

        var elsewhere = new TaskCompletionSource<ClipBodyMeasure>();
        measures.Start(true, "clip", layerKey, null, _ => elsewhere.Task);
        elsewhere.SetResult(new ClipBodyMeasure(body, true));
        var open = editor.Document;
        measures.Poll(editor, "another clip", false);
        Require(ReferenceEquals(editor.Document, open) && !measures.Measuring(layerKey), "clip flow: a measure for a clip no longer open is dropped");

        measures.Start(true, "clip", layerKey, null, _ => Task.FromException<ClipBodyMeasure>(new IOException("Your body mod can't be read.")));
        measures.Poll(editor, "clip", false);
        Require(measures.Problem(layerKey) == "Your body mod can't be read." && ReferenceEquals(editor.Document, open), "clip flow: a measure's problem is shown as it says");
        Exception? logged = null;
        measures.Start(true, "clip", layerKey, null, _ => Task.FromException<ClipBodyMeasure>(new InvalidOperationException("Actor table changed.")));
        Require(measures.Problem(layerKey) == null, "clip flow: measuring again clears the last problem");
        measures.Poll(editor, "clip", false, e => logged = e);
        Require(measures.Problem(layerKey) == ClipMeasure.Unreadable && logged == null, "clip flow: a character that can't be read gets the short problem");
        measures.Start(true, "clip", layerKey, null, _ => Task.FromException<ClipBodyMeasure>(new OperationCanceledException()));
        measures.Poll(editor, "clip", false);
        Require(measures.Problem(layerKey) == null && !measures.Measuring(layerKey) && ReferenceEquals(editor.Document, open), "clip flow: a cancelled measure is no result");
        measures.Start(true, "clip", layerKey, null, _ => new TaskCompletionSource<ClipBodyMeasure>().Task);
        measures.Drop();
        Require(!measures.Measuring(layerKey), "clip flow: Drop forgets a running measure");

        // An add undone while measuring, then added again under the same key: the new add's measure replaces the first and folds into it.
        var readd = new TimelineEditor(empty);
        var remeasures = new ClipMeasure { Run = run => run() };
        readd.AddFix(new MotionFix(MotionFixKind.Clipping, Clip: ClipChecks.All, Gap: .003f));
        var firstKey = readd.SelectedLayer!;
        var firstRun = new TaskCompletionSource<ClipBodyMeasure>();
        remeasures.Start(true, "clip", firstKey, readd.Document, _ => firstRun.Task);
        readd.Undo();
        remeasures.Poll(readd, "clip", false);
        Require(remeasures.Measuring(firstKey), "clip flow: undoing the add leaves its measure running, in case of a redo");
        readd.AddFix(new MotionFix(MotionFixKind.Clipping, Clip: ClipChecks.All, Gap: .003f));
        var secondKey = readd.SelectedLayer!;
        var secondRun = new TaskCompletionSource<ClipBodyMeasure>();
        Require(secondKey == firstKey && remeasures.Start(true, "clip", secondKey, readd.Document, _ => secondRun.Task),
            "clip flow: the layer added again under the same key starts its own measure");
        var thirdRun = new TaskCompletionSource<ClipBodyMeasure>();
        var readdSteps = readd.History.UndoCount;
        Require(remeasures.Start(true, "clip", secondKey, readd.Document, _ => thirdRun.Task), "clip flow: an add replaces a measure still running for its key");
        secondRun.SetResult(new ClipBodyMeasure(other, true));
        firstRun.SetResult(new ClipBodyMeasure(other, true));
        remeasures.Poll(readd, "clip", false);
        Require(remeasures.Measuring(secondKey) && MotionEdits.Find(readd.Document, secondKey)?.Fix?.Body == null, "clip flow: a replaced measure's result never lands");
        thirdRun.SetResult(new ClipBodyMeasure(body, true));
        remeasures.Poll(readd, "clip", false);
        Require(ReferenceEquals(MotionEdits.Find(readd.Document, secondKey)?.Fix?.Body, body) && readd.History.UndoCount == readdSteps,
            "clip flow: the replacing measure folds into its add");
        Require(remeasures.Start(true, "clip", secondKey, null, _ => new TaskCompletionSource<ClipBodyMeasure>().Task) && remeasures.Measuring(secondKey),
            "clip flow: Measure again starts when none runs");
        Require(!remeasures.Start(true, "clip", secondKey, null, _ => Task.FromResult(new ClipBodyMeasure(other, true))),
            "clip flow: Measure again does nothing while one runs");
        remeasures.Drop();
        remeasures.Start(true, "clip", secondKey, null, _ => Task.FromException<ClipBodyMeasure>(new IOException("Your body mod can't be read.")));
        remeasures.Poll(readd, "clip", false);
        Require(remeasures.Problem(secondKey) != null, "clip flow: the problem shows while the layer is there");
        var deleted = new TaskCompletionSource<ClipBodyMeasure>();
        Require(remeasures.Start(true, "clip", secondKey, null, _ => deleted.Task) && remeasures.Problem(secondKey) == null,
            "clip flow: a new measure clears the key's last problem");
        readd.Commit(MotionEdits.Remove(readd.Document, secondKey));
        var afterDelete = (Document: readd.Document, Steps: readd.History.UndoCount);
        remeasures.Poll(readd, "clip", false);
        Require(remeasures.Measuring(secondKey), "clip flow: a deleted layer's measure runs on");
        deleted.SetResult(new ClipBodyMeasure(body, true));
        remeasures.Poll(readd, "clip", false);
        Require(!remeasures.Measuring(secondKey) && ReferenceEquals(readd.Document, afterDelete.Document) && readd.History.UndoCount == afterDelete.Steps,
            "clip flow: a measure for a layer deleted before it lands is dropped, with no commit");

        // An add undone and redone before its measure lands: the measure still folds into the add.
        var redone = new TimelineEditor(empty);
        var redoMeasures = new ClipMeasure { Run = run => run() };
        redone.AddFix(new MotionFix(MotionFixKind.Clipping, Clip: ClipChecks.All, Gap: .003f));
        var redoneKey = redone.SelectedLayer!;
        var redoneSteps = redone.History.UndoCount;
        var redoneRun = new TaskCompletionSource<ClipBodyMeasure>();
        redoMeasures.Start(true, "clip", redoneKey, redone.Document, _ => redoneRun.Task);
        redone.Undo();
        redoMeasures.Poll(redone, "clip", false);
        redone.Redo();
        redoneRun.SetResult(new ClipBodyMeasure(body, true));
        redoMeasures.Poll(redone, "clip", false);
        Require(ReferenceEquals(MotionEdits.Find(redone.Document, redoneKey)?.Fix?.Body, body) && redone.History.UndoCount == redoneSteps,
            "clip flow: an add undone and redone before its measure lands takes the measure into the add");
        Require(redone.Undo() && MotionEdits.Find(redone.Document, redoneKey) == null, "clip flow: then one undo takes the layer away");

        // ---- Whose character ----
        Require(ClipMeasure.OwnBody(true, null) && ClipMeasure.OwnBody(true, 201) && !ClipMeasure.OwnBody(true, 205) && !ClipMeasure.OwnBody(false, null),
            "clip own body: your workspace out of GPose or on your posed character, not on another GPose actor or a partner");
        Require(ClipBodyLine.For(ClipMeasure.OwnBody(true, 205), false, false, null) == new ClipBodyLine("Works on your character only.", ClipLineTone.Muted, false),
            "clip own body: on a Brio actor an unmeasured layer says it works on your character only, with no button");
        Require(ClipBodyLine.For(ClipMeasure.OwnBody(true, 205), true, false, null) == new ClipBodyLine("Measured with your outfit", ClipLineTone.Muted, false) &&
                ClipBodyLine.For(ClipMeasure.OwnBody(true, 205), true, false, null, face: false) == new ClipBodyLine("Measured without your face", ClipLineTone.Muted, false),
            "clip own body: on a Brio actor a measured layer still says what it was measured with, with no Measure again");

        // ---- A document landing in a workspace ----
        var layer0 = MotionEdits.Find(added, key)!;
        var savedEdit = MotionEdits.Replace(added, layer0 with { Fix = layer0.Fix! with { Body = body } });
        Require(MotionEdits.ForWorkspace(savedEdit, false) is var inPartner && MotionEdits.Find(inPartner, key) is { Fix: { Kind: MotionFixKind.Clipping, Body: null } } landedLayer &&
                !MotionEvaluator.Active(landedLayer, null),
            "clip landing: a saved edit with a measured layer opened in a partner's workspace comes unmeasured");
        Require(ReferenceEquals(MotionEdits.ForWorkspace(savedEdit, true), savedEdit) && ReferenceEquals(MotionEdits.ForWorkspace(added, false), added),
            "clip landing: in your own workspace, or with nothing measured, the document lands as it is");

        // ---- Paste into a partner's workspace ----
        var source = new TimelineEditor(empty);
        source.AddFix(new MotionFix(MotionFixKind.Clipping, Clip: ClipChecks.All, Gap: .003f));
        var sourceKey = source.SelectedLayer!;
        source.Commit(ClipMeasure.Landed(source.Document, sourceKey, body)!);
        source.CopyLayers(sourceKey);
        var partnerEditor = new TimelineEditor(empty) { SelfWorkspace = false };
        var selfEditor = new TimelineEditor(empty);
        Require(partnerEditor.PasteLayers() && MotionEdits.Find(partnerEditor.Document, partnerEditor.SelectedLayer) is { Fix: { Kind: MotionFixKind.Clipping, Body: null } } partnerLayer &&
                !MotionEvaluator.Active(partnerLayer, null),
            "clip paste: into a partner's workspace the layer comes unmeasured and changes nothing");
        Require(selfEditor.PasteLayers() && MotionEdits.Find(selfEditor.Document, selfEditor.SelectedLayer) is { } selfLayer &&
                ReferenceEquals(selfLayer.Fix?.Body, body) && MotionEvaluator.Active(selfLayer, null),
            "clip paste: into your own workspace the layer keeps its body");

        // ---- Summary and marks ----
        var layer = MotionEdits.Find(added, key)!;
        var measured = layer with { Fix = layer.Fix! with { Body = body } };
        Require(LayerPanel.Summary(measured, changedFrames: 466) == "Every arm bone. Changed 466 frames.", "clip summary: a measured layer counts the frames it changed");
        Require(LayerPanel.Summary(layer, changedFrames: 466) == "Every arm bone. Has no effect until the body is measured.",
            "clip summary: an unmeasured layer says it changes nothing yet");
        Require(LayerPanel.Summary(measured) == "Every arm bone.", "clip summary: a measured layer whose marks aren't found yet names its bones only");
        Require(LayerPanel.Summary(layer, ownBody: false) == "Every arm bone.", "clip summary: where it can't be measured it never says it waits for a measure");
        var marks = new NaturalMarks([new NaturalSpan(0, 9, false, "j_te_l", 1.24f, 0), new NaturalSpan(10, 12, true, "", 0, 0), new NaturalSpan(40, 40, false, "j_te_r", 2, 0)]);
        Require(ClipMeasure.ChangedFrames(marks) == 14 && ClipMeasure.ChangedFrames(NaturalMarks.None) == 0, "clip marks: the changed frames are each span's frames");
        var stale = new Dictionary<string, NaturalMarks> { [key] = NaturalMarks.None };
        var landedMarks = new Dictionary<string, NaturalMarks> { [key] = marks };
        Require(LayerPanel.Summary(measured, changedFrames: ClipMeasure.SummaryFrames(null, false, key)) == "Every arm bone.",
            "clip summary: while the first search runs, no count shows");
        Require(LayerPanel.Summary(measured, changedFrames: ClipMeasure.SummaryFrames(stale, false, key)) == "Every arm bone.",
            "clip summary: the unmeasured layer's older empty marks never read as Changed 0 frames");
        Require(LayerPanel.Summary(measured, changedFrames: ClipMeasure.SummaryFrames(new Dictionary<string, NaturalMarks>(), true, key)) == "Every arm bone.",
            "clip summary: marks for the document without this layer give no count");
        Require(LayerPanel.Summary(measured, changedFrames: ClipMeasure.SummaryFrames(landedMarks, true, key)) == "Every arm bone. Changed 14 frames.",
            "clip summary: marks found for the current document give the count");
        Require(LayerPanel.Summary(measured, changedFrames: ClipMeasure.SummaryFrames(new Dictionary<string, NaturalMarks> { [key] = new([new NaturalSpan(5, 5, false, "j_te_l", 1, 0)]) }, true, key)) ==
                "Every arm bone. Changed 1 frame.",
            "clip summary: one changed frame reads in the singular");
        Require(LayerPanel.Summary(measured, changedFrames: ClipMeasure.SummaryFrames(stale, true, key)) == "Every arm bone. Changed 0 frames.",
            "clip summary: a current pass that changed nothing says so");
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        var tip = TimelineWindowViews.MarkTip(MotionFixKind.Clipping, marks.Spans[0]);
        CultureInfo.CurrentCulture = culture;
        Require(tip == $"{AnimationPresentation.BoneName("j_te_l")}: 1.2 cm deep", "clip marks: a span's tip says the touched bone and how deep it went in, whatever the language");
        Require(TimelineWindowViews.MarkTip(MotionFixKind.Clipping, marks.Spans[1]) == "Eased next to a fix.", "clip marks: an eased span without a touch says so");
        Require(TimelineWindowViews.MarkTip(MotionFixKind.NaturalJoints, marks.Spans[0]) == TimelineWindowViews.NaturalSpanTip(marks.Spans[0]),
            "clip marks: Natural joints marks keep their tip");
        Require(TimelineWindowViews.LayerHint(layer) == "Move hands and forearms out of the body and away from each other.", "clip hint: the panel says what the layer does");
        Require(TimelineWindowViews.ClipParts.Select(part => part.Label).SequenceEqual(["Hands", "Forearms", "Hands together"]) &&
                TimelineWindowViews.ClipParts.Aggregate(ClipChecks.None, (all, part) => all | part.Check) == ClipChecks.All,
            "clip fixes: three ticks cover every check");

        // ---- Texture Editor ----
        Require(TextureEditorStatus.LiveText(true, LiveSwapState.Shown, false) == "Character updates 1 second after your last change"
                && TextureEditorStatus.LiveText(false, LiveSwapState.Shown, false) == "Character up to date"
                && TextureEditorStatus.LiveText(false, LiveSwapState.Off, false) == "Character up to date"
                && TextureEditorStatus.LiveText(false, LiveSwapState.Lost, false) == "Not shown on the character",
            "texture_editor_live_text: a pending change, a shown or idle swap and a lost one each say so");
        Require(TextureEditorStatus.LiveText(false, LiveSwapState.Shown, true) == "Not shown on the character"
                && TextureEditorStatus.LiveText(true, LiveSwapState.Shown, true) == "Character updates 1 second after your last change",
            "texture_editor_live_failed: after a failed live update the footer doesn't say the character is up to date");
        Require(TextureEditorStatus.OnClose(false) == CloseAction.CloseNow && TextureEditorStatus.OnClose(true) == CloseAction.AskUnsaved,
            "texture_editor_close: a clean editor closes at once, unsaved changes ask first");
        Require(TextureEditorStatus.CanEdit(false, false) && !TextureEditorStatus.CanEdit(true, false) && !TextureEditorStatus.CanEdit(false, true),
            "texture_editor_edit_off: tools, adjustments and undo wait while a save or a fill runs");
        Require(TextureEditorStatus.CanPaint(false, false, false, false) && !TextureEditorStatus.CanPaint(false, false, true, false)
                && !TextureEditorStatus.CanPaint(false, false, false, true) && !TextureEditorStatus.CanPaint(true, false, false, false)
                && !TextureEditorStatus.CanPaint(false, true, false, false),
            "texture_editor_paint_off: Before, a mask still being made, a save and a fill each stop painting");
        Require(TextureEditorStatus.CanStep(true, false, false, false) && !TextureEditorStatus.CanStep(false, false, false, false)
                && !TextureEditorStatus.CanStep(true, true, false, false) && !TextureEditorStatus.CanStep(true, false, true, false)
                && !TextureEditorStatus.CanStep(true, false, false, true),
            "texture_editor_undo_enabled: undo and redo need a step and wait for a save, a fill or a stroke");
        Require(TextureEditorStatus.RowsMaskHint(false, false, true) == TextureEditorStatus.FromOnScreen
                && TextureEditorStatus.UvMaskHint(false, false, true) == TextureEditorStatus.FromOnScreen,
            "texture_editor_masks_no_row: opened without an On Screen row, both masks say where to open it from");
        Require(TextureEditorStatus.RowsMaskHint(true, false, false) == "This material has no index map."
                && TextureEditorStatus.RowsMaskHint(true, false, true) == null && TextureEditorStatus.UvMaskHint(true, false, true) == null
                && TextureEditorStatus.RowsMaskHint(true, true, false) != null && TextureEditorStatus.UvMaskHint(true, false, false) != null,
            "texture_editor_masks_available: a material without an index map has no rows mask; read sources are usable; reading ones wait");
        Require(TextureEditorStatus.FillTolerance(0) == 0 && TextureEditorStatus.FillTolerance(100) == 255 && TextureEditorStatus.FillTolerance(50) == 128
                && TextureEditorStatus.FillTolerance(150) == 255,
            "texture_editor_fill_tolerance: 0 to 100 maps onto 0 to 255");
        Require(TextureEditorStatus.PaintTargets(["Ring Mod.png", "Tattoo.png", "ring mod.png"]).SequenceEqual(["Texture", "Ring Mod.png", "Tattoo.png", "ring mod.png (2)"])
                && TextureEditorStatus.PaintTargets([]).SequenceEqual(["Texture"]),
            "texture_editor_paint_targets: Paint on lists the texture, then each overlay by name, a repeated name numbered");
        Require(TextureEditorStatus.CanPaint(false, false, false, false, targetOff: false) && !TextureEditorStatus.CanPaint(false, false, false, false, targetOff: true)
                && TextureEditorStatus.ReadingOverlay("Tattoo.png").Contains("Tattoo.png"),
            "texture_editor_overlay_off: painting stops while the overlay it paints on is turned off");
    }

    public static void RunHistory()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(2), "test", "test");
        var now = new DateTimeOffset(2026, 11, 22, 0, 30, 0, TimeSpan.FromHours(2));
        HistoryFile File(string name, string mod = "ring-mod") => new() { ModDirectory = mod, ModName = mod, RelativePath = $"chara/{name}" };
        HistoryEntry Entry(HistorySource source, string mod, DateTimeOffset at, int files = 1, string record = "", HistoryState state = HistoryState.Done) => new()
        {
            Source = source, Label = "Label", ModDirectory = mod, ModName = mod, At = at, LastAt = at, Record = record, State = state,
            Files = Enumerable.Range(0, files).Select(i => File($"file{i}.tex", mod)).ToList(),
        };

        // ---- Rows, days and time ----
        var lateToday = Entry(HistorySource.Material, "Ring Mod", now.AddMinutes(-10));
        var lastNight = Entry(HistorySource.Refit, "Body Mod", now.AddMinutes(-40));
        var older = Entry(HistorySource.Compression, "Body Mod", now.AddDays(-5));
        var rows = new[] { older, lastNight, lateToday }.Select(entry => HistoryViews.RowOf(entry, false)).ToList();
        var unfinished = HistoryViews.UnfinishedRow(Guid.Parse("5c1f0a7e-3b2d-4c11-9a52-0f7d6e8b4a31"), "Timeline save", "Ring Mod", "walk.pap", now.AddMinutes(-35));
        rows.Add(unfinished);
        var groups = HistoryViews.Group(rows, now, zone);
        Require(groups.Select(group => group.Day).SequenceEqual(["Today", "Yesterday", "Earlier"]),
            "history_days: midnight in the zone splits today, yesterday and earlier");
        Require(groups[0].Rows.Count == 1 && groups[0].Rows[0].Mod == "Ring Mod",
            "history_days: only the entry after midnight is today");
        Require(groups[1].Rows.Count == 2 && groups[1].Rows[0].State == HistoryRowState.Unfinished && groups[1].Rows[1].Mod == "Body Mod",
            "history_days: an unfinished edit leads its day");
        Require(groups[2].Rows.Count == 1, "history_days: older entries are Earlier");
        Require(HistoryViews.Time(groups[0].Rows[0], now, zone) == "00:20" && HistoryViews.Time(groups[1].Rows[1], now, zone) == "23:50"
                && HistoryViews.Time(groups[2].Rows[0], now, zone) == "11/17 00:30",
            "history_time: today and yesterday show the clock, earlier adds the date");
        Require(unfinished.JournalId == Guid.Parse("5c1f0a7e-3b2d-4c11-9a52-0f7d6e8b4a31") && unfinished.EntryId is null && unfinished.Files == "walk.pap",
            "history_unfinished: the row names its journal and file");
        var stopped = HistoryViews.UnfinishedRow(Guid.Parse("9b4e2d61-7a35-4f08-8c1d-5e6f7a8b9c02"), "Timeline save", "Ring Mod", "walk.pap", now, "RecoveryRequired", "The disk is full.");
        Require(unfinished.StateLabel == "Interrupted" && unfinished.Message.Length == 0
                && HistoryViews.UnfinishedState("Prepared") == "Interrupted" && HistoryViews.UnfinishedState("ClearingOffsets") == "Interrupted"
                && stopped.StateLabel == "RecoveryRequired" && stopped.Message == "The disk is full."
                && HistoryViews.RowOf(lateToday, false).StateLabel.Length == 0,
            "history_unfinished: the badge reads Interrupted or the journal's state, with its message for the tooltip");

        // ---- Row state ----
        var undoneEntry = Entry(HistorySource.Material, "Ring Mod", now, state: HistoryState.Undone);
        undoneEntry.UndoneAt = now;
        Require(HistoryViews.RowOf(undoneEntry, true).State == HistoryRowState.Undone && HistoryViews.RowOf(undoneEntry, true).UndoneAt == now
                && HistoryViews.RowOf(lateToday, true).State == HistoryRowState.Expired && HistoryViews.RowOf(lateToday, false).State == HistoryRowState.Done,
            "history_state: undone beats expired, expired beats done");
        var batchId = Guid.Parse("a1b2c3d4-0000-4000-8000-00000000aaaa");
        var batch = Entry(HistorySource.AnimationBatch, "Ring Mod", now, 3, batchId.ToString("N"));
        var batchRow = HistoryViews.RowOf(batch, false);
        Require(batchRow.IsBatch && batchRow.JournalId == batchId && batchRow.Kind == HistoryKind.Animations && !HistoryViews.RowOf(lateToday, false).IsBatch,
            "history_row: a batch row carries its id and kind");

        // ---- Filter ----
        var all = new[] { HistoryViews.RowOf(lateToday, false), HistoryViews.RowOf(lastNight, false), HistoryViews.RowOf(Entry(HistorySource.TextureSession, "Ring Mod", now), false) };
        Require(HistoryViews.Filter(all, "ring", null).Count() == 2 && HistoryViews.Filter(all, "", null).Count() == 3 && HistoryViews.Filter(all, "FILE0", null).Count() == 3,
            "history_filter: search matches mod or file names without case");
        Require(HistoryViews.Filter(all, "", HistoryKind.Materials).Single().Mod == "Ring Mod" && !HistoryViews.Filter(all, "body", HistoryKind.Materials).Any(),
            "history_filter: a kind narrows the rows");

        var twelve = HistoryViews.RowOf(Entry(HistorySource.Refit, "Ring Mod", now, 12), false);
        Require(HistoryViews.Filter([twelve], "file11.tex", null).Count() == 1 && HistoryViews.Filter([batchRow], "file2.tex", null).Count() == 1
                && !HistoryViews.Filter([twelve], "file12.tex", null).Any(),
            "history_filter: a many-file or batch row matches any of its file names");

        // ---- Edit again ----
        var animation = Entry(HistorySource.Animation, "Ring Mod", now);
        Require(HistoryViews.RowOf(animation, false).CanEditAgain && !batchRow.CanEditAgain
                && !HistoryViews.RowOf(Entry(HistorySource.TextureSession, "Ring Mod", now), false).CanEditAgain
                && !HistoryViews.RowOf(animation, true).CanEditAgain
                && !HistoryViews.RowOf(Entry(HistorySource.Animation, "Ring Mod", now, state: HistoryState.Undone), false).CanEditAgain,
            "history_edit_again: only a done, unexpired single animation row");

        // ---- Summaries ----
        Require(HistoryViews.FilesSummary(Entry(HistorySource.Material, "Ring Mod", now)) == "file0.tex", "history_files: one file shows its name");
        var session = Entry(HistorySource.TextureSession, "Ring Mod", now);
        session.Saves = Enumerable.Range(0, 4).Select(_ => new HistorySave()).ToList();
        Require(HistoryViews.FilesSummary(session) == "file0.tex · 4 saves" && HistoryViews.FilesSummary(batch) == "3 actors"
                && HistoryViews.FilesSummary(Entry(HistorySource.Refit, "Ring Mod", now, 12)) == "12 files",
            "history_files: sessions, batches and many files");
        Require(HistoryViews.UndoLine(Entry(HistorySource.Material, "Ring Mod", now)) == "Undo restores 1 file and reloads the mod."
                && HistoryViews.UndoLine(Entry(HistorySource.Refit, "Ring Mod", now, 12)) == "Undo restores 12 files and reloads the mod."
                && HistoryViews.UndoLine(batch) == "Undo restores all 3." && HistoryViews.UndoLine(session) == "Undo restores the original.",
            "history_undo_line: one, many, batch and session");
        Require(HistoryViews.TabLabel(0, 0) == "History" && HistoryViews.TabLabel(1, 1) == "History (2)" && HistoryViews.TabLabel(0, 3) == "History (3)",
            "history_tab: the count is open sessions plus unfinished edits");

        // ---- Finders ----
        var journalId = Guid.Parse("0e9d8c7b-1111-4222-8333-444455556666");
        var doneJournal = Entry(HistorySource.Animation, "Ring Mod", now, record: journalId.ToString("N"));
        var undoneJournal = Entry(HistorySource.Animation, "Ring Mod", now, record: Guid.Parse("0e9d8c7b-1111-4222-8333-444455557777").ToString("N"), state: HistoryState.Undone);
        Require(HistoryViews.ForJournal([undoneJournal, doneJournal, batch], journalId) == doneJournal
                && HistoryViews.ForJournal([undoneJournal], Guid.Parse("0e9d8c7b-1111-4222-8333-444455557777")) is null
                && HistoryViews.ForJournal([batch], batchId) == batch,
            "history_find_journal: a done animation row or batch, never an undone one");
        var older1 = Entry(HistorySource.Material, "Ring Mod", now.AddHours(-3));
        var newer1 = Entry(HistorySource.Material, "Ring Mod", now.AddHours(-1));
        newer1.Files[0] = newer1.Files[0] with { RelativePath = "chara/a.mtrl" };
        older1.Files[0] = older1.Files[0] with { RelativePath = "chara/a.mtrl" };
        var other = Entry(HistorySource.Material, "Body Mod", now);
        Require(HistoryViews.NewestPreview([older1, newer1, other], HistorySource.Material, "Ring Mod", ["chara/a.mtrl"]) == newer1
                && HistoryViews.NewestPreview([older1, newer1, other], HistorySource.Material, "Ring Mod", []) == newer1
                && HistoryViews.NewestPreview([older1, newer1], HistorySource.Material, "Ring Mod", ["chara/b.mtrl"]) is null,
            "history_find_preview: the newest done entry for the mod and files");
        // Two heels fixes of one model: once the newer is undone, the card's fix (the newer's after-hash) finds nothing, never the older fix.
        var fix0 = Entry(HistorySource.Heels, "Ring Mod", now.AddHours(-2));
        fix0.Files[0] = fix0.Files[0] with { RelativePath = "chara/shoe.mdl", BeforeHash = "a0", AfterHash = "b1" };
        var fix1 = Entry(HistorySource.Heels, "Ring Mod", now.AddHours(-1));
        fix1.Files[0] = fix1.Files[0] with { RelativePath = "chara/shoe.mdl", BeforeHash = "b1", AfterHash = "c2" };
        Require(HistoryViews.ForFix([fix0, fix1], HistorySource.Heels, "ring mod", "chara\\shoe.mdl", "C2") == fix1
                && HistoryViews.ForFix([fix0, fix1], HistorySource.Heels, "Ring Mod", "chara/shoe.mdl", "b1") == fix0
                && HistoryViews.ForFix([fix0, fix1], HistorySource.Heels, "Ring Mod", "chara/shoe.mdl", "") is null,
            "history_find_fix: the fix whose after-hash the file holds, by mod and path");
        fix1.State = HistoryState.Undone;
        Require(HistoryViews.ForFix([fix0, fix1], HistorySource.Heels, "Ring Mod", "chara/shoe.mdl", "c2") is null
                && HistoryViews.NewestPreview([fix0, fix1], HistorySource.Heels, "Ring Mod", ["chara/shoe.mdl"]) == fix0,
            "history_find_fix: an undone newer fix isn't swapped for the older one");
        var sessionId = Guid.Parse("77777777-1111-4222-8333-444455556666");
        var sessionRow = Entry(HistorySource.TextureSession, "Ring Mod", now, record: sessionId.ToString("N"));
        Require(HistoryViews.ForSession([sessionRow, older1], sessionId) == sessionRow && HistoryViews.ForSession([older1], sessionId) is null,
            "history_find_session: the row keyed by the session");
        var run = Guid.Parse("33333333-1111-4222-8333-444455556666");
        var refit = new DateTimeOffset(2026, 11, 21, 10, 0, 0, TimeSpan.Zero);
        var runOld = Entry(HistorySource.Compression, "Ring Mod", now.AddHours(-5), record: run.ToString("N"));
        var runNew = Entry(HistorySource.Compression, "Ring Mod", now.AddHours(-1), record: run.ToString("N"));
        var runUndone = Entry(HistorySource.Compression, "Ring Mod", now, record: run.ToString("N"), state: HistoryState.Undone);
        var refitRow = Entry(HistorySource.Refit, "Ring Mod", now.AddHours(-2), record: refit.ToString("O"));
        var covering = HistoryViews.Covering([runOld, runUndone, refitRow, runNew, older1], new HashSet<Guid> { run }, new HashSet<DateTimeOffset> { refit });
        Require(covering.SequenceEqual([runNew, refitRow, runOld]), "history_covering: done compression and refit rows, newest first");
    }

    /// <summary> The redesigned Physics window navigation: unified focus, plain names, L/R targets, scope text and multi-chain variation. </summary>
    public static void RunPhysicsNavigation()
    {
        var chest = new InstantEdit.Services.Physics.PhybSimulator();
        var leftBreast = new InstantEdit.Services.Physics.PhybChain();
        leftBreast.Nodes.Add(new InstantEdit.Services.Physics.PhybNode { Bone = InstantEdit.Services.Physics.PhybName.From("j_mune_l"), ConeMaxAngle = 0.5f });
        leftBreast.Nodes.Add(new InstantEdit.Services.Physics.PhybNode { Radius = 0.04f, GravityScale = 0.1f, CollisionFlags = 1 });
        var rightBreast = new InstantEdit.Services.Physics.PhybChain();
        rightBreast.Nodes.Add(new InstantEdit.Services.Physics.PhybNode { Bone = InstantEdit.Services.Physics.PhybName.From("j_mune_r"), ConeMaxAngle = 0.5f });
        rightBreast.Nodes.Add(new InstantEdit.Services.Physics.PhybNode { Radius = 0.04f, GravityScale = 0.25f, CollisionFlags = 1 });
        chest.Chains.Add(leftBreast);
        chest.Chains.Add(rightBreast);
        chest.Collisions.Add(new InstantEdit.Services.Physics.PhybCollisionRef { Name = InstantEdit.Services.Physics.PhybName.From("ude_b_l") });

        var file = new InstantEdit.Services.Physics.PhybFile();
        file.Simulators.Add(chest);
        file.Collision.Capsules.Add(new InstantEdit.Services.Physics.PhybCapsule
        {
            Name = InstantEdit.Services.Physics.PhybName.From("ude_b_l"),
            StartBone = InstantEdit.Services.Physics.PhybName.From("j_ude_b_l"),
            EndBone = InstantEdit.Services.Physics.PhybName.From("j_te_l"),
            Radius = 0.05f,
        });
        file.Collision.Capsules.Add(new InstantEdit.Services.Physics.PhybCapsule
        {
            Name = InstantEdit.Services.Physics.PhybName.From("ude_b_r"),
            StartBone = InstantEdit.Services.Physics.PhybName.From("j_ude_b_r"),
            EndBone = InstantEdit.Services.Physics.PhybName.From("j_te_r"),
            Radius = 0.05f,
        });

        // Plain human names (raw IDs stay out of the main label).
        var chainLabels = InstantEdit.Services.Physics.PhysicsNavigation.ChainLabels(chest);
        Require(chainLabels.SequenceEqual(["Left breast", "Right breast"]),
            $"physics nav: chain labels use plain names (got {string.Join(", ", chainLabels)})");
        Require(InstantEdit.Services.Physics.PhysicsNavigation.PointLabel(leftBreast, 0) == "Root" &&
                InstantEdit.Services.Physics.PhysicsNavigation.PointLabel(leftBreast, 1) == "Tip",
            "physics nav: root and tip get plain labels");
        Require(InstantEdit.Services.Physics.PhysicsNavigation.BonePlainName("j_sk_f_a_l") == "Front skirt, left" &&
                InstantEdit.Services.Physics.PhysicsNavigation.BonePlainName("j_ex_hair_02_a_r") == "Hair strand 2, right",
            "physics nav: skirt and custom hair bones get plain names");
        Require(InstantEdit.Services.Physics.PhysicsNavigation.ShapeDisplayName(file.Collision, "ude_b_l", null) == "Left forearm" &&
                InstantEdit.Services.Physics.PhysicsNavigation.MirrorShape(file.Collision, "ude_b_l") == "ude_b_r",
            "physics nav: shapes get plain names and find their mirror shape");

        // Unified selection & fallback validation.
        var areaFocus = InstantEdit.Services.Physics.PhysicsNavigation.Default(file);
        Require(areaFocus == InstantEdit.Services.Physics.PhysicsFocus.ForArea(0), "physics nav: default focuses the first area");
        var chainFocus = InstantEdit.Services.Physics.PhysicsFocus.ForChain(0, 0);
        var pointFocus = InstantEdit.Services.Physics.PhysicsFocus.ForPoint(new InstantEdit.Services.Physics.PhysicsPoint(0, 0, 1));
        var shapeFocus = InstantEdit.Services.Physics.PhysicsFocus.ForShape("ude_b_l");

        Require(InstantEdit.Services.Physics.PhysicsNavigation.Validate(file, InstantEdit.Services.Physics.PhysicsFocus.ForPoint(new InstantEdit.Services.Physics.PhysicsPoint(0, 0, 9))) == chainFocus &&
                InstantEdit.Services.Physics.PhysicsNavigation.Validate(file, InstantEdit.Services.Physics.PhysicsFocus.ForChain(0, 5)) == areaFocus &&
                InstantEdit.Services.Physics.PhysicsNavigation.Validate(file, InstantEdit.Services.Physics.PhysicsFocus.ForShape("missing")) == shapeFocus,
            "physics nav: invalid focus falls back cleanly up the hierarchy");

        // Targets, sibling chains, mirror rings and scope description.
        var mirroredTargets = InstantEdit.Services.Physics.PhysicsNavigation.Targets(file, chainFocus, mirrorSides: true);
        var singleTargets = InstantEdit.Services.Physics.PhysicsNavigation.Targets(file, chainFocus, mirrorSides: false);
        Require(mirroredTargets.SequenceEqual([(0, 0), (0, 1)]) && singleTargets.SequenceEqual([(0, 0)]),
            "physics nav: chain targets include mirror only when Mirror L/R is on");
        Require(InstantEdit.Services.Physics.PhysicsNavigation.SiblingChains(file, chainFocus, singleTargets).SequenceEqual([(0, 1)]) &&
                InstantEdit.Services.Physics.PhysicsNavigation.SiblingChains(file, chainFocus, mirroredTargets).Count == 0,
            "physics nav: unselected sibling chains are identified for dimmed overlay context");
        var rings = InstantEdit.Services.Physics.PhysicsNavigation.SelectedPoints(file, pointFocus, mirrorSides: true);
        Require(rings.SequenceEqual([new(0, 0, 1), new(0, 1, 1)]),
            "physics nav: selected point rings include the mirror twin when Mirror L/R is on");

        var scopeMirrored = InstantEdit.Services.Physics.PhysicsNavigation.DescribeScope(file, pointFocus, mirrorSides: true, null);
        var scopeSingle = InstantEdit.Services.Physics.PhysicsNavigation.DescribeScope(file, pointFocus, mirrorSides: false, null);
        var scopeShape = InstantEdit.Services.Physics.PhysicsNavigation.DescribeScope(file, shapeFocus, mirrorSides: true, null);
        Require(scopeMirrored.CanMirror && scopeMirrored.MirrorActive && scopeMirrored.Affects.Contains("mirrored", StringComparison.Ordinal) &&
                scopeSingle.CanMirror && !scopeSingle.MirrorActive && scopeSingle.Affects.Contains("only", StringComparison.Ordinal) &&
                scopeShape.KindLabel == "Capsule" && scopeShape.Affects.Contains("Chest", StringComparison.Ordinal),
            "physics nav: scope descriptions name exact affected targets and mirror state");

        // Multi-chain knob variation detection.
        var weightRange = InstantEdit.Services.Physics.PhysicsNavigation.KnobRange(file, mirroredTargets, InstantEdit.Services.Physics.PhysicsKnob.Weight);
        var sizeRange = InstantEdit.Services.Physics.PhysicsNavigation.KnobRange(file, mirroredTargets, InstantEdit.Services.Physics.PhysicsKnob.Size);
        Require(weightRange.Varies && MathF.Abs(weightRange.Min - 0.1f) < 1e-5f && MathF.Abs(weightRange.Max - 0.25f) < 1e-5f && !sizeRange.Varies,
            "physics nav: knob range flags differing chains and stays quiet when values match");
    }

    /// <summary>Slappy &amp; Grabby as the Slappy popup sees it: its availability, DPS, its pairs and what it took.</summary>
    private sealed class FakeSlappy : ISlappy
    {
        public SlappyAvailability Availability { get; set; } = SlappyAvailability.Ready;
        public bool Enabled { get; set; } = true;
        public bool DpsOn { get; set; } = true;
        public List<SlappyPair> Current { get; } = [];
        public bool Refuse { get; set; }
        public int TurnedOn { get; private set; }

        public void TurnOn()
        {
            TurnedOn++;
            DpsOn = true;
        }

        public IReadOnlyList<SlappyPair> Pairs() => [.. Current];

        public bool Add(SlappyPair pair)
        {
            if (Refuse)
                return false;
            Current.RemoveAll(each => each.Giver == pair.Giver);
            Current.Add(pair);
            return true;
        }

        public bool Remove(SlappyPair pair) => Current.Remove(pair);

        public void Clear() => Current.Clear();
    }

    /// <summary>The actor list's Load as different race menu: its rows, their labels, which one is checked, and the notes a load adds.</summary>
    public static void RunRaceLoadMenu()
    {
        var name = InstantEdit.Studio.Models.RaceInfo.NameOf;
        var playable = InstantEdit.Studio.Models.RaceInfo.PlayableCodes;
        var own = RaceLoadMenu.Entries(new RaceLoadState(801, null, true));
        Require(own[0] is { Race: null, Checked: true } && own.Length == playable.Count - 2 &&
                own.Skip(1).All(entry => entry.Race is { } race && race != 801 && race is not (1101 or 1201) && !entry.Checked),
            "race menu: Own race comes first and is checked, then every other race on the actor's side of the Lalafell line");
        Require(own.Skip(1).All(entry => entry.Label == name(entry.Race!.Value)) && own[0].Label == RaceLoadMenu.Own,
            "race menu: each race row is named as the game names the race");
        var chosen = RaceLoadMenu.Entries(new RaceLoadState(801, 201, true));
        Require(!chosen[0].Checked && chosen.Single(entry => entry.Checked).Race == 201, "race menu: the chosen race is checked, Own race isn't");
        Require(RaceLoadMenu.Entries(new RaceLoadState(1201, 1101, true)).Select(entry => (entry.Race, entry.Checked))
                    .SequenceEqual(new (ushort?, bool)[] { (null, false), (1101, true) }),
            "race menu: a Lalafell actor can load as the other Lalafell only");
        Require(RaceLoadMenu.Entries(new RaceLoadState(null, null, false)).Length == playable.Count + 1, "race menu: every race is offered while the actor's race is unknown");
        string[] notes =
        [
            RaceLoadMenu.Title, RaceLoadMenu.Own, RaceLoads.Fitted(201, 801), RaceLoads.Saved(201), RaceLoads.SameFile(201), RaceLoads.Missing(201),
            RaceLoads.Unusable(201), RaceLoads.NoSkeleton(201), RaceLoads.NeedsRebuild, RaceLoads.NoAllRaces,
            .. new[] { RaceLoads.Plan("", "c0801", 201, true, false, null), RaceLoads.Plan("", null, 201, false, false, null),
                RaceLoads.Plan("", "c0801", 1101, false, false, null), RaceLoads.Plan("chara/human/c0801/animation/a0001/bt_2ax_emp/x.pap", "c0801", 201, false, false, null),
                RaceLoads.Plan("chara/human/c0801/animation/a0001/bt_common/x.pap", "c0801", 201, false, true, null),
                RaceLoads.Plan("chara/human/c0801/animation/a0001/bt_common/x.pap", "c0801", 201, false, false, null) }.Select(plan => plan.Note!),
        ];
        Require(notes.All(note => note.Length > 0 && !note.Contains("...", StringComparison.Ordinal) && !note.Contains('…')),
            "race menu: the menu and its notes have no ellipsis");
        Require(RaceLoads.Fitted(201, 801).Contains(name(201), StringComparison.Ordinal) && RaceLoads.Fitted(201, 801).Contains(name(801), StringComparison.Ordinal),
            "race menu: the note names the race the motion came from and the actor's it was fitted to");
    }

    /// <summary>The Timeline's Slappy button and popup: hidden, greyed, outside GPose, DPS off, the Add rules and the pair rows.</summary>
    public static void RunSlappyPairs()
    {
        var slappy = new FakeSlappy();
        var gpose = true;
        IReadOnlyList<SlappyActor> offered = [new SlappyActor(201, "You", true), new SlappyActor(202, "Partner One")];
        var pairs = new SlappyPairs(slappy, () => gpose, () => offered, index => index == 240 ? "Brio Actor" : null);

        // Not installed: no button; installed without the pair calls: a greyed button with a tooltip.
        slappy.Availability = SlappyAvailability.NotInstalled;
        Require(!pairs.Button().Shown && pairs.Popup().Stage == SlappyStage.Hidden, "slappy: not installed draws no button");
        slappy.Availability = SlappyAvailability.NoIpc;
        var greyed = pairs.Button();
        Require(greyed.Shown && !greyed.Enabled && greyed.Tooltip.Length > 0 && pairs.Popup().Stage == SlappyStage.Greyed,
            "slappy: without the pair calls the button is greyed with a tooltip");
        slappy.Availability = SlappyAvailability.Ready;
        Require(pairs.Button() is { Shown: true, Enabled: true }, "slappy: ready opens the popup");

        // Outside GPose: only the note; Slappy's pairs aren't read.
        gpose = false;
        slappy.Current.Add(new SlappyPair(202, 201, 2));
        var outside = pairs.Popup();
        Require(outside.Stage == SlappyStage.OutsideGPose && outside.Rows.Count == 0 && outside.Actors.Count == 0,
            "slappy: outside GPose the popup shows only its note");
        gpose = true;

        // Slappy's own switch off: only the off note, with neither Turn it on nor the form.
        slappy.Enabled = false;
        slappy.DpsOn = false;
        var disabled = pairs.Popup();
        Require(disabled.Stage == SlappyStage.Off && disabled.Rows.Count == 0 && disabled.Actors.Count == 0 && !disabled.DpsOff,
            "slappy: with Slappy off the popup shows only its note");
        slappy.Enabled = true;
        slappy.DpsOn = true;
        slappy.Current.Clear();

        // DPS off: flagged with Turn it on; the form stays.
        slappy.DpsOn = false;
        var off = pairs.Popup();
        Require(off.Stage == SlappyStage.Form && off.DpsOff && off.Actors.Count == 2, "slappy: DPS off is flagged above the form");
        pairs.TurnOn();
        Require(slappy.TurnedOn == 1 && !pairs.Popup().DpsOff, "slappy: Turn it on turns DPS on");

        // Add needs both picked; an actor pairs with itself only by a hand.
        var none = pairs.Popup();
        Require(none.Giver == null && none.Receiver == null && none.AddBlocked != null, "slappy: Add waits for a giver and a receiver");
        pairs.PickGiver(202);
        Require(pairs.Popup().AddBlocked != null, "slappy: Add waits for the receiver too");
        pairs.PickReceiver(202);
        pairs.PickSpot(2);
        Require(pairs.Popup().AddBlocked != null, "slappy: the same actor can't pair by its mouth");
        pairs.PickSpot(3);
        Require(pairs.Popup().AddBlocked == null, "slappy: the same actor pairs by its left hand");
        pairs.PickSpot(4);
        Require(pairs.Popup().AddBlocked == null, "slappy: the same actor pairs by its right hand");
        pairs.PickReceiver(201);
        pairs.PickSpot(0);
        var ready = pairs.Popup();
        Require(ready.AddBlocked == null && ready.Giver?.Index == 202 && ready.Receiver?.Index == 201, "slappy: two actors pair by any spot");
        pairs.Add(ready);
        Require(slappy.Current.SequenceEqual([new SlappyPair(202, 201, 0)]), "slappy: Add hands Slappy the picked pair");

        // A pick that leaves the offered actors drops.
        offered = [new SlappyActor(201, "You", true)];
        var dropped = pairs.Popup();
        Require(dropped.Giver == null && dropped.AddBlocked != null, "slappy: a despawned giver is no longer picked");
        offered = [new SlappyActor(201, "You", true), new SlappyActor(202, "Partner Two")];
        Require(pairs.Popup().Giver == null, "slappy: another actor in the dropped giver's slot isn't picked");
        offered = [new SlappyActor(201, "You", true), new SlappyActor(202, "Partner One")];
        pairs.PickGiver(202);

        // A refusal shows; the next pick forgets it.
        slappy.Refuse = true;
        pairs.Add(pairs.Popup());
        Require(pairs.Popup().Refused != null, "slappy: a pair Slappy refused is noted");
        pairs.PickSpot(1);
        Require(pairs.Popup().Refused == null, "slappy: a new pick forgets the refusal");
        slappy.Refuse = false;

        // Sixteen pairs: only an add that replaces one of the giver's pairs fits (Slappy's DpsPoseAdd).
        var you = new SlappyActor(201, "You", true);
        var full = Enumerable.Range(0, SlappyPairs.MaxPairs).Select(i => new SlappyPair(210 + i, 201, 0)).ToList();
        Require(SlappyPairs.AddBlocked(new SlappyActor(202, "Partner One"), you, 0, full) != null,
            "slappy: a seventeenth giver is refused");
        Require(SlappyPairs.AddBlocked(new SlappyActor(210, "Partner Two"), you, 0, full) == null &&
                SlappyPairs.AddBlocked(new SlappyActor(210, "Partner Two"), you, 3, full) == null,
            "slappy: a giver with a pair moves it when Slappy is full");
        var leftHand = Enumerable.Range(1, SlappyPairs.MaxPairs - 1).Select(i => new SlappyPair(210 + i, 201, 0))
            .Append(new SlappyPair(210, 201, 3)).ToList();
        var two = new SlappyActor(210, "Partner Two");
        Require(SlappyPairs.AddBlocked(two, you, 4, leftHand) != null,
            "slappy: the other hand on the same receiver keeps the left hand's pair, so it doesn't fit when Slappy is full");
        Require(SlappyPairs.AddBlocked(two, you, 3, leftHand) == null, "slappy: the same hand again replaces its pair when Slappy is full");
        Require(SlappyPairs.AddBlocked(two, new SlappyActor(202, "Partner One"), 4, leftHand) == null &&
                SlappyPairs.AddBlocked(two, you, 2, leftHand) == null,
            "slappy: a hand on another receiver or a non-hand spot replaces the giver's hand pair when Slappy is full");

        // Rows: names from the offered actors, else the game object's, else the index; You's spot reads as yours.
        slappy.Current.Clear();
        slappy.Current.AddRange([new SlappyPair(202, 201, 2), new SlappyPair(201, 202, 3), new SlappyPair(240, 240, 4), new SlappyPair(250, 202, 9)]);
        var rows = pairs.Popup().Rows;
        Require(rows.Count == 4, "slappy: one row per Slappy pair");
        Require(rows[0].Giver == "Partner One" && !rows[0].Target.StartsWith("You", StringComparison.Ordinal),
            "slappy: a pair onto You names your spot");
        Require(rows[1].Giver == "You" && rows[1].Target.StartsWith("Partner One", StringComparison.Ordinal),
            "slappy: a pair onto a partner names the partner's spot");
        Require(rows[2].Giver == "Brio Actor" && rows[2].Target.StartsWith("Brio Actor", StringComparison.Ordinal),
            "slappy: an actor not on offer takes the game object's name");
        Require(rows[3].Giver.Contains("250", StringComparison.Ordinal) && rows[3].Target.Length > 0,
            "slappy: an actor with no name shows its index, and an unknown spot doesn't throw");

        // The row's remove and Clear all go to Slappy.
        pairs.Remove(rows[0].Pair);
        Require(slappy.Current.Count == 3 && !slappy.Current.Contains(rows[0].Pair), "slappy: a row's remove takes that pair out");
        pairs.Clear();
        Require(slappy.Current.Count == 0 && pairs.Popup().Rows.Count == 0, "slappy: Clear all empties Slappy's pairs");
    }
}
