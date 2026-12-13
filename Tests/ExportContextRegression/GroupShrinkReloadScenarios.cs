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
        public int ReloadThrows;
        public PenumbraApiEc InheritOffResult = PenumbraApiEc.Success;
        public PenumbraApiEc PicksResult = PenumbraApiEc.Success;

        public PenumbraApiEc Reload(string modDirectory)
        {
            Calls.Add("reload");
            if (ReloadThrows-- > 0)
                throw new NullReferenceException("penumbra");
            Loaded = AfterReload;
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

        var warnings = new List<string>();
        var errors = new List<string>();

        // Same group count: a plain reload, no settings read or written.
        var same = new FakePenumbra(threeInMeta) { AfterReload = null };
        same.Saved[CollectionA] = new(CollectionA, true, 5, new Dictionary<string, List<string>>());
        Require(Run(same, warnings, errors) == PenumbraApiEc.Success && same.Calls.SequenceEqual(["reload"]),
            "a reload that keeps the group count is a plain reload");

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

        KeepingPicks(threeInMeta, warnings, errors);
        UntouchedSingleGroups(twoInMeta, threeInMeta, warnings, errors);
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

        var toMulti = new FakePenumbra(folder) { Loaded = Colour(), AfterReload = Colour() };
        toMulti.Saved[CollectionA] = new(CollectionA, true, 1, new Dictionary<string, List<string>> { ["Colour"] = ["Blue"] });
        Require(Keeping(toMulti, warnings, errors) == PenumbraApiEc.Success && toMulti.Calls.SequenceEqual(["reload", "picks A Colour=Blue"]) && errors.Count == 0,
            "a group made multi-select keeps its picked option by name: " + string.Join(", ", toMulti.Calls));

        var toSingle = new FakePenumbra(folder) { Loaded = Colour(), AfterReload = Colour(), Single = ["Colour"] };
        toSingle.Saved[CollectionA] = new(CollectionA, true, 1, new Dictionary<string, List<string>> { ["Colour"] = ["Green", "Blue"] });
        toSingle.Saved[CollectionB] = new(CollectionB, true, 1, new Dictionary<string, List<string>> { ["Colour"] = [] });
        Require(Keeping(toSingle, warnings, errors) == PenumbraApiEc.Success && toSingle.Calls.SequenceEqual(["reload", "picks A Colour=Blue"])
                && errors.Count == 0 && warnings.Count == 0,
            "a group made single-select keeps the first of several picks in its order, and one with none is left on its first option: "
            + string.Join(", ", toSingle.Calls));
    }

    private static PenumbraApiEc Run(FakePenumbra penumbra, List<string> warnings, List<string> errors)
        => GroupShrinkReload.Run(penumbra, "Ring Mod", warnings.Add, errors.Add);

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
