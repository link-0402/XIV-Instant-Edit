using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.PenumbraMods;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Fails every file step of the writers that go through <see cref="ModFileWrite"/>, one after another. A writer that fails must leave
/// the mod as it was, one whose steps all stop working (as when the game ends) must leave a mod that loads, and either way the same
/// write must go through afterwards.
/// </summary>
internal static class ModWriteFaultScenarios
{
    /// <summary>FailOnce: one step throws and the later ones work. StopThere: that step and every later one throw.</summary>
    private enum Fault { FailOnce, StopThere }

    private const int MostSteps = 200;

    /// <summary>A mod to write into: its folder, everything a failed write must leave alone (the mod's folder and what is beside it), and the write.</summary>
    private sealed record Target(string Mod, string Area, Action Write);

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "ModWriteFaults");
        Sweep(root, "AddGameTextureToMod", AddGameTexture);
        Sweep(root, "CommitTextureVariantFiles", TextureVariant);
        Sweep(root, "TextureCopies.Write", TextureCopy);
        Sweep(root, "WriteIntoOwner", area => Physics(area, PhysicsFilesScenarios.OwnerMod(area, "Mod"),
            mod => PhysicsModService.WriteIntoOwner(mod, "Mod", PhysicsFilesScenarios.HairGame, PhysicsFilesScenarios.OldFile, [7, 8, 9])));
        Sweep(root, "WriteIntoHairMod", area => Physics(area, HairMod(area),
            mod => PhysicsModService.WriteIntoHairMod(mod, "Mod", PhysicsFilesScenarios.HairGame, PhysicsFilesScenarios.ModelFile, [7, 8, 9])));
        Sweep(root, "UndoOwnerEdit", area =>
        {
            var mod = PhysicsFilesScenarios.OwnerMod(area, "Mod");
            var edit = PhysicsModService.WriteIntoOwner(mod, "Mod", PhysicsFilesScenarios.HairGame, PhysicsFilesScenarios.OldFile, [7, 8, 9]);
            return Physics(area, mod, folder => PhysicsModService.UndoOwnerEdit(folder, edit));
        });
        Sweep(root, "UndoOwnerEdit of a hair mod save", area =>
        {
            var mod = HairMod(area);
            var edit = PhysicsModService.WriteIntoHairMod(mod, "Mod", PhysicsFilesScenarios.HairGame, PhysicsFilesScenarios.ModelFile, [7, 8, 9]);
            return Physics(area, mod, folder => PhysicsModService.UndoOwnerEdit(folder, edit));
        });
        Sweep(root, "UndoOwnerEdit of a re-save", area =>
        {
            var mod = PhysicsFilesScenarios.BuilderMod(area, "Mod");
            var edit = PhysicsFilesScenarios.Resave(mod, [7, 8, 9], PhysicsFilesScenarios.KeepIn(Path.Combine(area, "cache"))).Edit!;
            return Physics(area, mod, folder => PhysicsModService.UndoOwnerEdit(folder, edit));
        });
        Sweep(root, "UndoOwnerEdit of a re-save whose old file is back with other bytes", area =>
        {
            var mod = PhysicsFilesScenarios.BuilderMod(area, "Mod");
            var edit = PhysicsFilesScenarios.Resave(mod, [7, 8, 9], PhysicsFilesScenarios.KeepIn(Path.Combine(area, "cache"))).Edit!;
            WriteFile(mod, edit.OldRelative.Replace('\\', '/'), [6]);
            return Physics(area, mod, folder => PhysicsModService.UndoOwnerEdit(folder, edit));
        });
        // The new numbered file stays when meta.json can't be written: the next save takes a higher number and sweeps it.
        Sweep(root, "UpdateModFiles", area => Physics(area, PhysicsFilesScenarios.BuilderMod(area, "Mod"),
                mod => PhysicsFilesScenarios.Resave(mod, [7, 8, 9], null)),
            left => Path.GetFileName(left) == "phy_c0801b0001.2.phyb");
        Sweep(root, "PreviewModWriter.WriteInPlace", InPlace);
        Sweep(root, "NormalizeAndDeduplicateMod", area => CleanUp(area, null));
        Sweep(root, "NormalizeAndDeduplicateMod of one group", area => CleanUp(area, "Ring Group"));
    }

    /// <param name="make">Makes a fresh mod in the folder it gets.</param>
    /// <param name="mayStay">A new file the writer leaves behind on purpose when it fails.</param>
    private static void Sweep(string root, string name, Func<string, Target> make, Func<string, bool>? mayStay = null)
    {
        foreach (var fault in Enum.GetValues<Fault>())
        {
            var problems = new List<string>();
            var steps = 0;
            for (var at = 1; at <= MostSteps; at++)
            {
                var area = Path.Combine(root, name, fault.ToString(), at.ToString());
                Directory.CreateDirectory(area);
                var target = make(area);
                var before = Snapshot(target.Area);
                var seen = 0;
                var failed = "";
                Exception? thrown = null;
                ModFileWrite.StepForRegression = (kind, path) =>
                {
                    seen++;
                    if (seen != at && (fault == Fault.FailOnce || seen < at))
                        return;
                    if (failed.Length == 0)
                        failed = $"step {at} ({kind} {Path.GetFileName(path)})";
                    throw new IOException("Simulated failure");
                };
                try { target.Write(); }
                catch (Exception e) { thrown = e; }
                finally { ModFileWrite.StepForRegression = null; }
                if (seen < at)
                {
                    steps = seen;
                    if (thrown is not null)
                        problems.Add($"without a failure it threw {thrown.GetType().Name}: {thrown.Message}");
                    break;
                }

                if (Broken(target.Mod) is { } broken)
                    problems.Add($"{failed}: {broken}");
                if (fault == Fault.FailOnce)
                {
                    // A step that fails and is passed over is a delete of a file nothing maps any more.
                    if (thrown is null && !failed.Contains("(delete ", StringComparison.Ordinal))
                        problems.Add($"{failed}: it went on as if nothing had failed");
                    var after = Snapshot(target.Area);
                    if (thrown is not null)
                        problems.AddRange(Differences(before, after, mayStay).Select(difference => $"{failed}: {difference}"));
                    problems.AddRange(after.Keys.Where(path => path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)).Select(path => $"{failed}: {path} stayed"));
                }
                if (thrown is null)
                    continue;
                try
                {
                    target.Write();
                    if (Broken(target.Mod) is { } still)
                        problems.Add($"{failed}: written again, {still}");
                }
                catch (Exception e) { problems.Add($"{failed}: written again, it threw {e.GetType().Name}: {e.Message}"); }
            }
            Require(problems.Count == 0 && steps is >= 2 and < MostSteps,
                $"mod write faults: {name}, {fault} at each of its {steps} steps" + (problems.Count == 0 ? "" : ": " + string.Join("; ", problems)));
        }
    }

    /// <summary>What stops the mod from loading whole: a meta.json that can't be read, or a file it maps that is missing or empty.</summary>
    private static string? Broken(string mod)
    {
        HashSet<string> mapped;
        try { mapped = ModMetadata.MappedModFiles(ModMetadata.LoadV4ModMetadata(mod)); }
        catch (Exception e) { return $"meta.json can't be read ({e.Message})"; }
        var missing = mapped.Where(file => new FileInfo(Path.Combine(mod, file.Replace('/', Path.DirectorySeparatorChar))) is not { Exists: true, Length: > 0 }).ToList();
        return missing.Count == 0 ? null : $"meta.json maps {string.Join(", ", missing)}, which is missing or empty";
    }

    /// <summary>Every file with its bytes and every folder below <paramref name="area"/>.</summary>
    private static Dictionary<string, string> Snapshot(string area)
        => Directory.EnumerateFileSystemEntries(area, "*", SearchOption.AllDirectories).ToDictionary(path => Path.GetRelativePath(area, path),
            path => Directory.Exists(path) ? "folder" : Convert.ToHexString(File.ReadAllBytes(path)), StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> Differences(Dictionary<string, string> before, Dictionary<string, string> after, Func<string, bool>? mayStay)
        => before.Where(entry => !after.ContainsKey(entry.Key)).Select(entry => $"{entry.Key} is gone")
            .Concat(before.Where(entry => after.TryGetValue(entry.Key, out var now) && now != entry.Value).Select(entry => $"{entry.Key} changed"))
            .Concat(after.Keys.Where(path => !before.ContainsKey(path) && mayStay?.Invoke(path) != true).Select(path => $"{path} is new"));

    private static Target Physics(string area, string mod, Action<string> write) => new(mod, area, () => write(mod));

    /// <summary>The hair mod of the physics scenarios with the model files it maps.</summary>
    private static string HairMod(string area)
    {
        var mod = PhysicsFilesScenarios.HairModelMod(area, "Mod");
        WriteFile(mod, PhysicsFilesScenarios.ModelFile, [1]);
        WriteFile(mod, "hair/short.mdl", [2]);
        return mod;
    }

    private static byte[] Tex(byte value) => TextureFiles.BgraTexWithMips([.. Enumerable.Repeat(value, 4 * 4 * 4)], 4, 4, []);

    private static void WriteFile(string mod, string relative, byte[] bytes)
    {
        var path = Path.Combine(mod, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static Target AddGameTexture(string area)
    {
        var mod = Path.Combine(area, "Mod");
        TextureModBackend.StageGameTextureMod(mod, "Mod", "chara/equipment/e0001/texture/a_base.tex", Tex(1));
        return new(mod, area, () => TextureModBackend.AddGameTextureToMod(mod, "chara/monster/m0001/texture/b_base.tex", Tex(2)));
    }

    private static Target TextureVariant(string area)
    {
        const string gamePath = "chara/equipment/e0001/texture/a_base.tex";
        var mod = Path.Combine(area, "Mod");
        TextureModBackend.StageGameTextureMod(mod, "Mod", gamePath, Tex(1));
        var session = new TextureEditSession
        {
            GamePath = gamePath, ModDirectory = "Mod", ModRoot = mod, RelativePath = "Files/" + gamePath,
            MappingFingerprint = TextureModBackend.TextureMappingFingerprint(mod, "Files/" + gamePath),
        };
        return new(mod, area, () => TextureModBackend.CommitTextureVariantFiles(session, new TextureVariant { Name = "Red" }, Tex(2),
            new ModelBackupStore(area + " backups"), () => true, CancellationToken.None));
    }

    private static Target TextureCopy(string area)
    {
        const string texture = "chara/equipment/e0001/texture/a_base.tex", materialFile = "top/mt_c0101e0001_top_a.mtrl";
        const string materialPath = "chara/equipment/e0001/material/v0001/mt_c0101e0001_top_a.mtrl";
        var mod = Path.Combine(area, "Mod");
        var material = NeckSeamScenarios.Material([texture], [], []);
        WriteFile(mod, materialFile, material);
        // With a byte order mark and on one line, as Penumbra never writes it: a failed copy puts back the same bytes.
        File.WriteAllText(Path.Combine(mod, "meta.json"), ModMetadata.CreateV4ModMetadata("Mod", "A", "", "", new JsonObject
        {
            ["Files"] = new JsonObject { [materialPath] = materialFile },
        }).ToJsonString(), new System.Text.UTF8Encoding(true));
        var (plan, _, relative) = TextureCopies.Plan(material, materialPath, materialFile, texture, texture, Guid.Parse("2d3e4f5a-0000-0000-0000-000000000000"));
        return new(mod, area, () => TextureCopies.Write(mod, "Mod", relative, plan, Tex(3), new ModelBackupStore(area + " backups"), () => true));
    }

    private static Target InPlace(string area)
    {
        const string material = "chara/a/material/mt_a.mtrl", texture = "chara/a/texture/a_base.tex", added = "chara/a/new/deeper/a_norm.tex";
        var mod = Path.Combine(area, "Mod");
        WriteFile(mod, material, [1]);
        WriteFile(mod, texture, [2]);
        ModMetadata.WriteJsonAtomic(Path.Combine(mod, "meta.json"), ModMetadata.CreateV4ModMetadata("Mod", "A", "", "", new JsonObject
        {
            ["Files"] = new JsonObject { [material] = material, [texture] = texture },
        }));
        string Full(string relative) => Path.Combine(mod, relative.Replace('/', Path.DirectorySeparatorChar));
        return new(mod, area, () => PreviewModWriter.WriteInPlace(
            [PreviewModWriter.PlanFileAdditions(mod, "Mod", Full(material), material, [(added, [9])], "Open it again")],
            [(Full(material), "Mod", material, [11]), (Full(texture), "Mod", texture, [12])],
            new ModelBackupStore(area + " backups"), new PreviewWriteUndo()));
    }

    /// <summary>A mod with two equal files and one more, one in the group; the place one of them goes holds a file already.</summary>
    private static Target CleanUp(string area, string? onlyGroup)
    {
        const string first = "chara/a/model/a.mdl", second = "chara/a/model/b.mdl", grouped = "chara/a/model/c.mdl";
        var mod = Path.Combine(area, "Mod");
        WriteFile(mod, "old/a.mdl", [1, 1]);
        WriteFile(mod, "old/b.mdl", [1, 1]);
        WriteFile(mod, "old/deeper/c.mdl", [3]);
        WriteFile(mod, "notes.txt", [4]);
        WriteFile(mod, "Files/" + first, [5]);
        var meta = ModMetadata.CreateV4ModMetadata("Mod", "A", "", "", new JsonObject { ["Files"] = new JsonObject { [first] = "old/a.mdl", [second] = "old/b.mdl" } });
        meta["Groups"] = new JsonArray(new JsonObject
        {
            ["Id"] = "e08c3b57-1d4a-4f92-86b0-5a7d9c2e1f64", ["Type"] = "Single", ["Name"] = "Ring Group",
            ["Options"] = new JsonArray(new JsonObject
            {
                ["Id"] = "93b6f1d2-70ce-4a58-b3e4-8f0d6a2c5b17", ["Name"] = "Ring Option", ["Files"] = new JsonObject { [grouped] = "old/deeper/c.mdl" },
            }),
        });
        ModMetadata.WriteJsonAtomic(Path.Combine(mod, "meta.json"), meta);
        return new(mod, area, () =>
        {
            // It reports a failure as a warning without a remap.
            var result = ModCleanup.NormalizeAndDeduplicateModForRegression(mod, "Mod", onlyGroup);
            if (result.PathRemap is null)
                throw new IOException(string.Join(" ", result.Warnings));
        });
    }
}
