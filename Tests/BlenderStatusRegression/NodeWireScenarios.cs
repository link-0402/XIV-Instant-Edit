using System.Reflection;
using System.Text.Json.Nodes;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using static InstantEdit.TestSupport.Assertions;
using Fx = ModCheckFixtures;

/// <summary>
/// A wire dragged in a mod window's file view, through the session as the page calls it
/// (<see cref="ModSession.WireMaterial"/>, <see cref="ModSession.WireTexture"/>): what the mesh table's
/// calls under it record, the default files read again with that record, the file a write then makes,
/// and the entries that take a wire back.
/// </summary>
internal static class NodeWireScenarios
{
    private const string Set     = "chara/equipment/e0279/";
    private const string Model   = Set + "model/c0201e0279_top.mdl";
    private const string Old     = Set + "material/v0001/old.mtrl";   // the name both meshes of TestModels.TwoMeshModel have
    private const string MatB    = Set + "material/v0001/mt_c0201e0279_top_b.mtrl";
    private const string Normal  = Set + "texture/v01_c0201e0279_top_n.tex";
    private const string Diffuse = Set + "texture/v01_c0201e0279_top_d.tex";
    private const string Spare   = Set + "texture/v01_c0201e0279_top_b_d.tex";
    private const string NameOld = "/old.mtrl", NameB = "/mt_c0201e0279_top_b.mtrl";

    public static async Task RunAsync()
    {
        ModWriterScenarios.EnsureLog();
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-node-wires-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await AModelWireMovesEveryMesh(root);
            await ATextureWireKeepsTheSlotAtTheTarget(root);
            await WiresAreUndoneAndRedone(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    /// <summary>A top in the default files: a model whose two meshes load one material, a second material, and three textures.</summary>
    private static string NewMod(string root, string name)
    {
        var mod = Path.Combine(root, "Mods", name);
        var files = new JsonObject();
        foreach (var (gamePath, bytes) in new (string, byte[])[]
        {
            (Model, InstantEdit.TestSupport.TestModels.TwoMeshModel()),
            (Old, Fx.Mtrl([Normal, Diffuse], samplers: [new(Fx.SamplerNormal, 0), new(Fx.SamplerDiffuse, 1)])),
            (MatB, Fx.Mtrl([Normal])),
            (Normal, Fx.Tex()),
            (Diffuse, Fx.Tex()),
            (Spare, Fx.Tex()),
        })
        {
            var full = Path.Combine(mod, gamePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
            files[gamePath] = gamePath;
        }
        File.WriteAllText(Path.Combine(mod, PenumbraModMeta.FileName), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"]  = "5b0c7e19-3f4a-4d82-9a61-e27d08c4b3f5",
            ["Name"]        = "Top Mod",
            ["DefaultData"] = new JsonObject { ["Files"] = files },
        }.ToJsonString());
        return mod;
    }

    /// <summary>The default files as nodes, from the open mod and its set-ups as they are now.</summary>
    private static NodeScene Scene(ModProject project)
    {
        var meta = project.Meta;
        var graph = ResourceGraphBuilder.Build(GraphInput.ForMod(project.FolderPath, meta, [], project.Sidecar.Replacements, null, 1),
            new ModFileFactsCache(), new FakeVanillaFiles(), CancellationToken.None);
        return FileSceneBuilder.ForOption(OptionRef.Default, new FileSceneSource(graph, meta, OptionPrecedence.For(meta, string.Empty, null)));
    }

    private static NodeCard At(NodeScene scene, string gamePath) => scene.Cards.Single(card => card.Tag is ResourceNode node && node.GamePath == gamePath);

    private static NodeSocket Socket(NodeCard card, string slot) => card.Sockets.Single(socket => socket.Slot == slot);

    /// <summary>Writes the mod's set-ups into it, as the window's sync does.</summary>
    private static async Task<WriteReport> Write(ModProject project, string root)
    {
        var cache = Path.Combine(root, project.FolderName + " Cache");
        Directory.CreateDirectory(cache);
        var request = new WriteRequest
        {
            ModPath         = project.FolderPath,
            ModFolderName   = project.FolderName,
            Meta            = PenumbraModMeta.Load(project.FolderPath),
            PreviousLedger  = project.Sidecar.Ledger.Clone(),
            Sidecar         = StudioProjectStore.DeepClone(project.Sidecar),
            Backups         = new ModBackupStore(Path.Combine(root, project.FolderName + " Config")),
            CacheRoot       = () => cache,
            PluginDirectory = Path.GetDirectoryName(project.FolderPath)!,
        };
        request.Replacements.AddRange(project.Sidecar.Replacements.Select(r => r.Clone()));
        var report = await new WriteJob(request).Task;
        Require(report.FatalError == null && report.Failed == 0,
            $"the set-up is written ({report.FatalError}{string.Join("; ", report.Entries.Select(e => $"{e.Outcome} {e.Detail}"))})");
        return report;
    }

    /// <summary>The bytes of the file the mod serves at a game path in its default files.</summary>
    private static byte[] Served(string mod, string gamePath)
    {
        Require(PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, gamePath, out var rel), $"the mod serves {Path.GetFileName(gamePath)}");
        return File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, rel));
    }

    private static async Task AModelWireMovesEveryMesh(string root)
    {
        var mod = NewMod(root, "Model Wire");
        var (project, session) = AdoptionScenarios.Open(mod);
        ResourceReplacement? Record() => session.FindReplacement(Model, OptionRef.Default);

        // What the wire is made of: the mesh table's calls.
        var scene = Scene(project);
        var model = At(scene, Model);
        var node = (ResourceNode)model.Tag!;
        Require(node.MeshSlots.Count == 2 && node.OwnMaterial(0) == NameOld && node.OwnMaterial(1) == NameOld && model.Sockets[0].To.SequenceEqual([At(scene, Old).Id]),
            $"the fixture: two meshes on one material ({node.MeshSlots.Count}; {node.OwnMaterial(0)}; {string.Join(", ", model.Sockets[0].To)})");
        session.ReassignMaterial(node, 1, "mt_c0201e0279_top_b");
        Require(Record() is { MaterialNamesPerMesh: true, OnlyReassigns: true, IsNew: false } one && one.MaterialNames.SequenceEqual([string.Empty, NameB]),
            "a mesh pointed at another material is recorded by mesh, under the name a model writes");
        session.ReassignMaterial(node, 1, NameOld);
        Require(Record() == null, "a mesh given its file's own material back leaves no record");
        session.ReassignMaterial(node, 0, NameB);
        session.ResetMaterials(node);
        Require(Record() == null, "resetting the mesh materials drops the record");

        // The wire: the socket of the material both meshes load, dropped on the other material.
        var b = At(scene, MatB);
        var wire = FileWires.ForMaterial(model, model.Sockets[0], b);
        Require(NodeRules.Mode(model, model.Sockets[0], scene) == NodeSocketMode.Drag && NodeRules.CanDrop(model, model.Sockets[0], b)
                && wire != null && wire.Meshes.SequenceEqual([(0, NameB), (1, NameB)]),
            "the socket starts a wire that fits the other material");
        session.WireMaterial(wire!.Model, wire.Meshes);
        Require(Record() is { OnlyReassigns: true } both && both.MaterialNames.SequenceEqual([NameB, NameB]), "the wire points both meshes at it");

        var wired = Scene(project);
        var after = At(wired, Model);
        Require(after.Rewired && after.Sockets.Where(s => !s.Placeholder).ToList() is [{ Slot: NameB } socket] && socket.To.SequenceEqual([At(wired, MatB).Id]),
            $"read again, the model has one socket, on the material dropped on ({string.Join("; ", after.Sockets.Select(s => $"{s.Slot} > {string.Join(", ", s.To)}"))})");
        Require(NodeActions.For(after, wired).Any(item => item.Action == NodeAction.ResetMeshMaterials), "and its menu resets the mesh materials");

        await Write(project, root);
        Require(ModelMaterialRewriter.ReadMeshMaterialsStrict(Served(mod, Model)).SequenceEqual([NameB, NameB]),
            "the model the mod serves loads the material dropped on, for both meshes");

        // Back: a wire onto the file's own material does what "Reset mesh materials" does.
        var undo = FileWires.ForMaterial(after, after.Sockets[0], At(wired, Old));
        Require(undo != null && undo.Meshes.SequenceEqual([(0, NameOld), (1, NameOld)]), "a wire back names the file's own material");
        session.WireMaterial(undo!.Model, undo.Meshes);
        Require(Record() == null, "which leaves no record, as a reset does");
    }

    /// <summary>
    /// A model's wire and a material's, each a step of the window: undone newest first, the next update puts the mod's files back,
    /// and redone it writes them again. A replacement changed since is left alone, and a file from outside the mod makes no step.
    /// </summary>
    private static async Task WiresAreUndoneAndRedone(string root)
    {
        var mod = NewMod(root, "Undone Wires");
        var (project, session) = AdoptionScenarios.Open(mod);
        var editor = (ModEditor)typeof(ModSession).GetField("_editor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var store = new ModStore(editor, null!) { Issues = () => [] };
        ResourceReplacement? Record(string gamePath) => session.FindReplacement(gamePath, OptionRef.Default);
        ReplacementStep Newest() => (ReplacementStep)store.Steps.Newest!;
        async Task Update()
        {
            session.Flush();
            project.AdoptLedger((await Write(project, root)).NewLedger!);
            project.RefreshFromDisk(force: true);
        }
        var (model, material) = (Served(mod, Model), Served(mod, Old));
        bool Is(bool modelWired, bool materialWired)
            => Served(mod, Model).AsSpan().SequenceEqual(model) != modelWired && Served(mod, Old).AsSpan().SequenceEqual(material) != materialWired;

        var node = (ResourceNode)At(Scene(project), Model).Tag!;
        session.ReassignMaterial(node, 0, NameB);
        session.ReassignMaterial(node, 1, NameB);
        await Update();
        Require(Newest().Changes is [{ Before: null, After: not null }] && Is(modelWired: true, materialWired: false), "edits saved together are one step");
        var modelStep = Newest();
        Require(session.WireTexture((ResourceNode)At(Scene(project), Old).Tag!, TextureType.Diffuse, Spare), "the second wire is taken");
        await Update();
        Require(Newest() != modelStep && Newest().Changes.Single().GamePath == Old && Is(modelWired: true, materialWired: true), "the next edit is a step of its own");

        Require(store.StepReplacements(Newest(), undo: true) == StepOutcome.Done && Record(Old) == null && store.Steps.Newest == modelStep, "the newest wire is undone first");
        await Update();
        Require(Is(modelWired: true, materialWired: false) && store.Steps.Newest == modelStep && store.Steps.Next is ReplacementStep,
            "the update gives the material its own file back, and undoing made no step");
        Require(store.StepReplacements(modelStep, undo: true) == StepOutcome.Done, "then the one before it");
        await Update();
        Require(Is(modelWired: false, materialWired: false) && store.Steps.Newest is null, "undone, the mod serves the files it had");

        Require(store.StepReplacements((ReplacementStep)store.Steps.Next!, undo: false) == StepOutcome.Done
                && store.StepReplacements((ReplacementStep)store.Steps.Next!, undo: false) == StepOutcome.Done, "both are redone in order");
        await Update();
        Require(Is(modelWired: true, materialWired: true) && store.Steps.Next is null, "redone, they are written again");

        // Changed by something that makes no step of its own, as an update or a removal does.
        using (session.NoStep())
            Record(Old)!.Authored!.Textures[1].SharedGamePath = Diffuse;
        var changed = Newest();
        Require(store.StepReplacements(changed, undo: true) == StepOutcome.Changed && Record(Old)!.Authored!.Textures[1].SharedGamePath == Diffuse
                && store.Steps.Newest != changed, "a replacement changed since is left alone, and its step goes");
        using (session.NoStep())
            session.ResetMaterials(node);
        Require(store.StepReplacements(Newest(), undo: true) == StepOutcome.Nothing && store.Steps.Newest is null, "a step already taken back is dropped");

        session.SetReplacement(MatB, OptionRef.Default, Path.Combine(root, "mine.mtrl"), isNew: false);
        session.SettleStep();
        Require(Record(MatB) != null && store.Steps.Newest is null, "a file from outside the mod makes no step: its write has a row in the save history");
    }

    private static async Task ATextureWireKeepsTheSlotAtTheTarget(string root)
    {
        var mod = NewMod(root, "Texture Wire");
        var (project, session) = AdoptionScenarios.Open(mod);
        ResourceReplacement? Record() => session.FindReplacement(Old, OptionRef.Default);

        var scene = Scene(project);
        var material = At(scene, Old);
        var spare = At(scene, Spare);
        var wire = FileWires.ForTexture(material, Socket(material, "Diffuse"), spare);
        Require(NodeRules.Mode(material, Socket(material, "Diffuse"), scene) == NodeSocketMode.Drag && NodeRules.CanDrop(material, Socket(material, "Diffuse"), spare)
                && wire is { Type: TextureType.Diffuse, Path: Spare },
            "a material's diffuse socket starts a wire that fits another texture of the mod");

        Require(session.WireTexture(wire!.Material, wire.Type, wire.Path), "the wire is taken");
        Require(Record() is { Authored: { } made, CloneModMaterial: true, IsNew: false }
                && made.Textures.Select(t => t.Type).SequenceEqual([TextureType.Normal, TextureType.Diffuse])
                && made.Textures[0] is { IsShared: true, SharedGamePath: Normal } && made.Textures[1] is { IsShared: true, SharedGamePath: Spare, SharedFrom: null },
            "the material is edited here from the mod's own, each slot kept, the diffuse at the texture dropped on");

        var wired = Scene(project);
        var after = At(wired, Old);
        Require(after.Rewired && Socket(after, "Diffuse").To.SequenceEqual([At(wired, Spare).Id]) && Socket(after, "Normal").To.SequenceEqual([At(wired, Normal).Id]),
            "read again, the diffuse socket is on the texture dropped on and the normal where it was");
        Require(NodeActions.For(after, wired).Any(item => item.Action == NodeAction.RevertToModFile), "and the material's menu goes back to the mod's file");

        await Write(project, root);
        var info = MtrlReader.Read(Served(mod, Old));
        string? Reads(TextureType type) => Enumerable.Range(0, info.TextureOffsets.Length).Where(i => MaterialPatcher.TypeOf(info, i) == type)
            .Select(i => PathNormalizer.GamePath(info.TextureOffsets[i].Path)).FirstOrDefault();
        Require(Reads(TextureType.Diffuse) == Spare && Reads(TextureType.Normal) == Normal,
            $"the material the mod serves reads the texture dropped on, and its normal as before ({Reads(TextureType.Diffuse)}; {Reads(TextureType.Normal)})");

        // A second wire moves the kept slot; a path that is no texture's is refused; going back drops the set-up.
        var back = FileWires.ForTexture(after, Socket(after, "Diffuse"), At(wired, Diffuse));
        Require(back is { Path: Diffuse } && session.WireTexture(back.Material, back.Type, back.Path) && Record()!.Authored!.Textures[1].SharedGamePath == Diffuse,
            "a second wire moves the slot again");
        var slot = Record()!.Authored!.Textures[1];
        Require(!session.KeepTextureAt(slot, Model) && slot.SharedGamePath == Diffuse, "a path that is no texture's is refused");
        Require(session.ClearReplacement(Old, OptionRef.Default) && Record() == null && !At(Scene(project), Old).Rewired,
            "going back to the mod's material drops the set-up");

        // A file of the user's own waiting to take the material's place is not edited over.
        session.SetReplacement(MatB, OptionRef.Default, Path.Combine(root, "mine.mtrl"), isNew: false);
        var pending = Scene(project);
        var waiting = At(pending, MatB);
        Require(FileWires.ForTexture(waiting, waiting.Sockets[0], At(pending, Spare)) == null
                && !session.WireTexture((ResourceNode)waiting.Tag!, TextureType.Normal, Spare)
                && session.FindReplacement(MatB, OptionRef.Default) is { Authored: null, SourcePath.Length: > 0 },
            "a material waiting for a file of the user's own takes no wire");
    }
}
