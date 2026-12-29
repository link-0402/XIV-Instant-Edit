using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace InstantEdit.Studio.Models;

/// <summary>
/// Where a builder session's document lives: the draft modpack in the plugin's settings
/// (<see cref="DraftStore"/>), or a mod that is open (shown only, until live saving).
/// </summary>
internal interface IPackStore
{
    /// <summary>Whether edits are saved: true for the draft; false for an open mod, which the builder only shows for now.</summary>
    bool Keeps { get; }

    List<PackGroup> Groups { get; }

    /// <summary>What the default files carry beside items (see <see cref="PackExtras"/>).</summary>
    PackExtras Extras { get; }

    string ModName { get; }
    string ModDescription { get; }

    /// <summary>Writes every item's set-up, the name and the description.</summary>
    void Save(IReadOnlyList<PortItem> items, string modName, string modDescription);
}

/// <summary>
/// The draft modpack, kept in the plugin's settings: which items are in it, the set-up saved per item
/// (also for items taken out again, so adding one back restores it), its groups, name, description and
/// mod id, and where the window was. User preferences (hair base textures, stash folders, author) stay on
/// <see cref="StudioSettings"/> itself.
/// </summary>
internal sealed class DraftStore : IPackStore
{
    private readonly StudioSettings _settings;
    private readonly Action _forgetReport;

    /// <param name="forgetReport">Forgets the last build's report, for a modpack that starts over.</param>
    public DraftStore(StudioSettings settings, Action forgetReport)
    {
        _settings     = settings;
        _forgetReport = forgetReport;
    }

    public bool Keeps => true;
    public List<PackGroup> Groups => _settings.PackGroups;
    public PackExtras Extras => _settings.PackExtras;
    public string ModName => _settings.ModName;
    public string ModDescription => _settings.ModDescription;

    /// <summary>Penumbra's tags of the built mod.</summary>
    public List<string> ModTags => _settings.ModTags;

    /// <summary>The author, version and website the built mod carries.</summary>
    public string ModAuthor  => _settings.ModAuthor;
    public string ModVersion => _settings.ModVersion;
    public string ModWebsite => _settings.ModWebsite;

    /// <summary>The subject keys of the items in the modpack, in order.</summary>
    public List<uint> Keys => _settings.ModpackItems;

    public int LastStage
    {
        get => _settings.LastStage;
        set => _settings.LastStage = value;
    }

    public uint LastItem
    {
        get => _settings.LastItemRowId;
        set => _settings.LastItemRowId = value;
    }

    /// <summary>Whether a set-up is saved for <paramref name="key"/>, in the modpack or kept from before it was removed.</summary>
    public bool HasSavedWork(uint key) => _settings.HasWork(key);

    /// <summary>Whether anything was ever saved for <paramref name="key"/>: false for an item added for the first time.</summary>
    public bool HasSavedSetup(uint key)
        => _settings.ModelsByItem.ContainsKey(key) || _settings.MaterialsByItem.ContainsKey(key) || _settings.MetaByItem.ContainsKey(key);

    /// <summary>
    /// The set-up saved for <paramref name="subject"/> (empty when there is none), with set-ups saved with
    /// shared or renamed mesh slots folded into plain materials; <paramref name="unused"/> names the
    /// materials no slot used.
    /// </summary>
    public PortItem Restore(PortSubject subject, out List<string> unused)
    {
        var key = subject.Key;
        var item = new PortItem(subject)
        {
            Models = _settings.ModelsByItem.TryGetValue(key, out var models)
                ? models.Select(m => m.Clone()).ToList()
                : new List<RaceModelEntry>(),
        };

        var materials = _settings.MaterialsByItem.TryGetValue(key, out var mats)
            ? mats.Select(m => m.Clone()).ToList()
            : new List<MaterialSetup>();
        var slots = _settings.ModelMaterialSlotsByItem.TryGetValue(key, out var s)
            ? s.Select(x => x.Clone()).ToList()
            : new List<ModelMaterialSlot>();
        item.Materials = MeshSlotFolding.Fold(materials, slots, out unused);
        item.Meta = _settings.MetaByItem.TryGetValue(key, out var meta) ? meta.Clone() : new ItemMeta();

        if (subject is AnimationSubject animation)
        {
            item.Animation = _settings.AnimationsByItem.TryGetValue(key, out var saved) ? saved.Clone() : AnimationSetup.For(animation.Target);
            item.Models.Clear();
            item.Materials.Clear();
        }
        return item;
    }

    /// <summary>
    /// Converts saved model-to-material links to one per mesh: every link saved per material slot of the
    /// file, once, then those of files that could not be read before. True (and saved) when any changed.
    /// </summary>
    public bool MigrateLinks(Func<string, IReadOnlyList<int>?> readMeshSlots)
    {
        if (_settings.MaterialLinkLayout < 1)
        {
            foreach (var models in _settings.ModelsByItem.Values)
                foreach (var model in models)
                    ModelMaterialLinks.ConvertSlotsToMeshes(model, readMeshSlots);
            _settings.MaterialLinkLayout = 1;
            _settings.Save();
            return true;
        }

        bool changed = false;
        foreach (var model in _settings.ModelsByItem.Values.SelectMany(models => models))
            changed |= ModelMaterialLinks.ConvertPending(model, readMeshSlots);
        if (changed)
            _settings.Save();
        return changed;
    }

    /// <summary>
    /// Marks the options' copies of set-ups saved before copies were marked, once. Of the parts of one race or material name,
    /// the first in the item's own place is the original, else the first in the list (a paste added at the end); the others
    /// in other places are its copies. A place no longer there counts as the default files, as it did. True (and saved) when it ran.
    /// </summary>
    public bool MarkOptionCopies()
    {
        if (_settings.OptionCopyLayout >= 1)
            return false;
        string Valid(string? place)
            => PackPlace.TryParse(place, out var g, out var o) && _settings.PackGroups.Find(group => group.Id == g)?.Find(o) != null ? place! : PackPlace.Default;
        foreach (var key in _settings.ModelsByItem.Keys.Concat(_settings.MaterialsByItem.Keys).Distinct())
        {
            var home = Valid(_settings.MetaByItem.GetValueOrDefault(key)?.Option);
            string PlaceOf(string? option) => option != null ? Valid(option) : home;
            if (_settings.ModelsByItem.TryGetValue(key, out var models))
                foreach (var race in models.Where(m => !m.UseVariants || m.UseDummy).GroupBy(m => m.RaceGender))
                {
                    var own = race.FirstOrDefault(m => PlaceOf(m.Option) == home) ?? race.First();
                    foreach (var copy in race.Where(m => PlaceOf(m.Option) != home && PlaceOf(m.Option) != PlaceOf(own.Option)))
                        copy.IsOptionCopy = true;
                }
            if (_settings.MaterialsByItem.TryGetValue(key, out var materials))
                foreach (var name in materials.GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var own = name.FirstOrDefault(m => PlaceOf(m.Option) == home) ?? name.First();
                    foreach (var copy in name.Where(m => PlaceOf(m.Option) != home && PlaceOf(m.Option) != PlaceOf(own.Option)))
                        copy.IsOptionCopy = true;
                }
        }
        _settings.OptionCopyLayout = 1;
        _settings.Save();
        return true;
    }

    public void Add(uint key)
    {
        if (!Keys.Contains(key))
            Keys.Add(key);
    }

    /// <summary>Takes an item out of the modpack; its saved set-up stays.</summary>
    public void Remove(uint key)
    {
        Keys.Remove(key);
        _settings.Save();
    }

    /// <summary>Gives an item's place in the modpack to another, and forgets the saved set-up it had: the set-up moved there.</summary>
    public void Move(uint from, uint to)
    {
        int at = Keys.IndexOf(from);
        if (at >= 0)
            Keys[at] = to;
        _settings.ModelsByItem.Remove(from);
        _settings.MaterialsByItem.Remove(from);
        _settings.ModelMaterialSlotsByItem.Remove(from);
        _settings.MetaByItem.Remove(from);
        _settings.AnimationsByItem.Remove(from);
        _settings.Save();
    }

    /// <summary>
    /// Starts a new modpack: every saved set-up is deleted, those of items taken out of it before included, and
    /// the groups, name, description and mod id go too. The last build's report is forgotten.
    /// </summary>
    public void Reset()
    {
        _settings.ModelsByItem.Clear();
        _settings.MaterialsByItem.Clear();
        _settings.ModelMaterialSlotsByItem.Clear();
        _settings.MetaByItem.Clear();
        _settings.AnimationsByItem.Clear();
        Keys.Clear();
        _settings.PackGroups.Clear();
        _settings.PackExtras     = new PackExtras();
        _settings.ModTags.Clear();
        _settings.ModName        = string.Empty;
        _settings.ModDescription = string.Empty;
        _settings.ModId          = null;
        _settings.Save();
        _forgetReport();   // the new modpack has not been built
    }

    /// <summary>The id the built mod carries, made once and kept until the modpack starts over.</summary>
    public Guid GetOrCreateModId()
    {
        if (_settings.ModId is not { } id)
        {
            id = Guid.NewGuid();
            _settings.ModId = id;
            _settings.Save();
        }
        return id;
    }

    /// <summary>Drops the mod id after a clean build: that mod is changed by opening it, and the next build makes another.</summary>
    public void ForgetModId()
    {
        if (_settings.ModId is { } id)
            _spentModIds.Add(id);
        _settings.ModId = null;
        _settings.Save();
    }

    /// <summary>The mod ids clean builds used: an undo never gives one back to the modpack.</summary>
    private readonly HashSet<Guid> _spentModIds = new();

    public void SaveSettings() => _settings.Save();

    public void Save(IReadOnlyList<PortItem> items, string modName, string modDescription)
    {
        Put(items, _settings.ModelsByItem, _settings.MaterialsByItem, _settings.ModelMaterialSlotsByItem, _settings.MetaByItem, _settings.AnimationsByItem);
        _settings.ModName        = modName;
        _settings.ModDescription = modDescription;
        _settings.Save();
    }

    /// <summary>Writes every item's set-up into the dictionaries the settings keep them in.</summary>
    private static void Put(IReadOnlyList<PortItem> items, IDictionary<uint, List<RaceModelEntry>> models, IDictionary<uint, List<MaterialSetup>> materials,
        IDictionary<uint, List<ModelMaterialSlot>> slots, IDictionary<uint, ItemMeta> metas, IDictionary<uint, AnimationSetup> animations)
    {
        foreach (var item in items)
        {
            models[item.Key]    = item.Models.Select(m => m.Clone()).ToList();
            materials[item.Key] = item.Materials.Select(m => m.Clone()).ToList();
            slots[item.Key]     = item.IdentitySlots();
            if (item.Meta.IsEmpty) metas.Remove(item.Key);
            else                   metas[item.Key] = item.Meta.Clone();
            if (item.Animation != null)
                animations[item.Key] = item.Animation.Clone();
        }
    }

    // ── Undo snapshots ───────────────────────────────────────────────────────

    /// <summary>Without type names: in a game where the plugin was reloaded they can name the types of its unloaded copy, which don't read back.</summary>
    private static readonly JsonSerializerSettings SnapshotJson = new();

    /// <summary>
    /// The draft as a save of <paramref name="items"/> would leave it in the settings, as text: every set-up kept (also
    /// of items taken out), the items, groups, name, description and mod id. Not the author, version and website: every
    /// mod you build shares them, and Settings sets them too, so an undo leaves them alone. Nothing is written.
    /// The same draft always gives the same text.
    /// </summary>
    public string Snapshot(IReadOnlyList<PortItem> items, string modName, string modDescription)
        => JsonConvert.SerializeObject(State(items, modName, modDescription), SnapshotJson);

    /// <summary>A <see cref="Snapshot"/> to keep in a file (see <see cref="SavedPacks"/>): without the mod id, and without the type names a file could abuse.</summary>
    public string SnapshotForFile(IReadOnlyList<PortItem> items, string modName, string modDescription)
    {
        var state = State(items, modName, modDescription);
        state.ModId = null;
        return JsonConvert.SerializeObject(state, FileJson);
    }

    /// <summary>What a <see cref="SnapshotForFile"/> holds, as a <see cref="Snapshot"/>; throws when it isn't one.</summary>
    public string FromFile(string text)
        => JsonConvert.SerializeObject(JsonConvert.DeserializeObject<DraftState>(text, FileJson) ?? throw new InvalidOperationException("The saved modpack is empty."), SnapshotJson);

    private static readonly JsonSerializerSettings FileJson = new() { NullValueHandling = NullValueHandling.Ignore };

    /// <summary>After a saved modpack was put in: its version and website, which a snapshot doesn't hold. It has not been built.</summary>
    public void Opened(SavedPack pack)
    {
        if (pack.Version.Length > 0)
            _settings.ModVersion = pack.Version;
        _settings.ModWebsite = pack.Website;
        _settings.Save();
        _forgetReport();
    }

    private DraftState State(IReadOnlyList<PortItem> items, string modName, string modDescription)
    {
        var state = new DraftState
        {
            ModelsByItem             = new(_settings.ModelsByItem),
            MaterialsByItem          = new(_settings.MaterialsByItem),
            ModelMaterialSlotsByItem = new(_settings.ModelMaterialSlotsByItem),
            MetaByItem               = new(_settings.MetaByItem),
            AnimationsByItem         = new(_settings.AnimationsByItem),
            ModpackItems             = Keys.ToList(),
            PackGroups               = Groups.ToList(),
            PackExtras               = Extras,
            ModTags                  = _settings.ModTags.ToList(),
            ModName                  = modName,
            ModDescription           = modDescription,
            ModId                    = _settings.ModId,
        };
        Put(items, state.ModelsByItem, state.MaterialsByItem, state.ModelMaterialSlotsByItem, state.MetaByItem, state.AnimationsByItem);
        return state;
    }

    /// <summary>
    /// Puts a <see cref="Snapshot"/> back into the settings: set-ups it doesn't have go, as on <see cref="Reset"/>. A mod id a
    /// clean build used since is not put back. Not saved: the caller saves once.
    /// </summary>
    public void Apply(string snapshot)
    {
        var state = JsonConvert.DeserializeObject<DraftState>(snapshot, SnapshotJson)
                    ?? throw new InvalidOperationException("An undo snapshot could not be read.");
        Refill(_settings.ModelsByItem, state.ModelsByItem);
        Refill(_settings.MaterialsByItem, state.MaterialsByItem);
        Refill(_settings.ModelMaterialSlotsByItem, state.ModelMaterialSlotsByItem);
        Refill(_settings.MetaByItem, state.MetaByItem);
        Refill(_settings.AnimationsByItem, state.AnimationsByItem);
        Keys.Clear();
        Keys.AddRange(state.ModpackItems);
        Groups.Clear();
        Groups.AddRange(state.PackGroups);
        _settings.PackExtras     = state.PackExtras;
        _settings.ModTags        = state.ModTags;
        _settings.ModName        = state.ModName;
        _settings.ModDescription = state.ModDescription;
        _settings.ModId          = state.ModId is { } id && _spentModIds.Contains(id) ? null : state.ModId;

        static void Refill<T>(Dictionary<uint, T> into, SortedDictionary<uint, T> from)
        {
            into.Clear();
            foreach (var (key, value) in from)
                into[key] = value;
        }
    }

    /// <summary>The draft's part of the settings, keyed in order so the same draft always reads the same.</summary>
    private sealed class DraftState
    {
        public SortedDictionary<uint, List<RaceModelEntry>> ModelsByItem { get; set; } = new();
        public SortedDictionary<uint, List<MaterialSetup>> MaterialsByItem { get; set; } = new();
        public SortedDictionary<uint, List<ModelMaterialSlot>> ModelMaterialSlotsByItem { get; set; } = new();
        public SortedDictionary<uint, ItemMeta> MetaByItem { get; set; } = new();
        public SortedDictionary<uint, AnimationSetup> AnimationsByItem { get; set; } = new();
        public List<uint> ModpackItems { get; set; } = new();
        public List<PackGroup> PackGroups { get; set; } = new();
        public PackExtras PackExtras { get; set; } = new();
        public List<string> ModTags { get; set; } = new();
        public string ModName { get; set; } = string.Empty;
        public string ModDescription { get; set; } = string.Empty;
        public Guid? ModId { get; set; }
    }
}
