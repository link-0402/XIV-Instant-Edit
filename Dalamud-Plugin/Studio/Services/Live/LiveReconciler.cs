using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Live;

/// <summary>What one save of an item changes in the sidecar.</summary>
internal sealed class LivePlan
{
    /// <summary>Put in the sidecar, replacing any at the same option and game path.</summary>
    public List<ResourceReplacement> Set { get; } = new();

    /// <summary>Taken out of the sidecar.</summary>
    public List<(OptionRef Option, string GamePath)> Clear { get; } = new();

    /// <summary>Metadata entries put in the sidecar, replacing any edit of the same entry.</summary>
    public List<LiveManipulation> Write { get; } = new();

    /// <summary>Metadata edits taken out of the sidecar: the mod's entry goes back to what it had.</summary>
    public List<(OptionRef Option, string Identity)> Unwrite { get; } = new();

    /// <summary>Groups made here put in the sidecar, replacing any of the same id.</summary>
    public List<OwnedGroup> SetGroups { get; } = new();

    /// <summary>Groups made here taken out of the sidecar, by id.</summary>
    public List<string> ClearGroups { get; } = new();

    public bool IsEmpty => Set.Count == 0 && Clear.Count == 0 && Write.Count == 0 && Unwrite.Count == 0
                           && SetGroups.Count == 0 && ClearGroups.Count == 0;
}

/// <summary>What the reconciler knows of an item's metadata entries and groups beyond its two compiles.</summary>
internal sealed class LiveMetaState
{
    public static readonly LiveMetaState None = new();

    /// <summary>The entries the mod has for the item as read, by <see cref="ModMetaMerger.ManipulationKey"/>: only these are taken out when the item drops one.</summary>
    public IReadOnlySet<string> Holds { get; init; } = new HashSet<string>();

    /// <summary>Entries an earlier save of this item wrote or took out, by key.</summary>
    public IReadOnlyDictionary<string, (OptionRef Option, string Identity)> Applied { get; init; } = new Dictionary<string, (OptionRef Option, string Identity)>();

    /// <summary>Groups an earlier save of this item set or cleared, by id.</summary>
    public IReadOnlySet<string> AppliedGroups { get; init; } = new HashSet<string>();

    /// <summary>The sidecar's edit of each entry when the window first came to it (null: none).</summary>
    public IReadOnlyDictionary<string, LiveManipulation?> Before { get; init; } = new Dictionary<string, LiveManipulation?>();

    /// <summary>The sidecar's group of each id when the window first came to it (null: none).</summary>
    public IReadOnlyDictionary<string, OwnedGroup?> GroupsBefore { get; init; } = new Dictionary<string, OwnedGroup?>();
}

/// <summary>
/// Compares an edited item's compile with the compile of the item as read, key by key: what changed
/// is set, what was dropped is taken out of the mod, and what is back to how it was read gets the
/// sidecar entry it had before this window touched it.
/// </summary>
internal static class LiveReconciler
{
    private static readonly JsonSerializer Serializer = new();

    /// <param name="before">The sidecar's replacement at each key when the window first read it (null: none).</param>
    /// <param name="applied">Keys an earlier save of this item set or cleared, with the option and game path each is for.</param>
    /// <param name="shared">Keys another item's baseline uses too.</param>
    /// <param name="meta">The item's metadata entries and groups the mod has, and what earlier saves did to them.</param>
    public static LivePlan Plan(LiveCompile baseline, LiveCompile edited, IReadOnlyDictionary<string, ResourceReplacement?> before,
        IReadOnlyDictionary<string, (OptionRef Option, string GamePath)> applied, IReadOnlySet<string> shared, LiveMetaState? meta = null)
    {
        var plan = new LivePlan();
        if (edited.HeldWhole)
            return plan;
        // Held models claim nothing in the Eqdp tables, so the metadata waits until nothing is held.
        if (edited.Held.Count == 0)
            PlanMeta(plan, baseline, edited, meta ?? LiveMetaState.None);
        bool Held(string gamePath) => edited.HeldPaths.Contains(PathNormalizer.GamePath(gamePath));

        void Restore(string key, OptionRef option, string gamePath)
        {
            if (before.TryGetValue(key, out var prior) && prior != null)
                plan.Set.Add(prior.Clone());
            else
                plan.Clear.Add((option, gamePath));
        }

        foreach (var (key, recipe) in edited.Files)
        {
            if (!baseline.Files.TryGetValue(key, out var read) || !SameAsRead(read, recipe))
                plan.Set.Add(recipe);
            else if (applied.ContainsKey(key))
                Restore(key, OptionRef.Parse(recipe.Option), recipe.GamePath);
        }

        // A part moved into an option the mod doesn't have yet keeps its old entry until it can go there.
        foreach (var (key, read) in baseline.Files)
        {
            if (edited.Files.ContainsKey(key) || shared.Contains(key) || Held(read.GamePath)
                || edited.Unplaced.Contains(PathNormalizer.GamePath(read.GamePath)))
                continue;
            if (before.TryGetValue(key, out var prior) && prior is { IsNew: true })
                plan.Clear.Add((OptionRef.Parse(read.Option), read.GamePath));   // the plugin added it: nothing of the mod's to take out
            else
                plan.Set.Add(new ResourceReplacement { GamePath = read.GamePath, Option = read.Option, Removes = true });
        }

        foreach (var (key, place) in applied)
            if (!edited.Files.ContainsKey(key) && !baseline.Files.ContainsKey(key) && !Held(place.GamePath))
                Restore(key, place.Option, place.GamePath);

        return plan;
    }

    /// <summary>
    /// The metadata entries and groups, as the files are planned: a changed one is written, one set back
    /// to how it was read gets the sidecar's edit it had before (or none), and one the item dropped is
    /// taken out of the mod when the mod has it.
    /// </summary>
    private static void PlanMeta(LivePlan plan, LiveCompile baseline, LiveCompile edited, LiveMetaState meta)
    {
        static string KeyOf(LiveManipulation m) => ModMetaMerger.ManipulationKey(m.Option, m.Identity);

        void Restore(string key, OptionRef option, string identity)
        {
            if (meta.Before.TryGetValue(key, out var prior) && prior != null)
                plan.Write.Add(prior);
            else
                plan.Unwrite.Add((option, identity));
        }

        var read = new Dictionary<string, LiveManipulation>(StringComparer.Ordinal);
        foreach (var manipulation in baseline.Manipulations)
            read.TryAdd(KeyOf(manipulation), manipulation);
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var manipulation in edited.Manipulations)
        {
            var key = KeyOf(manipulation);
            wanted.Add(key);
            if (!read.TryGetValue(key, out var was) || !JToken.DeepEquals(was.Json, manipulation.Json))
                plan.Write.Add(manipulation);
            else if (meta.Applied.ContainsKey(key))
                Restore(key, manipulation.Option, manipulation.Identity);
        }
        foreach (var (key, was) in read)
        {
            if (wanted.Contains(key))
                continue;
            if (meta.Holds.Contains(key))
                plan.Write.Add(was with { Removes = true });
            else if (meta.Applied.ContainsKey(key))
                Restore(key, was.Option, was.Identity);
        }
        foreach (var (key, (option, identity)) in meta.Applied)
            if (!wanted.Contains(key) && !read.ContainsKey(key))
                Restore(key, option, identity);

        void RestoreGroup(string id)
        {
            if (meta.GroupsBefore.TryGetValue(id, out var prior) && prior != null)
                plan.SetGroups.Add(prior.Clone());
            else
                plan.ClearGroups.Add(id);
        }

        var readGroups = baseline.Groups.ToDictionary(g => g.Id.ToString(), g => ModMetaWriter.GroupJson(g), StringComparer.OrdinalIgnoreCase);
        var wantedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in edited.Groups)
        {
            var id = group.Id.ToString();
            var json = ModMetaWriter.GroupJson(group);
            wantedGroups.Add(id);
            if (!readGroups.TryGetValue(id, out var was) || was != json)
                plan.SetGroups.Add(new OwnedGroup { Id = id, Json = json, Label = edited.Label });
            else if (meta.AppliedGroups.Contains(id))
                RestoreGroup(id);
        }
        // A group the item no longer makes leaves the mod only when a save here made it; item removal takes the rest.
        foreach (var id in meta.AppliedGroups)
            if (!wantedGroups.Contains(id))
                RestoreGroup(id);
    }

    /// <summary>Two recipes make the same file: equal but for when they were made, whether the option had the path, and a material's id.</summary>
    internal static bool Same(ResourceReplacement a, ResourceReplacement b) => JToken.DeepEquals(Comparable(a), Comparable(b));

    /// <summary>
    /// Whether an item's recipe is the one it was read with. How a .tex's material reads it doesn't count: the mod's own
    /// files stay as they are when only their material changes.
    /// </summary>
    internal static bool SameAsRead(ResourceReplacement read, ResourceReplacement recipe)
    {
        var (a, b) = (Comparable(read), Comparable(recipe));
        if (!LiveCompiler.FromImage(read) && !LiveCompiler.FromImage(recipe))
        {
            a.Remove(nameof(ResourceReplacement.Reading));
            b.Remove(nameof(ResourceReplacement.Reading));
        }
        return JToken.DeepEquals(a, b);
    }

    private static JObject Comparable(ResourceReplacement recipe)
    {
        var json = JObject.FromObject(recipe, Serializer);
        json.Remove(nameof(ResourceReplacement.AddedAt));
        json.Remove(nameof(ResourceReplacement.IsNew));
        // Only a normal carries opacity, so nothing else is made again when that is read another way.
        if (recipe.Reading is { Type: not TextureType.Normal } && json[nameof(ResourceReplacement.Reading)] is JObject reading)
        {
            reading.Remove(nameof(TextureReading.AlphaThreshold));
            reading.Remove(nameof(TextureReading.Translucent));
        }
        (json[nameof(ResourceReplacement.Authored)] as JObject)?.Remove(nameof(MaterialSetup.Id));
        return json;
    }
}
