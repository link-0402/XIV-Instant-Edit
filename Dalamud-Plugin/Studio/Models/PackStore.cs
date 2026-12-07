using System;
using System.Collections.Generic;
using System.Linq;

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
    public string ModName => _settings.ModName;
    public string ModDescription => _settings.ModDescription;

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

    /// <summary>
    /// Starts a new modpack: the set-ups of <paramref name="keys"/> and of every item in it are deleted, and
    /// the groups, name, description and mod id go too. The last build's report is forgotten.
    /// </summary>
    public void Reset(IEnumerable<uint> keys)
    {
        foreach (var key in keys.Concat(Keys).Distinct().ToList())
        {
            _settings.ModelsByItem.Remove(key);
            _settings.MaterialsByItem.Remove(key);
            _settings.ModelMaterialSlotsByItem.Remove(key);
            _settings.MetaByItem.Remove(key);
            _settings.AnimationsByItem.Remove(key);
        }
        Keys.Clear();
        _settings.PackGroups.Clear();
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
        _settings.ModId = null;
        _settings.Save();
    }

    public void SaveSettings() => _settings.Save();

    public void Save(IReadOnlyList<PortItem> items, string modName, string modDescription)
    {
        foreach (var item in items)
        {
            _settings.ModelsByItem[item.Key]             = item.Models.Select(m => m.Clone()).ToList();
            _settings.MaterialsByItem[item.Key]          = item.Materials.Select(m => m.Clone()).ToList();
            _settings.ModelMaterialSlotsByItem[item.Key] = item.IdentitySlots();
            if (item.Meta.IsEmpty) _settings.MetaByItem.Remove(item.Key);
            else                   _settings.MetaByItem[item.Key] = item.Meta.Clone();
            if (item.Animation != null)
                _settings.AnimationsByItem[item.Key] = item.Animation.Clone();
        }
        _settings.ModName        = modName;
        _settings.ModDescription = modDescription;
        _settings.Save();
    }
}
