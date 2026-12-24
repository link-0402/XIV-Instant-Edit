using System.Text.Json.Nodes;
using InstantEdit.Services.PenumbraMods;
using Penumbra.Api.Enums;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// <see cref="GroupShrinkReload"/>: a reload that leaves a mod with fewer groups sets every collection's own
/// settings aside around the reload and puts them back by name; any other reload is a plain one. A reload
/// after a reorder (<see cref="GroupShrinkReload.RunKeepingPicks"/>) puts only the picks back by name.
/// </summary>
internal static class GroupShrinkReloadScenarios
{
    private static readonly Guid CollectionA = Guid.Parse("7d3c1f0e-52a4-4b8e-9f61-0c2b8a4e7d15");
    private static readonly Guid CollectionB = Guid.Parse("b9e04a62-1d7f-4c35-8a2e-6f9d13c5b0a8");
    private static readonly Guid CollectionC = Guid.Parse("3f6a8d21-c4b9-47e0-b1d5-92e7a0f4c36b");

    private sealed class FakePenumbra(string folder) : GroupShrinkReload.IPenumbra
    {
        public readonly List<string> Calls = [];
        public Dictionary<string, string[]>? Loaded = new() { ["Top"] = ["Plain", "Lace"], ["Glow"] = ["Off", "On"], ["Belt"] = ["None", "Gold"] };
        public Dictionary<string, string[]>? AfterReload = new() { ["Top"] = ["Plain"], ["Belt"] = ["None", "Gold"] };
        public readonly Dictionary<Guid, GroupShrinkReload.OwnSettings> Saved = [];
        public HashSet<string> Single = [];
        /// <summary>The single-select groups after the reload, when it changes them.</summary>
        public HashSet<string>? SingleAfter;
        public int ReloadThrows;
        public string? Throws;
        public PenumbraApiEc InheritOffResult = PenumbraApiEc.Success;
        public PenumbraApiEc PicksResult = PenumbraApiEc.Success;

        public PenumbraApiEc Reload(string modDirectory)
        {
            Calls.Add("reload");
            if (ReloadThrows-- > 0)
                throw new NullReferenceException("penumbra");
            Loaded = AfterReload;
            Single = SingleAfter ?? Single;
            return PenumbraApiEc.Success;
        }

        public string? FolderOf(string modDirectory) => folder;
        public IReadOnlyDictionary<string, string[]>? LoadedGroups(string modDirectory) => Loaded;
        public IReadOnlySet<string> SingleGroups(string modDirectory) => Single;
        public IEnumerable<Guid> Collections() => [CollectionA, CollectionB, CollectionC];
        public GroupShrinkReload.OwnSettings? Own(Guid collection, string modDirectory) => Saved.GetValueOrDefault(collection);

        public PenumbraApiEc Inherit(Guid collection, string modDirectory, bool inherit)
        {
            Calls.Add($"inherit {Name(collection)} {inherit}");
            if (Throws == Calls[^1])
                throw new InvalidOperationException("penumbra");
            return inherit ? PenumbraApiEc.Success : InheritOffResult;
        }

        public PenumbraApiEc SetEnabled(Guid collection, string modDirectory, bool enabled)
        {
            Calls.Add($"enabled {Name(collection)} {enabled}");
            return PenumbraApiEc.Success;
        }

        public PenumbraApiEc SetPriority(Guid collection, string modDirectory, int priority)
        {
            Calls.Add($"priority {Name(collection)} {priority}");
            return PenumbraApiEc.Success;
        }

        public PenumbraApiEc SetPicks(Guid collection, string modDirectory, string group, IReadOnlyList<string> options)
        {
            Calls.Add($"picks {Name(collection)} {group}={string.Join("|", options)}");
            return PicksResult;
        }

        private static string Name(Guid collection) => collection == CollectionA ? "A" : collection == CollectionB ? "B" : "C";
    }

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "group-shrink-reload");
        Directory.CreateDirectory(root);

        var twoInMeta = Folder(root, "two-in-meta", """{"FileVersion":4,"Name":"Ring Mod","Groups":[{"Name":"Top"},{"Name":"Belt"}]}""");
        var threeInMeta = Folder(root, "three-in-meta", """{"FileVersion":4,"Name":"Ring Mod","Groups":[{"Name":"Top"},{"Name":"Glow"},{"Name":"Belt"}]}""");
        var groupFiles = Folder(root, "group-files", """{"FileVersion":3,"Name":"Ring Mod"}""");
        File.WriteAllText(Path.Combine(groupFiles, "group_001_top.json"), "{}");
        File.WriteAllText(Path.Combine(groupFiles, "group_002_belt.json"), "{}");

        Require(GroupShrinkReload.GroupCountOnDisk(twoInMeta) == 2, "meta.json's Groups array is the group count");
        Require(GroupShrinkReload.GroupCountOnDisk(groupFiles) == 2, "without a Groups array the group_*.json files are counted");
        Require(GroupShrinkReload.GroupCountOnDisk(Path.Combine(root, "missing")) is null, "a missing folder has no count");

        NewToggles(Path.Combine(root, "new-toggles"));

        var warnings = new List<string>();
        var errors = new List<string>();

        // Same group count: a plain reload, no settings read or written.
        var same = new FakePenumbra(threeInMeta);
        same.AfterReload = same.Loaded;
        same.Saved[CollectionA] = new(CollectionA, true, 5, new Dictionary<string, List<string>>());
        Require(Run(same, warnings, errors) == PenumbraApiEc.Success && same.Calls.SequenceEqual(["reload"]),
            "a reload that keeps the group count is a plain reload");

        // Penumbra answers Success for a meta.json it refused, and takes the mod off its list.
        foreach (var folder in new[] { threeInMeta, twoInMeta })
        {
            var refused = new FakePenumbra(folder) { AfterReload = null };
            var refusedKeeping = new FakePenumbra(folder) { AfterReload = null };
            Require(Refuses(() => Run(refused, warnings, errors)) && Refuses(() => Keeping(refusedKeeping, warnings, errors)),
                "a reload after which Penumbra no longer knows the mod isn't a success");
        }
        var unknown = new FakePenumbra(threeInMeta) { Loaded = null, AfterReload = null };
        Require(Run(unknown, warnings, errors) == PenumbraApiEc.Success, "a mod Penumbra didn't know before says nothing about the reload");

        // Fewer groups, but no collection has own settings: a plain reload.
        var unset = new FakePenumbra(twoInMeta);
        Require(Run(unset, warnings, errors) == PenumbraApiEc.Success && unset.Calls.SequenceEqual(["reload"]),
            "a reload with fewer groups and no own settings is a plain reload");

        // Fewer groups with own settings in two collections: set aside, reload, put back by name.
        var shrink = new FakePenumbra(twoInMeta);
        shrink.Saved[CollectionA] = new(CollectionA, true, 7, new Dictionary<string, List<string>>
            { ["Top"] = ["Lace"], ["Glow"] = ["On"], ["Belt"] = ["Gold"] });
        shrink.Saved[CollectionC] = new(CollectionC, false, 2, new Dictionary<string, List<string>> { ["Belt"] = ["None"] });
        Require(Run(shrink, warnings, errors) == PenumbraApiEc.Success, "the set-aside reload succeeds");
        Require(shrink.Calls.SequenceEqual([
                "inherit A True", "inherit C True", "reload",
                "inherit A False", "enabled A True", "priority A 7", "picks A Belt=Gold",
                "inherit C False", "enabled C False", "priority C 2", "picks C Belt=None",
            ]),
            "own settings are set aside before the reload and put back after it, the removed group and the removed option skipped: "
            + string.Join(", ", shrink.Calls));
        Require(errors.Count == 0 && warnings.Count == 0, "a clean set-aside reload logs nothing");

        // The reload throws: the settings still go back, and the exception reaches the caller.
        var throws = new FakePenumbra(twoInMeta) { ReloadThrows = 1, AfterReload = null };
        throws.Loaded = new() { ["Top"] = ["Plain", "Lace"], ["Glow"] = ["Off", "On"], ["Belt"] = ["None", "Gold"] };
        throws.Saved[CollectionB] = new(CollectionB, true, 1, new Dictionary<string, List<string>> { ["Glow"] = ["On"] });
        var rethrown = false;
        try { Run(throws, warnings, errors); }
        catch (NullReferenceException) { rethrown = true; }
        Require(rethrown && throws.Calls.Contains("inherit B False") && throws.Calls.Contains("picks B Glow=On"),
            "a throwing reload still puts the settings back, then rethrows");

        // The mod is gone after the reload: the settings can't go back, so they are logged and the reload fails.
        var gone = new FakePenumbra(twoInMeta) { InheritOffResult = PenumbraApiEc.ModMissing };
        gone.Saved[CollectionA] = new(CollectionA, true, 4, new Dictionary<string, List<string>> { ["Top"] = ["Lace"] });
        Require(Run(gone, warnings, errors) == PenumbraApiEc.UnknownError && errors.Count == 1 &&
                errors[0].Contains("priority 4", StringComparison.Ordinal) && errors[0].Contains("Top = Lace", StringComparison.Ordinal),
            "settings that can't be put back are logged in full and the reload reports a failure");
        errors.Clear();

        // Stuck: the counts already match, but Penumbra throws on every reload until the settings are set aside.
        var stuck = new FakePenumbra(twoInMeta) { ReloadThrows = 1 };
        stuck.Loaded = new() { ["Top"] = ["Plain"], ["Belt"] = ["None", "Gold"] };
        stuck.Saved[CollectionA] = new(CollectionA, true, 3, new Dictionary<string, List<string>> { ["Belt"] = ["Gold"] });
        Require(Run(stuck, warnings, errors) == PenumbraApiEc.Success && warnings.Count == 1 &&
                stuck.Calls.SequenceEqual(["reload", "inherit A True", "reload", "inherit A False", "enabled A True", "priority A 3", "picks A Belt=Gold"]),
            "a throwing reload with own settings is retried with them set aside: " + string.Join(", ", stuck.Calls));

        // A throwing reload with no own settings anywhere is not retried.
        var bare = new FakePenumbra(twoInMeta) { ReloadThrows = 1 };
        bare.Loaded = new() { ["Top"] = ["Plain"], ["Belt"] = ["None", "Gold"] };
        var bareThrown = false;
        try { Run(bare, warnings, errors); }
        catch (NullReferenceException) { bareThrown = true; }
        Require(bareThrown && bare.Calls.SequenceEqual(["reload"]), "without own settings a throwing reload is passed on");

        FailedCalls(twoInMeta, threeInMeta, warnings, errors);
        MovedOnDisk(root, warnings, errors);
        KeepingPicks(threeInMeta, warnings, errors);
        UntouchedSingleGroups(twoInMeta, threeInMeta, warnings, errors);
    }

    /// <summary>One collection's failed call, or groups Penumbra can't name after the reload, never keeps another collection's settings away unlogged.</summary>
    private static void FailedCalls(string twoInMeta, string threeInMeta, List<string> warnings, List<string> errors)
    {
        FakePenumbra Shrinking(string? fails)
        {
            warnings.Clear();
            errors.Clear();
            var fake = new FakePenumbra(twoInMeta) { Throws = fails };
            foreach (var collection in new[] { CollectionA, CollectionB, CollectionC })
                fake.Saved[collection] = new(collection, true, 4, new Dictionary<string, List<string>> { ["Belt"] = ["Gold"] });
            return fake;
        }

        var setAside = Shrinking("inherit B True");
        var thrown = false;
        try { Run(setAside, warnings, errors); }
        catch (InvalidOperationException) { thrown = true; }
        Require(thrown && !setAside.Calls.Contains("reload") && setAside.Calls.Contains("picks A Belt=Gold") && setAside.Calls.Contains("picks B Belt=Gold") &&
                !setAside.Calls.Contains("inherit C True") && errors.Count == 0,
            "a collection that can't be set aside stops the reload, and the ones set aside get their settings back: " + string.Join(", ", setAside.Calls));

        var restore = Shrinking("inherit A False");
        Require(Run(restore, warnings, errors) == PenumbraApiEc.UnknownError && restore.Calls.Contains("picks B Belt=Gold") &&
                restore.Calls.Contains("picks C Belt=Gold") && errors.Count == 1 && errors[0].Contains("Belt = Gold", StringComparison.Ordinal),
            "a collection whose settings can't go back is logged, and the next ones still get theirs: " + string.Join(", ", restore.Calls));

        var unnamed = Shrinking(null);
        unnamed.AfterReload = null;
        Require(Run(unnamed, warnings, errors) == PenumbraApiEc.UnknownError && errors.Count == 3,
            "picks that can't go back because Penumbra doesn't list the groups are logged");

        errors.Clear();
        var reorder = new FakePenumbra(threeInMeta) { AfterReload = null };
        reorder.Saved[CollectionA] = new(CollectionA, true, 4, new Dictionary<string, List<string>> { ["Belt"] = ["Gold"] });
        Require(Refuses(() => Keeping(reorder, warnings, errors)) && errors.Count == 1, "after a reorder too");
        warnings.Clear();
        errors.Clear();
    }

    /// <summary>
    /// A write that keeps the group count but puts a group or option at another place: Penumbra keeps picks by position, so a plain
    /// reload would leave other options picked.
    /// </summary>
    private static void MovedOnDisk(string root, List<string> warnings, List<string> errors)
    {
        static Dictionary<string, List<string>> Picks(string group, params string[] options) => new() { [group] = [.. options] };
        string OnDisk(string name, string groups) => Folder(root, name, "{\"FileVersion\":4,\"Name\":\"Ring Mod\",\"DefaultData\":{},\"Groups\":[" + groups + "]}");

        // A removed part toggle: every later one moves down a bit.
        var toggles = new FakePenumbra(OnDisk("moved-toggles", """{"Name":"Parts","Type":"Multi","Options":[{"Name":"atrx_b"},{"Name":"atrx_c"}]}"""))
        {
            Loaded = new() { ["Parts"] = ["atrx_a", "atrx_b", "atrx_c"] }, AfterReload = new() { ["Parts"] = ["atrx_b", "atrx_c"] },
        };
        toggles.Saved[CollectionA] = new(CollectionA, true, 1, Picks("Parts", "atrx_b"));
        toggles.Saved[CollectionB] = new(CollectionB, true, 1, Picks("Parts", "atrx_a"));
        Require(Run(toggles, warnings, errors) == PenumbraApiEc.Success && toggles.Calls.SequenceEqual(["reload", "picks A Parts=atrx_b", "picks B Parts="]),
            "a toggle that moved stays on, and one that is gone doesn't turn on the one in its place: " + string.Join(", ", toggles.Calls));

        // The last option of a combining group removed: Penumbra would cut the pick to the highest combination left, which has the others on.
        var layers = new FakePenumbra(OnDisk("moved-layers", """{"Name":"Layers","Type":"Combining","Options":[{"Name":"Belt"},{"Name":"Cape"}]}"""))
        {
            Loaded = new() { ["Layers"] = ["Belt", "Cape", "Gem"] }, AfterReload = new() { ["Layers"] = ["Belt", "Cape"] },
        };
        layers.Saved[CollectionA] = new(CollectionA, true, 1, Picks("Layers", "Gem"));
        layers.Saved[CollectionB] = new(CollectionB, true, 1, Picks("Layers", "Cape", "Gem"));
        Require(Run(layers, warnings, errors) == PenumbraApiEc.Success && layers.Calls.SequenceEqual(["reload", "picks A Layers=", "picks B Layers=Cape"]),
            "a combining group's last option gone turns no other one on: " + string.Join(", ", layers.Calls));

        // A separator put between the sizes.
        var sizes = new FakePenumbra(OnDisk("moved-sizes",
            """{"Name":"Size","Type":"Single","Options":[{"Name":"Original"},{"Name":"----------"},{"Name":"Small"},{"Name":"Large"}]}"""))
        {
            Loaded = new() { ["Size"] = ["Original", "Small", "Large"] }, AfterReload = new() { ["Size"] = ["Original", "----------", "Small", "Large"] },
            Single = ["Size"],
        };
        sizes.Saved[CollectionA] = new(CollectionA, true, 1, Picks("Size", "Large"));
        Require(Run(sizes, warnings, errors) == PenumbraApiEc.Success && sizes.Calls.SequenceEqual(["reload", "picks A Size=Large"]),
            "a size that moved stays picked: " + string.Join(", ", sizes.Calls));

        // One group gone, another added at the end: the new one takes the place, and so the setting, of the one that moved up.
        var swapped = new FakePenumbra(OnDisk("moved-groups",
            """{"Name":"Colors","Type":"Single","Options":[{"Name":"Red"},{"Name":"Blue"}]},{"Name":"Parts (ATR)","Type":"Multi","DefaultSettings":2,"Options":[{"Name":"atrx_a"},{"Name":"atrx_b"}]}"""))
        {
            Loaded = new() { ["Parts (IMC)"] = ["A", "B"], ["Colors"] = ["Red", "Blue"] },
            AfterReload = new() { ["Colors"] = ["Red", "Blue"], ["Parts (ATR)"] = ["atrx_a", "atrx_b"] }, Single = ["Colors"],
        };
        swapped.Saved[CollectionA] = new(CollectionA, true, 1, new Dictionary<string, List<string>> { ["Parts (IMC)"] = ["A"], ["Colors"] = ["Blue"] });
        Require(Run(swapped, warnings, errors) == PenumbraApiEc.Success &&
                swapped.Calls.SequenceEqual(["reload", "picks A Colors=Blue", "picks A Parts (ATR)=atrx_b"]),
            "a group that moved keeps its pick, and the new one in its place gets its default: " + string.Join(", ", swapped.Calls));

        // Only a rename or an option added at the end: every place still holds what it held.
        var stays = new FakePenumbra(OnDisk("moved-none", """{"Name":"Colors","Type":"Single","Options":[{"Name":"Ruby"},{"Name":"Blue"},{"Name":"Green"}]}"""))
        {
            Loaded = new() { ["Colors"] = ["Red", "Blue"] }, AfterReload = new() { ["Colors"] = ["Ruby", "Blue", "Green"] }, Single = ["Colors"],
        };
        stays.Saved[CollectionA] = new(CollectionA, true, 1, Picks("Colors", "Red"));
        Require(Run(stays, warnings, errors) == PenumbraApiEc.Success && stays.Calls.SequenceEqual(["reload"]) && errors.Count == 0 && warnings.Count == 0,
            "a rename or an added option is a plain reload");

        // Only the group that moved gets its picks again: by name, the second of two options called Blue would become the first.
        var twins = new FakePenumbra(OnDisk("moved-twins",
            """{"Name":"Colors","Type":"Single","Options":[{"Name":"Blue"},{"Name":"Blue"},{"Name":"Red"}]},{"Name":"Glow","Type":"Multi","Options":[{"Name":"On"}]},{"Name":"Belt","Type":"Multi","Options":[{"Name":"Gold"}]}"""))
        {
            Loaded = new() { ["Colors"] = ["Blue", "Blue"], ["Belt"] = ["Gold"] },
            AfterReload = new() { ["Colors"] = ["Blue", "Blue", "Red"], ["Glow"] = ["On"], ["Belt"] = ["Gold"] }, Single = ["Colors"],
        };
        twins.Saved[CollectionA] = new(CollectionA, true, 1, new Dictionary<string, List<string>> { ["Colors"] = ["Blue"], ["Belt"] = ["Gold"] });
        Require(Run(twins, warnings, errors) == PenumbraApiEc.Success && twins.Calls.Contains("picks A Belt=Gold") &&
                !twins.Calls.Any(call => call.StartsWith("picks A Colors", StringComparison.Ordinal)),
            "a group that stayed in place keeps the pick Penumbra kept for it: " + string.Join(", ", twins.Calls));

        // Renamed and moved at once, as an older meta.json put back can do.
        var renamed = new FakePenumbra(OnDisk("moved-renamed",
            """{"Name":"Belt","Type":"Multi","Options":[{"Name":"Gold"}]},{"Name":"Parts","Type":"Multi","Options":[{"Name":"Hood"},{"Name":"Scarf"}]}"""))
        {
            Loaded = new() { ["Parts"] = ["atrx_hood", "Scarf"], ["Belt"] = ["Gold"] },
            AfterReload = new() { ["Belt"] = ["Gold"], ["Parts"] = ["Hood", "Scarf"] },
        };
        renamed.Saved[CollectionA] = new(CollectionA, true, 1, Picks("Parts", "atrx_hood"));
        Require(Run(renamed, warnings, errors) == PenumbraApiEc.Success && renamed.Calls.SequenceEqual(["reload", "picks A Parts=Hood"]),
            "a renamed option stays picked when its group moved: " + string.Join(", ", renamed.Calls));
    }

    /// <summary>A single-select group that stays so gets its one noted pick back by name, through either reload.</summary>
    private static void UntouchedSingleGroups(string twoInMeta, string threeInMeta, List<string> warnings, List<string> errors)
    {
        warnings.Clear();
        errors.Clear();

        var shrink = new FakePenumbra(twoInMeta) { Single = ["Top", "Belt"] };
        shrink.Saved[CollectionA] = new(CollectionA, true, 7, new Dictionary<string, List<string>> { ["Top"] = ["Plain"], ["Belt"] = ["Gold"] });
        Require(Run(shrink, warnings, errors) == PenumbraApiEc.Success
                && shrink.Calls.SequenceEqual(["inherit A True", "reload", "inherit A False", "enabled A True", "priority A 7", "picks A Top=Plain", "picks A Belt=Gold"])
                && errors.Count == 0,
            "a set-aside reload puts a single-select group's one pick back as it was: " + string.Join(", ", shrink.Calls));

        var reorder = new FakePenumbra(threeInMeta) { Single = ["Top", "Belt"], AfterReload = new() { ["Belt"] = ["Gold", "None"], ["Top"] = ["Lace", "Plain"] } };
        reorder.Saved[CollectionA] = new(CollectionA, true, 7, new Dictionary<string, List<string>> { ["Top"] = ["Plain"], ["Belt"] = ["None"] });
        Require(Keeping(reorder, warnings, errors) == PenumbraApiEc.Success
                && reorder.Calls.SequenceEqual(["reload", "picks A Top=Plain", "picks A Belt=None"]) && errors.Count == 0,
            "a reorder puts a single-select group's one pick back by name as it was: " + string.Join(", ", reorder.Calls));
    }

    /// <summary><see cref="GroupShrinkReload.RunKeepingPicks"/>: a reorder keeps every group, so nothing is set aside and the picks go back by name.</summary>
    private static void KeepingPicks(string folder, List<string> warnings, List<string> errors)
    {
        Dictionary<string, string[]> Reordered() => new() { ["Belt"] = ["Gold", "None"], ["Top"] = ["Lace", "Plain"], ["Glow"] = ["Off", "On"] };
        warnings.Clear();
        errors.Clear();

        var reorder = new FakePenumbra(folder) { AfterReload = Reordered() };
        reorder.Saved[CollectionA] = new(CollectionA, true, 7, new Dictionary<string, List<string>> { ["Top"] = ["Lace"], ["Belt"] = ["Gold"] });
        reorder.Saved[CollectionC] = new(CollectionC, false, 2, new Dictionary<string, List<string>> { ["Belt"] = ["None"] });
        Require(Keeping(reorder, warnings, errors) == PenumbraApiEc.Success
                && reorder.Calls.SequenceEqual(["reload", "picks A Top=Lace", "picks A Belt=Gold", "picks C Belt=None"])
                && warnings.Count == 0 && errors.Count == 0,
            "a reorder reloads plainly and puts each collection's own picks back by name: " + string.Join(", ", reorder.Calls));

        var unset = new FakePenumbra(folder) { AfterReload = Reordered() };
        Require(Keeping(unset, warnings, errors) == PenumbraApiEc.Success && unset.Calls.SequenceEqual(["reload"]),
            "a reorder no collection has own settings for is a plain reload");

        // Picks Penumbra won't take back are logged with their names; the reload itself went through.
        var refused = new FakePenumbra(folder) { AfterReload = Reordered(), PicksResult = PenumbraApiEc.ModMissing };
        refused.Saved[CollectionB] = new(CollectionB, true, 1, new Dictionary<string, List<string>> { ["Glow"] = ["On"] });
        Require(Keeping(refused, warnings, errors) == PenumbraApiEc.Success && errors.Count == 1 && errors[0].Contains("Glow = On", StringComparison.Ordinal),
            "picks that can't be put back after a reorder are logged in full");
        errors.Clear();

        // Penumbra throws on the reload: retried with the settings set aside, as a shrinking reload is.
        var stuck = new FakePenumbra(folder) { ReloadThrows = 1, AfterReload = Reordered() };
        stuck.Saved[CollectionA] = new(CollectionA, true, 3, new Dictionary<string, List<string>> { ["Belt"] = ["Gold"] });
        Require(Keeping(stuck, warnings, errors) == PenumbraApiEc.Success && warnings.Count == 1 &&
                stuck.Calls.SequenceEqual(["reload", "inherit A True", "reload", "inherit A False", "enabled A True", "priority A 3", "picks A Belt=Gold"]),
            "a reorder whose reload throws is retried with the own settings set aside: " + string.Join(", ", stuck.Calls));

        var bare = new FakePenumbra(folder) { ReloadThrows = 1 };
        var thrown = false;
        try { Keeping(bare, warnings, errors); }
        catch (NullReferenceException) { thrown = true; }
        Require(thrown && bare.Calls.SequenceEqual(["reload"]), "without own settings a reorder's throwing reload is passed on");

        SwitchedGroupType(folder, warnings, errors);
    }

    /// <summary>A group switched between single and multi-select keeps each collection's picks by name: a single-select group the first of them.</summary>
    private static void SwitchedGroupType(string folder, List<string> warnings, List<string> errors)
    {
        Dictionary<string, string[]> Colour() => new() { ["Colour"] = ["Red", "Blue", "Green"] };
        warnings.Clear();
        errors.Clear();

        var toMulti = new FakePenumbra(folder) { Loaded = Colour(), AfterReload = Colour(), Single = ["Colour"], SingleAfter = [] };
        toMulti.Saved[CollectionA] = new(CollectionA, true, 1, new Dictionary<string, List<string>> { ["Colour"] = ["Blue"] });
        Require(Keeping(toMulti, warnings, errors) == PenumbraApiEc.Success && toMulti.Calls.SequenceEqual(["reload", "picks A Colour=Blue"]) && errors.Count == 0,
            "a group made multi-select keeps its picked option by name: " + string.Join(", ", toMulti.Calls));

        var toSingle = new FakePenumbra(folder) { Loaded = Colour(), AfterReload = Colour(), SingleAfter = ["Colour"] };
        toSingle.Saved[CollectionA] = new(CollectionA, true, 1, new Dictionary<string, List<string>> { ["Colour"] = ["Green", "Blue"] });
        toSingle.Saved[CollectionB] = new(CollectionB, true, 1, new Dictionary<string, List<string>> { ["Colour"] = [] });
        Require(Keeping(toSingle, warnings, errors) == PenumbraApiEc.Success && toSingle.Calls.SequenceEqual(["reload", "picks A Colour=Blue"])
                && errors.Count == 0 && warnings.Count == 0,
            "a group made single-select keeps the first of several picks in its order, and one with none is left on its first option: "
            + string.Join(", ", toSingle.Calls));
    }

    /// <summary>
    /// The part toggles an export adds to a group the mod has: the ones on by default are turned on in collections with their own settings,
    /// which keep every other pick, and custom ones start off with a warning that names them.
    /// </summary>
    private static void NewToggles(string folder)
    {
        const string top = "chara/equipment/e0123/model/c0201e0123_top.mdl", otherRace = "chara/equipment/e0123/model/c0401e0123_top.mdl";
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "meta.json"), ModMetadata.CreateV4ModMetadata("Ring Mod", "", "", "", new JsonObject()).ToJsonString());
        var entry = AttributeGroupService.ImcEntry(1, 0, 0, 0, 1023, 0);
        var warnings = new List<string>();
        IReadOnlyList<(string Group, string Option)> Export(string path, string[] tags, string? file = null)
        {
            warnings.Clear();
            return AttributeGroupService.AddExportOptions(folder, path, warnings,
                () => AttributeGroupService.WriteAttributeGroupsForRegression(folder, path, tags, null, [], [entry, entry], file, ownShare: file is not null));
        }

        var first = Export(top, ["atr_tv_a", "atr_tv_b"]);
        Require(first.Select(option => option.Option).SequenceEqual(["A", "B"]) && warnings.Count == 0, "new toggles: a first export's regular toggles are new and on");
        var group = first[0].Group;
        var added = Export(otherRace, ["atr_tv_a", "atr_tv_c"]);
        Require(added.SequenceEqual([(group, "C")]) && warnings.Count == 0, "new toggles: another race's export adds only the option the group didn't have");

        var penumbra = new FakePenumbra(folder);
        penumbra.Saved[CollectionA] = new(CollectionA, true, 0, new Dictionary<string, List<string>> { [group] = ["A"], ["Belt"] = ["None"] });
        penumbra.Saved[CollectionC] = new(CollectionC, false, 0, new Dictionary<string, List<string>> { [group] = ["A", "B", "C"] });
        GroupShrinkReload.TurnOn(penumbra, "Ring Mod", added);
        Require(penumbra.Calls.SequenceEqual([$"picks A {group}=A|C"]),
            "new toggles: a new option is turned on where a collection has its own settings, and one the user has off stays off: " + string.Join(", ", penumbra.Calls));

        added = Export(top, ["atr_tv_a", "atr_tv_d", "atrx_belt"], "Files/mashup.mdl");
        Require(added.SequenceEqual([(group, "D")]) && warnings.Count == 1 && warnings[0].Contains("atrx_belt", StringComparison.Ordinal),
            "new toggles: a mashup's regular toggle is on, and its custom one, which starts off, is named in a warning: " + string.Join("; ", warnings));
        Require(Export(top, ["atr_tv_a", "atr_tv_d", "atrx_belt"], "Files/mashup.mdl").Count == 0 && warnings.Count == 0,
            "new toggles: exporting again adds none and warns of none");
        Export(top, ["atrx_belt", "atrx_cape", "atrx_scarf"], "Files/mashup.mdl");
        Require(warnings.Count == 1 && warnings[0].Contains("atrx_cape", StringComparison.Ordinal) && warnings[0].Contains("atrx_scarf", StringComparison.Ordinal) &&
                !warnings[0].Contains("atrx_belt", StringComparison.Ordinal), "new toggles: several that start off share one warning");
        Export(top, ["atr_cape"]);
        Require(warnings.Count == 1, "new toggles: groups that can't be written are a warning");
    }

    private static PenumbraApiEc Run(FakePenumbra penumbra, List<string> warnings, List<string> errors)
        => GroupShrinkReload.Run(penumbra, "Ring Mod", warnings.Add, errors.Add);

    private static bool Refuses(Action reload)
    {
        try { reload(); return false; }
        catch (InvalidDataException) { return true; }
    }

    private static PenumbraApiEc Keeping(FakePenumbra penumbra, List<string> warnings, List<string> errors)
        => GroupShrinkReload.RunKeepingPicks(penumbra, "Ring Mod", warnings.Add, errors.Add);

    private static string Folder(string root, string name, string meta)
    {
        var folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "meta.json"), meta);
        return folder;
    }
}
