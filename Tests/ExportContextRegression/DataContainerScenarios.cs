using System.Text.Json.Nodes;
using InstantEdit.Services;
using InstantEdit.Services.PenumbraMods;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Which parts of a meta.json count as mapping files: the default data, then each group's options and containers, with or without
/// an Id. A group's own files don't (Penumbra ignores them), and entries that are no objects are passed over.
/// </summary>
internal static class DataContainerScenarios
{
    private const string First = "chara/equipment/e0001/texture/First.tex";
    private const string Second = "chara/equipment/e0001/texture/second.tex";
    private const string Third = "chara/equipment/e0001/texture/third.tex";

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "DataContainers");
        ReadersAgree(Path.Combine(root, "Readers"));
        CopiesFollowTheMaterial(Path.Combine(root, "Copies"));
    }

    private static JsonObject Entry(params (string GamePath, string File)[] files)
        => new() { ["Files"] = new JsonObject(files.Select(file => KeyValuePair.Create(file.GamePath, (JsonNode?)JsonValue.Create(file.File)))) };

    /// <summary>The default data, an option, a container and a group's own files, among entries that are no objects.</summary>
    private static void WriteMeta(string mod, JsonObject defaults, JsonObject groupItself, JsonObject option, JsonObject container)
    {
        Directory.CreateDirectory(mod);
        groupItself["Name"] = "Colour";
        groupItself["Options"] = new JsonArray(null, JsonValue.Create("text"), new JsonObject { ["Name"] = "Empty" }, option);
        groupItself["Containers"] = new JsonArray(JsonValue.Create(5), container);
        ModMetadata.WriteJsonAtomic(Path.Combine(mod, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4, ["Name"] = "Ring Mod", ["DefaultData"] = defaults,
            ["Groups"] = new JsonArray(null, JsonValue.Create("text"), new JsonObject { ["Options"] = "none" }, groupItself),
        });
    }

    private static void ReadersAgree(string mod)
    {
        WriteMeta(mod, Entry((First, "x\\a.tex")), Entry((Third, "x/group.tex")), Entry((Second, "/X/A.tex"), (Third, "x/b.tex")), Entry((Third, "./x/c.tex")));
        Directory.CreateDirectory(Path.Combine(mod, "x"));
        File.WriteAllBytes(Path.Combine(mod, "x", "a.tex"), [1]);

        var mapped = ModMetadata.MappedModFiles(ModMetadata.LoadV4ModMetadata(mod));
        Require(mapped.SetEquals(["x/a.tex", "x/b.tex", "./x/c.tex"]),
            $"data containers: the mapped files come from the default data, options and containers, not a group's own files (got {string.Join(", ", mapped)})");
        Require(TextureModBackend.TextureGamePaths(mod, "x/a.tex").SequenceEqual([First.ToLowerInvariant(), Second]) &&
                TextureModBackend.TextureGamePaths(mod, "x/c.tex").SequenceEqual([Third]) && TextureModBackend.TextureGamePaths(mod, "x/group.tex").Count == 0,
            "data containers: a texture's game paths come from the same places, whatever the slashes and case");
        var plan = PreviewModWriter.PlanFileAdditions(mod, "Ring Mod", Path.Combine(mod, "x", "a.tex"), First, [("chara/new.tex", [1])], "Open it again");
        Require(plan.Entries.Count == 2 && ReferenceEquals(plan.Entries[0], plan.Meta["DefaultData"]) &&
                ReferenceEquals(plan.Entries[1], plan.Meta["Groups"]![3]!["Options"]![3]),
            $"data containers: a new file is mapped where its anchor is, in the file's order (got {plan.Entries.Count} entries)");
    }

    private static void CopiesFollowTheMaterial(string mod)
    {
        const string materialPath = "chara/equipment/e0001/material/v0001/mt_c0101e0001_top_a.mtrl", materialFile = "top/mt_c0101e0001_top_a.mtrl";
        WriteMeta(mod, Entry((First, "x/a.tex")), Entry((materialPath, materialFile)), Entry((materialPath, "./" + materialFile)),
            Entry((materialPath, materialFile.Replace('/', '\\'))));
        var material = NeckSeamScenarios.Material([First], [], []);
        Directory.CreateDirectory(Path.Combine(mod, "top"));
        File.WriteAllBytes(Path.Combine(mod, "top", "mt_c0101e0001_top_a.mtrl"), material);
        var (plan, _, relative) = TextureCopies.Plan(material, materialPath, materialFile, First, First, Guid.Parse("6b7c8d9e-0000-0000-0000-000000000000"));
        TextureCopies.Write(mod, "Ring Mod", relative, plan, TextureFiles.BgraTexWithMips(new byte[4 * 4 * 4], 4, 4, []),
            new ModelBackupStore(mod + " backups"), () => true);
        var meta = ModMetadata.LoadV4ModMetadata(mod);
        var group = meta["Groups"]![3]!;
        Require(group["Options"]![3]!["Files"]![plan.CopyTexture]?.GetValue<string>() == relative &&
                group["Containers"]![1]!["Files"]![plan.CopyTexture]?.GetValue<string>() == relative &&
                group["Files"]![plan.CopyTexture] is null && meta["DefaultData"]!["Files"]![plan.CopyTexture] is null,
            "data containers: a texture copy is mapped in the option and the container that map the material, not in the group's own files");
    }
}
