using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Groups and options that name others: the group or option a group is shown under, and the options that have to be on for a group
/// or option. After every edit the mod still loads by Penumbra's rules (<see cref="Refused"/>, written from what it refuses), and
/// what can stay does.
/// </summary>
internal static class ModLinksScenarios
{
    private const string Fit = "3d7c1b20-6a4e-4c15-8f02-91b5e6a7d010", Slim = "3d7c1b20-6a4e-4c15-8f02-91b5e6a7d011", Wide = "3d7c1b20-6a4e-4c15-8f02-91b5e6a7d012";
    private const string Extras = "3d7c1b20-6a4e-4c15-8f02-91b5e6a7d020", Lace = "3d7c1b20-6a4e-4c15-8f02-91b5e6a7d021", Bow = "3d7c1b20-6a4e-4c15-8f02-91b5e6a7d022",
        Belt = "3d7c1b20-6a4e-4c15-8f02-91b5e6a7d023";
    private const string Colour = "3d7c1b20-6a4e-4c15-8f02-91b5e6a7d030", Red = "3d7c1b20-6a4e-4c15-8f02-91b5e6a7d031", Blue = "3d7c1b20-6a4e-4c15-8f02-91b5e6a7d032";

    public static void Run()
    {
        Change("nothing", _ => { }, meta => Require(Parent(meta, Extras) == Wide && Parent(meta, Colour) == Extras && Named(meta, Extras, Bow).SequenceEqual([Lace])
            && Named(meta, Extras, Belt).SequenceEqual([Slim, Wide]) && Named(meta, Colour).SequenceEqual([Slim, Lace]), "parents and conditions that are right stay"));
        Change("an option others name removed", meta => Require(meta.RemoveOption(new OptionRef(Fit, Wide), out _), "it is removed"), meta =>
            Require(Parent(meta, Extras) == null && Parent(meta, Colour) == Extras && Named(meta, Extras, Belt).SequenceEqual([Slim]) && Named(meta, Colour).SequenceEqual([Slim, Lace]),
                "the group shown under it stands alone, and a condition keeps its other options"));
        Change("the only option a condition names removed", meta => Require(meta.RemoveOption(new OptionRef(Extras, Lace), out _), "it is removed"), meta =>
            Require(!Named(meta, Extras, Bow).Any() && Parent(meta, Extras) == Wide && Named(meta, Colour).SequenceEqual([Slim]), "the condition goes with it"));
        Change("a group others name removed", meta => Require(meta.RemoveGroup(Fit, out _), "it is removed"), meta =>
            Require(Parent(meta, Extras) == null && !Named(meta, Extras, Belt).Any() && Named(meta, Colour).SequenceEqual([Lace]), "what named its options lets go of them"));
        Change("a group removed without its set-ups", meta => Require(meta.RemoveGroup(Extras), "it is removed"), meta =>
            Require(Parent(meta, Colour) == null && Named(meta, Colour).SequenceEqual([Slim]), "the group under it stands alone"));
        Change("an option moved into a group that depends on it", meta => Require(meta.MoveOptionInto(new OptionRef(Extras, Lace), Colour, out _) != null, "it moves"), meta =>
            Require(Named(meta, Colour).SequenceEqual([Slim]), "a group can't wait for its own option"));
        Change("two options of which one needs the other moved into a single-select group", meta =>
            Require(meta.MoveOptionInto(new OptionRef(Extras, Lace), Colour, out _) != null && meta.MoveOptionInto(new OptionRef(Extras, Bow), Colour, out _) != null, "they move"),
            meta => Require(meta.CopyGroup(Colour)!["Options"]!.Count() == 4 && !Named(meta, Colour, Bow).Any(), "only one of them can be on, so neither waits for the other"));
        Change("a group's own parent option moved below it", meta => Require(meta.MoveOptionInto(new OptionRef(Fit, Wide), Colour, out _) != null, "it moves"), meta =>
            Require(Parent(meta, Extras) == null || Parent(meta, Colour) == null, "groups shown under each other in a circle are taken apart"));

        SingleSelect();
        Pastes();
    }

    private static void SingleSelect()
    {
        using var mod = LinkedMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        Require(meta.WhyNotSingle(meta.FindGroupView(Extras)!) != null && !meta.SetGroupType(Extras, ModGroupType.Single) && (string?)meta.CopyGroup(Extras)!["Type"] == "Multi",
            "a group whose options depend on each other stays multi-select");
        Require(meta.WhyNotSingle(meta.FindGroupView(Colour)!) == null, "a single-select group has nothing against it");
        Require(meta.RemoveOption(new OptionRef(Extras, Lace), out _) && meta.WhyNotSingle(meta.FindGroupView(Extras)!) == null && meta.SetGroupType(Extras, ModGroupType.Single)
                && Refused(JObject.Parse(Saved(mod, meta))) == null,
            "without that it becomes single-select");
    }

    private static void Pastes()
    {
        using var mod = LinkedMod();
        var clip = ModPaste.CopyGroup(PenumbraModMeta.Load(mod.Path), mod.Path, "Linked Mod", Extras)!;
        JObject Pasted(TestModFolder into)
        {
            var plan = ModPaste.Plan(clip, PasteTarget.NewGroup, "Extras copy", null, PenumbraModMeta.Load(into.Path), into.Path, new HashSet<string>(), _ => false, (_, _) => false);
            ModPaste.Write(into.Path, plan);
            var meta = PenumbraModMeta.Load(into.Path);
            var result = ModPaste.Apply(meta, plan);
            var why = Refused(JObject.Parse(Saved(into, meta)));
            Require(why == null, $"Penumbra loads the mod after the paste ({why})");
            return meta.CopyGroup(result.GroupId!)!;
        }
        string[] Ids(JObject group) => [.. group["Options"]!.Select(o => (string)o["Id"]!)];

        var here = Pasted(mod);
        Require((string?)here["ParentSetting"] == Wide && Settings(here["Options"]![1]!["Condition"]).SequenceEqual([Ids(here)[0]]) && Ids(here)[0] != Lace
                && Settings(here["Options"]![2]!["Condition"]).SequenceEqual([Slim, Wide]),
            "a group pasted into its own mod keeps its place and conditions, its options depending on each other and not on the originals");
        using var other = new TestModFolder().Meta("""{ "FileVersion": 4, "Name": "Other Mod", "Groups": [] }""");
        var there = Pasted(other);
        Require(there["ParentSetting"] == null && Settings(there["Options"]![1]!["Condition"]).SequenceEqual([Ids(there)[0]]) && there["Options"]![2]!["Condition"] == null,
            "in another mod only what it depends on inside itself stays");
    }

    private static void Change(string what, Action<PenumbraModMeta> edit, Action<PenumbraModMeta> check)
    {
        using var mod = LinkedMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        edit(meta);
        var why = Refused(JObject.Parse(Saved(mod, meta)));
        Require(why == null, $"{what}: Penumbra still loads the mod ({why})");
        check(PenumbraModMeta.Load(mod.Path));
    }

    private static string Saved(TestModFolder mod, PenumbraModMeta meta)
    {
        meta.Save(mod.Path, backupFirst: false);
        return mod.ReadMeta();
    }

    private static string? Parent(PenumbraModMeta meta, string group) => (string?)meta.CopyGroup(group)!["ParentSetting"];

    private static IEnumerable<string> Named(PenumbraModMeta meta, string group, string? option = null)
        => Settings((option == null ? meta.CopyGroup(group)! : meta.CopyGroup(group)!["Options"]!.Single(o => (string?)o["Id"] == option))["Condition"]);

    /// <summary>The options a condition names.</summary>
    private static IEnumerable<string> Settings(JToken? condition)
        => condition is JObject root ? root.DescendantsAndSelf().OfType<JProperty>().Where(p => p.Name == "Setting").Select(p => (string)p.Value!) : [];

    /// <summary>Why Penumbra would refuse the mod, or null.</summary>
    private static string? Refused(JObject mod)
    {
        var groups = mod["Groups"]!.Cast<JObject>().ToList();
        var groupOf = new Dictionary<string, JObject>();
        foreach (var group in groups)
        {
            groupOf[(string)group["Id"]!] = group;
            foreach (var option in group["Options"]!)
                groupOf[(string)option["Id"]!] = group;
        }
        foreach (var group in groups)
        {
            var (at, steps) = (group, 0);
            while ((string?)at["ParentSetting"] is { } parent)
            {
                if (!groupOf.TryGetValue(parent, out var above))
                    return $"{at["Name"]} is shown under something missing";
                if (++steps > groups.Count)
                    return $"{group["Name"]} is shown under itself";
                at = above;
            }
            foreach (var obj in group["Options"]!.Prepend(group))
                foreach (var id in Settings(obj["Condition"]))
                    if (!groupOf.TryGetValue(id, out var named))
                        return $"{obj["Name"]} needs something missing";
                    else if (id == (string?)named["Id"] || id == (string?)obj["Id"] || named == group && (obj == group || (string?)group["Type"] == "Single"))
                        return $"{obj["Name"]} needs what it can't";
        }
        return null;
    }

    private static TestModFolder LinkedMod()
    {
        string Is(string id) => $$"""{ "Type": "Setting", "Setting": "{{id}}" }""";
        return new TestModFolder().Meta($$"""
            {
              "FileVersion": 4,
              "Name": "Linked Mod",
              "Groups": [
                { "Type": "Single", "Id": "{{Fit}}", "Name": "Fit", "Options": [ { "Id": "{{Slim}}", "Name": "Slim" }, { "Id": "{{Wide}}", "Name": "Wide" } ] },
                { "Type": "Multi", "Id": "{{Extras}}", "Name": "Extras", "ParentSetting": "{{Wide}}", "Options": [
                  { "Id": "{{Lace}}", "Name": "Lace" },
                  { "Id": "{{Bow}}", "Name": "Bow", "Condition": {{Is(Lace)}} },
                  { "Id": "{{Belt}}", "Name": "Belt", "Condition": { "Type": "And", "Conditions": [ {{Is(Slim)}}, { "Type": "Not", "Condition": {{Is(Wide)}} } ] } } ] },
                { "Type": "Single", "Id": "{{Colour}}", "Name": "Colour", "ParentSetting": "{{Extras}}", "Condition": { "Type": "Or", "Conditions": [ {{Is(Slim)}}, {{Is(Lace)}} ] },
                  "Options": [ { "Id": "{{Red}}", "Name": "Red" }, { "Id": "{{Blue}}", "Name": "Blue" } ] }
              ]
            }
            """);
    }
}
