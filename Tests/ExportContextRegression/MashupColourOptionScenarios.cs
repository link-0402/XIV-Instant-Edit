using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.PenumbraMods;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// A mod can recolour a vanilla material through colour options that map different textures at the same game path.
/// A mashup saved into that mod leaves those textures to the options, so it changes colour as the original does.
/// </summary>
internal static class MashupColourOptionScenarios
{
    private const string Mod = "ring-mod";
    private const string ModelPath = "chara/equipment/e0123/model/c0201e0123_top.mdl";
    private const string Alias = "/mt_c0201e0123_top_a.mtrl";
    private const string MaterialPath = "chara/equipment/e0123/material/v0001/mt_c0201e0123_top_a.mtrl";
    private const string ColourPath = "chara/equipment/e0123/texture/v01_c0201e0123_top_d.tex";
    private const string PlainPath = "chara/equipment/e0123/texture/v01_c0201e0123_top_n.tex";

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "MashupColourOptions");
        Directory.CreateDirectory(Path.Combine(root, "Files"));
        byte[] red = [1, 2, 3], blue = [4, 5, 6], plain = [7, 8, 9];
        File.WriteAllBytes(Path.Combine(root, "Files", "red.tex"), red);
        File.WriteAllBytes(Path.Combine(root, "Files", "blue.tex"), blue);
        File.WriteAllBytes(Path.Combine(root, "Files", "plain.tex"), plain);
        var meta = ModMetadata.CreateV4ModMetadata("Ring Mod", "Author", "", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [PlainPath] = "Files/plain.tex" },
        });
        meta["Groups"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Single",
            ["Name"] = "Colour",
            ["Options"] = new JsonArray(
                new JsonObject { ["Name"] = "Red", ["Files"] = new JsonObject { [ColourPath] = "Files/red.tex" } },
                new JsonObject { ["Name"] = "Blue", ["Files"] = new JsonObject { [ColourPath] = "Files/blue.tex" } }),
        });
        File.WriteAllText(Path.Combine(root, "meta.json"), meta.ToJsonString());

        var colour = Texture(ColourPath, "Files/red.tex", red);
        var context = new InstantEditImportContext
        {
            PluginInstanceId = "instance",
            ContextId = "active",
            ImportId = "import",
            Capability = "capability",
            GamePath = ModelPath,
            ResolvedGamePath = ModelPath,
            ObjectIndex = 0,
            CallbackPort = 42428,
            SourceModDirectory = Mod,
            ResourceManifest = new ResourceDependencyManifest
            {
                Materials =
                [
                    new MaterialDependency
                    {
                        ModelMaterial = Alias,
                        GamePath = MaterialPath,
                        Resource = new SourceResourceLocator
                        {
                            Kind = InstantEditImportContext.GameSource, GamePath = MaterialPath, Sha256 = new string('a', 64),
                        },
                        Textures = [colour, Texture(PlainPath, "Files/plain.tex", plain)],
                    },
                ],
            },
        };
        MashupContributor[] contributors = [new(context, [Alias])];
        var plan = MashupPlanning.BuildMashupPlan(context, contributors);
        Require(plan.Success, $"mashup colour options: the plan is accepted ({plan.Message})");

        // Without its game services: every texture stays with the mod, so nothing is read. Bundling one stops here.
        var service = (MashupService)RuntimeHelpers.GetUninitializedObject(typeof(MashupService));
        var prepared = service.PrepareMashupAsync(context, contributors, plan, PainterScenarios.UvSquaresModel((Alias, 0, 0, 1, 1)),
            "0123456789abcdef", false, new SourceModTarget(Mod, root, Path.Combine(root, "Files", "top.mdl"), "Files/top.mdl")).GetAwaiter().GetResult();
        Require(prepared.Error is null && prepared.Mappings.Keys.SequenceEqual([ModelPath]) && prepared.Files.Count == 1 &&
                prepared.FileSwaps.Count == 0,
            $"mashup colour options: a vanilla material's option texture stays with the mod's options ({prepared.Error})");

        var paths = ModOptionGroups.AllGamePaths(root);
        Require(MashupService.FollowsActiveModOptions("active", "active", Mod, paths, colour) &&
                !MashupService.FollowsActiveModOptions("active", "other", Mod, paths, colour),
            "mashup colour options: only the active model's own texture follows the options, not another part's");
        Require(!MashupService.FollowsActiveModOptions("active", "active", null, paths, colour) &&
                !MashupService.FollowsActiveModOptions("active", "active", "other-mod", paths, colour) &&
                !MashupService.FollowsActiveModOptions("active", "active", Mod, paths,
                    Texture("chara/equipment/e0123/texture/unmapped.tex", "Files/red.tex", red)),
            "mashup colour options: a new mod, another mod's texture or a path the mod doesn't map is still bundled");
    }

    private static TextureDependency Texture(string gamePath, string relative, byte[] bytes) => new()
    {
        StoredGamePath = gamePath,
        EffectiveGamePath = gamePath,
        Flags = 0,
        Resource = new SourceResourceLocator
        {
            Kind = InstantEditImportContext.ModSource,
            GamePath = gamePath,
            SourceModDirectory = Mod,
            SourceRelativePath = relative,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
        },
    };
}
