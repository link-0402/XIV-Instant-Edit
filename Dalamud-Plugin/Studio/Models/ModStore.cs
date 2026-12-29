using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Services.Materials.Presets;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Models;

/// <summary>
/// An open mod as a builder session's document: its files read back as items (see
/// <see cref="ModItemReader"/>), again whenever its files, its meta.json or what was set up for it
/// here changes. An edit is saved as recipes (see <see cref="LiveCompiler"/>): what differs from the
/// item as read goes into the mod's replacements, and the editor's sync writes it. Until the write has
/// been read back, <see cref="Hold"/> keeps the item as the user has it. A recipe made from a file
/// outside the mod is let go of once written: the item then reads back from the mod's copy.
/// </summary>
internal sealed class ModStore : IPackStore
{
    /// <summary>Always empty: a mod's swaps and metadata are edited in its meta.json (see <see cref="ModSession.Entries"/>).</summary>
    public PackExtras Extras { get; } = new();

    private readonly ModEditor _editor;
    private readonly IItemCatalog _catalog;
    private List<PackGroup> _groups = new();
    private List<PackGroup> _readGroups = new();

    // What the last read was made from.
    private ResourceGraph? _readGraph;
    private PenumbraModMeta? _readMeta;
    private int _readSession = -1;
    private int _readMetaRevision = -1;

    // The last frame the sync had a write waiting or running.
    private DateTime _busyAt = DateTime.MinValue;

    // The compile of each item as last read, made when first needed.
    private ModItems? _baselinesOf;
    private readonly Dictionary<uint, LiveCompile?> _baselines = new();

    // The replacement the mod had at each key when this window first came to it (null: none).
    private readonly Dictionary<string, ResourceReplacement?> _before = new(StringComparer.Ordinal);

    // What each item's saves have set or cleared.
    private readonly Dictionary<uint, Touched> _touched = new();

    private readonly Dictionary<string, MtrlInfo?> _presetTemplates = new(StringComparer.OrdinalIgnoreCase);

    // The sidecar's edit of each metadata entry and group when this window first came to it (null: none).
    private readonly Dictionary<string, LiveManipulation?> _metaBefore = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OwnedGroup?> _groupsBefore = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The keys an item's saves set or cleared, and what the item as read had at each before the first of them.</summary>
    private sealed class Touched
    {
        public Dictionary<string, (OptionRef Option, string GamePath)> Applied { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ResourceReplacement?> Original { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, (OptionRef Option, string Identity)> MetaApplied { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, LiveManipulation?> MetaOriginal { get; } = new(StringComparer.Ordinal);
        public HashSet<string> GroupsApplied { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ModGroupOut?> GroupOriginal { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public ModStore(ModEditor editor, IItemCatalog catalog)
    {
        _editor  = editor;
        _catalog = catalog;
        editor.Session.Stepped += Steps.Edited;
        editor.Session.Adopted += ForgetAdopted;
        editor.Session.Readdressed += Readdress;
        editor.Session.GroupsRemoved += ForgetGroups;
    }

    /// <summary>
    /// Groups were taken out of the mod here: what this window kept of them as made here goes, so no later save of an item
    /// puts one back as it was before its first save (see <see cref="LiveReconciler"/>).
    /// </summary>
    private void ForgetGroups(IReadOnlyCollection<string> ids)
    {
        foreach (var id in ids)
        {
            _groupsBefore.Remove(id);
            foreach (var touched in _touched.Values)
            {
                touched.GroupsApplied.Remove(id);
                touched.GroupOriginal.Remove(id);
            }
        }
    }

    /// <summary>
    /// Options left the mod or changed address (on a mod without ids a reorder, removal, move or merge moves
    /// others): what this window kept by option follows them, so a save never compares with, or puts back, what
    /// was kept of another option at that address. What it kept of the options that went goes, as their set-ups did;
    /// the items' parts placed in an option whose entries joined another follow it there (<paramref name="joined"/>).
    /// </summary>
    private void Readdress(IReadOnlyCollection<OptionRef> gone, IReadOnlyDictionary<OptionRef, OptionRef> moved, IReadOnlyDictionary<OptionRef, OptionRef> joined)
    {
        if (gone.Count == 0 && moved.Count == 0)
            return;
        Steps.Readdress(gone, moved);
        // Kept by the old addresses; the next read settles them again.
        _settled.Clear();
        _unread.Clear();
        // Only the items held as the user has them follow, decided before anything changes: the others take the next read,
        // and one changed here would no longer match what it was shown as, so the hold would keep it over that read.
        var held = Items?.Invoke() is { } items ? HeldOf(items) : [];
        var went = gone.ToHashSet();
        Readdress(_before, went, moved, Retargeted);
        Readdress(_metaBefore, went, moved, (edit, to) => edit == null ? null : edit with { Option = to });
        foreach (var touched in _touched.Values)
        {
            Readdress(touched.Applied, went, moved, (place, to) => (to, place.GamePath));
            Readdress(touched.Original, went, moved, Retargeted);
            Readdress(touched.MetaApplied, went, moved, (place, to) => (to, place.Identity));
            Readdress(touched.MetaOriginal, went, moved, (entry, to) => entry == null ? null : entry with { Option = to });
        }
        foreach (var item in FollowPlaces(held, went, moved, joined))
            Reindexed?.Invoke(item);
        Readdressed?.Invoke(PlaceMap(went, moved, joined));

        static ResourceReplacement? Retargeted(ResourceReplacement? recipe, OptionRef to)
        {
            if (recipe == null)
                return null;
            var copy = recipe.Clone();
            copy.Option = to.Serialize();
            return copy;
        }
    }

    /// <summary>
    /// The places the parts of the items held here name (one kept as the user has it still names the options as they were),
    /// each looked up once on the old addresses: the parts of one that moved follow it; the parts of one whose entries joined
    /// another (<paramref name="joined"/>) go there and replace that option's part of the same kind, as the move replaced its
    /// file (in the item's own place the item's own part takes the joined one's file); and what was put into one that went
    /// comes back or goes as removing the option does (<see cref="PortSession.ForgetGone"/>). Returns the items whose models
    /// or materials were taken out, whose positions moved.
    /// </summary>
    internal static List<PortItem> FollowPlaces(IEnumerable<PortItem> items, IReadOnlyCollection<OptionRef> gone, IReadOnlyDictionary<OptionRef, OptionRef> moved,
        IReadOnlyDictionary<OptionRef, OptionRef>? joined = null)
    {
        const string Went = "\0gone";
        var ids = new PackIds([]);
        joined ??= new Dictionary<OptionRef, OptionRef>();
        var went = gone.Where(option => !joined.ContainsKey(option)).Select(ids.Place).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var to = moved.ToDictionary(p => ids.Place(p.Key), p => ids.Place(p.Value), StringComparer.OrdinalIgnoreCase);
        var joining = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (from, into) in joined)
        {
            to[ids.Place(from)] = ids.Place(into);
            joining.Add(ids.Place(from));
        }
        static bool Same(string? a, string? b) => string.Equals(a ?? PackPlace.Default, b ?? PackPlace.Default, StringComparison.OrdinalIgnoreCase);

        var reindexed = new List<PortItem>();
        foreach (var item in items)
        {
            // Every place looked up once, on the old addresses: a place that went is marked, so an option moving up into its address isn't taken for it.
            var arrived = new HashSet<object>(ReferenceEqualityComparer.Instance);
            string? Now(object part, string? place)
            {
                if (place == null)
                    return null;
                if (went.Contains(place))
                    return Went;
                if (joining.Contains(place))
                    arrived.Add(part);
                return to.TryGetValue(place, out var now) ? now : place;
            }
            item.Meta.Option = Now(item.Meta, item.Meta.Option);
            arrived.Remove(item.Meta);
            foreach (var model in item.Models) model.Option = Now(model, model.Option);
            foreach (var material in item.Materials)
            {
                material.Option = Now(material, material.Option);
                // Where its file was copied from follows that option (into the one it joined), and is forgotten with it.
                if (material.CopiedFrom is { } copiedFrom)
                    material.CopiedFrom = went.Contains(copiedFrom) ? null : to.TryGetValue(copiedFrom, out var now) ? now : copiedFrom;
                foreach (var slot in material.Textures)
                {
                    slot.Option = Now(slot, slot.Option);
                    arrived.Remove(slot);
                    foreach (var change in slot.Changes) change.Place = Now(change, change.Place)!;
                }
            }
            foreach (var rows in item.Meta.InPlaces) rows.Place = Now(rows, rows.Place)!;
            foreach (var timeline in item.Animation?.Timelines ?? [])
                foreach (var change in timeline.Changes) change.Place = Now(change, change.Place)!;

            int models = item.Models.Count, materials = item.Materials.Count;
            if (arrived.Count > 0)
            {
                Join(item, arrived);
                JoinAnimations(item, arrived);
            }
            bool taken = PortSession.ForgetGone(item, place => place == Went, arrived);
            if (taken || item.Models.Count != models || item.Materials.Count != materials)
                reindexed.Add(item);
        }
        return reindexed;

        // A part that joined another option replaces that option's part of its kind; in the item's own place the item's own part takes its file.
        static void Join(PortItem item, HashSet<object> arrived)
        {
            var home = item.Meta.Option;
            foreach (var rows in item.Meta.InPlaces.Where(arrived.Contains).ToList())
            {
                item.Meta.InPlaces.RemoveAll(other => other != rows && !arrived.Contains(other) && Same(other.Place, rows.Place));
                if (!Same(rows.Place, home))
                    continue;
                if (rows.OwnEqp)
                    item.Meta.TakeEqp(rows);
                foreach (var (race, id) in rows.EstByRace)
                    item.Meta.EstByRace[race] = id;
                item.Meta.InPlaces.Remove(rows);
            }
            foreach (var model in item.Models.Where(arrived.Contains).ToList())
            {
                if (Same(model.Option, home) && item.Models.Find(o => o != model && !arrived.Contains(o) && !o.IsOptionCopy
                        && o.RaceGender == model.RaceGender && Same(o.Option ?? home, home)) is { } own)
                {
                    own.SourcePath    = model.SourcePath;
                    own.MaterialLinks = model.MaterialLinks.ToList();
                    item.Models.Remove(model);
                    continue;
                }
                item.Models.RemoveAll(o => o != model && !arrived.Contains(o) && o.RaceGender == model.RaceGender && o.Option != null && Same(o.Option, model.Option));
            }
            foreach (var material in item.Materials.Where(arrived.Contains).ToList())
            {
                int at = item.Materials.IndexOf(material);
                if (Same(material.Option, home) && item.Materials.FindIndex(o => o != material && !arrived.Contains(o) && !o.IsOptionCopy
                        && string.Equals(o.Name, material.Name, StringComparison.OrdinalIgnoreCase) && Same(o.Option ?? home, home)) is var own and >= 0)
                {
                    TakeOver(item.Materials[own], material);
                    item.Materials.RemoveAt(at);
                    ModelMaterialLinks.Remap(item.Models, ModelMaterialLinks.Removed(at));
                    continue;
                }
                for (int i = item.Materials.Count - 1; i >= 0; i--)
                {
                    var other = item.Materials[i];
                    if (other != material && !arrived.Contains(other) && other.Option != null && Same(other.Option, material.Option)
                        && string.Equals(other.Name, material.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        item.Materials.RemoveAt(i);
                        ModelMaterialLinks.Remap(item.Models, ModelMaterialLinks.Removed(i));
                        PortSession.WriteWhatTheyRead(item, other);
                    }
                }
            }
            foreach (var material in item.Materials)
                foreach (var slot in material.Textures)
                    foreach (var change in slot.Changes.Where(arrived.Contains).ToList())
                    {
                        slot.Changes.RemoveAll(other => other != change && !arrived.Contains(other) && Same(other.Place, change.Place));
                        if (!Same(change.Place, slot.Option ?? material.Option ?? home))
                            continue;
                        slot.SourcePath = change.SourcePath;
                        slot.Changes.Remove(change);
                    }
        }

        // As a texture change above, both files of a timeline.
        static void JoinAnimations(PortItem item, HashSet<object> arrived)
        {
            foreach (var timeline in item.Animation?.Timelines ?? [])
                foreach (var change in timeline.Changes.Where(arrived.Contains).ToList())
                {
                    timeline.Changes.RemoveAll(other => other != change && !arrived.Contains(other) && Same(other.Place, change.Place));
                    if (!Same(change.Place, item.Meta.Option))
                        continue;
                    item.Animation!.TakeIn(timeline, change, replace: true);
                }
        }

        // The own material takes the joined copy's .mtrl: its settings, and the textures the copy writes itself (one it reads from the original stays the own one's).
        static void TakeOver(MaterialSetup own, MaterialSetup copy)
        {
            own.ShaderType    = copy.ShaderType;
            own.Translucent   = copy.Translucent;
            own.ShowBackfaces = copy.ShowBackfaces;
            own.Template      = copy.Template;
            own.ModShader     = copy.ModShader;
            foreach (var slot in copy.Textures.Where(s => !s.IsShared))
            {
                var taken = slot.Clone();
                taken.Option = null;
                int at = own.Textures.FindIndex(s => s.Type == slot.Type);
                if (at >= 0)
                {
                    taken.Changes = own.Textures[at].Changes;
                    own.Textures[at] = taken;
                }
                else
                    own.Textures.Add(taken);
            }
        }
    }

    /// <summary>
    /// One memory keyed as <see cref="WriteConflict.KeyFor"/> keys it ("option|path"), after <see cref="Readdress(IReadOnlyCollection{OptionRef}, IReadOnlyDictionary{OptionRef, OptionRef}, IReadOnlyDictionary{OptionRef, OptionRef})"/>:
    /// each key is looked up once, so two options that traded addresses trade what was kept of them.
    /// </summary>
    private static void Readdress<T>(Dictionary<string, T> memory, HashSet<OptionRef> gone, IReadOnlyDictionary<OptionRef, OptionRef> moved,
        Func<T, OptionRef, T> follow)
    {
        var now = new List<KeyValuePair<string, T>>(memory.Count);
        bool changed = false;
        foreach (var (key, kept) in memory)
        {
            int bar = key.IndexOf('|');
            var option = bar < 0 ? OptionRef.Default : OptionRef.Parse(key[..bar]);
            if (option.IsDefault)
                now.Add(new(key, kept));
            else if (gone.Contains(option))
                changed = true;
            else if (moved.TryGetValue(option, out var to))
            {
                now.Add(new(to.Serialize().ToLowerInvariant() + key[bar..], follow(kept, to)));
                changed = true;
            }
            else
                now.Add(new(key, kept));
        }
        if (!changed)
            return;
        memory.Clear();
        foreach (var (key, kept) in now)
            memory[key] = kept;
    }

    /// <summary>
    /// The files a write made the mod's own (their replacements let go of): what this window kept of
    /// them (the replacement before, what the item as read had there) goes, so the next save compares
    /// with the mod as it is now and never puts back a replacement made from a file outside the mod.
    /// </summary>
    private void ForgetAdopted(IReadOnlyList<string> keys)
    {
        foreach (var key in keys)
        {
            _before.Remove(key);
            foreach (var touched in _touched.Values)
            {
                touched.Applied.Remove(key);
                touched.Original.Remove(key);
            }
        }
    }

    public bool Keeps => true;

    /// <summary>What a build needs for one item, from the session showing this mod (set once it exists).</summary>
    public Func<PortItem, ItemBuildRequest?>? Requests { get; set; }

    /// <summary>The session's items, so the places their changes name follow the options (see <see cref="FollowPlaces"/>; set once the session exists).</summary>
    public Func<IReadOnlyList<PortItem>>? Items { get; set; }

    /// <summary>The problems of the session's items (see <c>PortValidator</c>): a part with an error is held back from saving.</summary>
    public Func<IReadOnlyList<PortIssue>>? Issues { get; set; }

    /// <summary>The items with parts held back at their last save, each with why (the first held part's problem).</summary>
    public IReadOnlyDictionary<uint, string> NotSaved => _notSaved;
    private readonly Dictionary<uint, string> _notSaved = new();

    // Items removed here, until a read made after the removal is in.
    private readonly Dictionary<uint, DateTime> _removed = new();

    /// <summary>Which items are shown as the user has them rather than as last read.</summary>
    public LiveHold Hold { get; } = new();

    /// <summary>The mod's items and the files no item takes, as last read; empty until the first read.</summary>
    public ModItems Read { get; private set; } = ModItems.Empty;

    /// <summary>The game's item and emote lists are not read yet, so the mod's files can't be told apart into items.</summary>
    public bool Reading => !_catalog.Ready;

    // ─────────────────────────────────────────────────────────────────────────
    // Undo
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>What the window undoes and redoes besides the save history's rows.</summary>
    public ModSteps Steps { get; } = new();

    // Each item as it was last read or saved, where its next step starts.
    private readonly Dictionary<uint, (string Print, PortItem Item)> _settled = new();

    // Items saved here whose save is not read back yet, and what each saved set-up read back as: the mod says some of them
    // another way (a file in place of what it was made from), which is no change.
    private readonly HashSet<uint> _unread = new();
    private readonly Dictionary<(uint Key, string Print), string> _readAs = new();

    private string AsRead(uint key, string print)
    {
        while (_readAs.TryGetValue((key, print), out var read))
            print = read;
        return print;
    }

    /// <summary>The save of <paramref name="saved"/> is read back as <paramref name="read"/>: both prints are one state, unless something else added or took out a part.</summary>
    private void NoteRead(PortItem saved, string savedPrint, PortItem read, string readPrint)
    {
        if (!Parts(saved).SetEquals(Parts(read)))
            return;
        var (from, to) = (AsRead(saved.Key, savedPrint), AsRead(saved.Key, readPrint));
        if (from != to)
            _readAs[(saved.Key, from)] = to;

        static HashSet<string> Parts(PortItem item)
            => item.Models.Select(m => $"model {m.RaceGender.RaceCode} {m.Option}")
                .Concat(item.Materials.SelectMany(m => m.Textures.SelectMany(t => t.Changes.Select(c => $"texture {m.Name} {t.Type} {c.Place}").Append($"texture {m.Name} {t.Type}"))
                    .Append($"material {m.Name} {m.Option}")))
                .Concat(item.Meta.InPlaces.Select(p => $"meta {p.Place}"))
                .Concat((item.Animation?.Timelines ?? []).SelectMany(t => t.Changes.Where(c => c.HasFiles).Select(c => $"animation {t.Key} {c.Place}")))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Undoes or redoes one step of the mod's replacements; the next update writes it into the mod. An undo with nothing left to
    /// take back drops the step, and a replacement changed since loses its steps.
    /// </summary>
    public StepOutcome StepReplacements(ReplacementStep step, bool undo)
    {
        var session = _editor.Session;
        if (undo && session.IsAt(step, before: true))
        {
            Steps.Undone(step, dropped: true);
            return StepOutcome.Nothing;
        }
        if (!session.PutBack(step, undo))
        {
            Steps.Forget(step.Changes.Select(c => c.Key).ToHashSet(StringComparer.Ordinal));
            return StepOutcome.Changed;
        }
        if (undo) Steps.Undone(step);
        else      Steps.Redone(step, DateTimeOffset.UtcNow);
        return StepOutcome.Done;
    }

    /// <summary>Whether the items of a step are already as undoing it leaves them (a history row undone since took the edit back too).</summary>
    public bool AlreadyUndone(SetUpStep step, IReadOnlyList<PortItem> items)
    {
        var refs = MaterialRefs(items);
        return step.Changes.All(c => items.FirstOrDefault(i => i.Key == c.Key) is not { } item || AsRead(c.Key, Fingerprint(item, refs)) == AsRead(c.Key, c.BeforePrint));
    }

    /// <summary>The items of a step that are as neither side of it has them: a tool or Penumbra changed them since.</summary>
    public IReadOnlySet<uint> ChangedSince(SetUpStep step, IReadOnlyList<PortItem> items)
    {
        var refs = MaterialRefs(items);
        return step.Changes.Where(c => items.FirstOrDefault(i => i.Key == c.Key) is { } item && AsRead(c.Key, Fingerprint(item, refs)) is var now
                                       && now != AsRead(c.Key, c.BeforePrint) && now != AsRead(c.Key, c.AfterPrint)).Select(c => c.Key).ToHashSet();
    }

    /// <summary>
    /// The session's items with those of <paramref name="step"/> as they were before it, or after it (<paramref name="redo"/>). The next
    /// save writes them, as no step of its own.
    /// </summary>
    public List<PortItem> PutBack(SetUpStep step, IReadOnlyList<PortItem> items, bool redo)
    {
        var changes = step.Changes.ToDictionary(c => c.Key);
        var put = items.Select(item => changes.TryGetValue(item.Key, out var c) ? Copy(redo ? c.After : c.Before) : item).ToList();
        var refs = MaterialRefs(put);
        foreach (var item in put)
            if (changes.ContainsKey(item.Key))
                _settled[item.Key] = (Fingerprint(item, refs), Copy(item));
        return put;
    }

    /// <summary>Whether a save sets a file from outside the mod: the update that copies it in makes a history row, which undoes the whole edit.</summary>
    private static bool SetsOutside(LivePlan plan, string modFolder) => plan.Set.Any(recipe => SourceLinks.LinksOutside(recipe, modFolder));

    /// <summary>Reads the mod again when it changed since the last read. True when it did.</summary>
    public bool Refresh()
    {
        bool busy = _editor.Sync.State is SyncState.Waiting or SyncState.Writing;
        if (busy)
            _busyAt = DateTime.UtcNow;

        var session = _editor.Session;
        if (Reading || session.Project is not { } project || ReferenceEquals(session.Graph, ResourceGraph.Empty))
            return false;

        var graph = session.Graph;
        var meta  = project.Meta;
        if (ReferenceEquals(graph, _readGraph) && ReferenceEquals(meta, _readMeta)
            && session.Revision == _readSession && meta.Revision == _readMetaRevision)
            return false;

        _readGraph        = graph;
        _readMeta         = meta;
        _readSession      = session.Revision;
        _readMetaRevision = meta.Revision;
        try
        {
            Read = ModItemReader.Read(graph, meta, project.Sidecar.AddedItems, _catalog, project.Sidecar.ProvidedMaterials);
        }
        catch (Exception ex)
        {
            // Every entry stays listed as it is, under Other files.
            StudioServices.Log.Warning(ex, "[Studio] Could not read {0} as builder items", project.FolderPath);
            Read = ModItems.Empty with { OtherRoots = graph.Roots.Select(r => r.Id).ToList() };
        }
        LeaveOutUnmadeParts();

        // A save is read back once the sync has gone still and the graph was taken after that.
        if (!busy && graph.BuiltAt > _busyAt)
            Hold.Settled();
        foreach (var (key, at) in _removed.ToList())
            if (graph.BuiltAt > at || Read.Items.All(i => i.Key != key))
                _removed.Remove(key);

        // The groups follow the mod, unless they were changed here and that is not saved yet.
        if (SameGroups(_groups, _readGroups) || SameGroups(_groups, Read.Groups))
            _groups = Read.Groups.Select(g => g.Clone()).ToList();
        _readGroups = Read.Groups.Select(g => g.Clone()).ToList();
        return true;
    }

    /// <summary>The mod's Single and Multi groups as last read, in a list of this store's own.</summary>
    public List<PackGroup> Groups => _groups;

    // ─────────────────────────────────────────────────────────────────────────
    // Parts groups
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>The attribute names of a model file (render thread); the plugin's model cache when null.</summary>
    public Func<string, IReadOnlyList<string>>? ModelAttributes { get; set; }

    /// <summary>
    /// A gear item the mod has no toggle group for, whose models carry its slot's part tags as read, has its Parts group left
    /// out: the mod was made without one. Before any compile uses the read, so its baseline makes none either.
    /// </summary>
    private void LeaveOutUnmadeParts()
    {
        var attributes = ModelAttributes ?? HostAttributes;
        foreach (var item in Read.Items)
        {
            if (item.Subject is not GearSubject gear || item.Meta.Parts != null || Read.PartToggles.ContainsKey(item.Key))
                continue;
            var tags = item.Models.Where(m => !m.UseDummy)
                .SelectMany(m => m.UseVariants ? m.VariantPaths : [m.SourcePath])
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .SelectMany(path => attributes(path));
            if (PartToggleGroups.Tags(gear.Item.Slot, tags).Letters.Count > 0)
                item.Meta.Parts = new PartToggleSetup { LeftOut = true };
        }
    }

    // Its own method, so the suites never compile the host's types; none without a host (a window made for a suite).
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private IReadOnlyList<string> HostAttributes(string path) => _editor.Host is { } host ? host.ModelFiles.Read(path).Attributes : [];

    /// <summary>Whether a group of the mod is the Parts group made here for the item <paramref name="key"/> (the id a build gives it).</summary>
    private bool MadeHere(uint key, string groupId)
        => Guid.TryParse(groupId, out var id) && Read.Items.FirstOrDefault(i => i.Key == key)?.Subject is GearSubject gear
           && id == PartToggleGroups.IdFor(gear.Item.Slot, gear.Item.ModelId);

    /// <summary>Whether a group of the mod is a Parts group made here for one of its items: renamed through its items' set-ups only.</summary>
    public bool IsMadeHereParts(string groupId)
        => Read.PartToggles.Any(p => string.Equals(p.Value, groupId, StringComparison.OrdinalIgnoreCase) && MadeHere(p.Key, p.Value));

    /// <summary>Whether the item has a toggle group of the mod's own (not made here): it gets no Parts group.</summary>
    public bool HasOwnToggleGroup(uint key) => Read.PartToggles.TryGetValue(key, out var id) && !MadeHere(key, id);

    /// <summary>The names of the mod's groups but its Parts groups made here: a Parts group can't take them.</summary>
    private List<string> ModGroupNames()
        => _editor.Session.Project?.Meta.Groups.Where(g => !IsMadeHereParts(g.Id)).Select(g => g.Name).ToList() ?? [];

    /// <summary>The names a Parts group can't take: the mod's groups but its Parts groups made here, and this window's own.</summary>
    public List<string> PartsTakenNames() => ModGroupNames().Concat(_groups.Select(g => g.Name)).ToList();

    /// <summary>How this mod's window lists its Parts groups, as its saves make them (see <see cref="PartsGroupRules"/>).</summary>
    public PartsGroupRules PartsRules() => new(PartsTakenNames, r => Read.Ids.OptionOf(r.Option) is { IsDefault: false }, HasOwnToggleGroup,
        () => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Read), _editor.Session.Project?.Meta is { } meta
            ? HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(meta), meta.Revision) : 0));

    public string ModName => _editor.Project.Meta.Name;
    public string ModDescription => _editor.Project.Meta.Description;

    /// <summary>
    /// The items to show after a read: each item as read, or the session's own while the hold keeps it
    /// (and one the read does not have yet). Items read are copied, so an edit never changes the read.
    /// </summary>
    public List<PortItem> Merge(IReadOnlyList<PortItem> session)
    {
        var mine = new Dictionary<uint, PortItem>();
        foreach (var item in session)
            mine.TryAdd(item.Key, item);
        var mineRefs = MaterialRefs(session);
        var readRefs = MaterialRefs(Read.Items);

        var merged = new List<PortItem>();
        var read = new HashSet<uint>();
        foreach (var asRead in Read.Items)
        {
            if (_removed.ContainsKey(asRead.Key))
                continue;
            read.Add(asRead.Key);
            var item = mine.TryGetValue(asRead.Key, out var kept) ? WithUnwritten(asRead, kept) : asRead;
            var readPrint = Fingerprint(item, readRefs);
            if (kept != null)
            {
                var keptPrint = Fingerprint(kept, mineRefs);
                if (keptPrint == readPrint || Hold.Keeps(item.Key, keptPrint, readPrint))
                {
                    if (keptPrint == readPrint)
                    {
                        Hold.Accept(item.Key, readPrint);
                        _settled[item.Key] = (readPrint, Copy(kept));
                        _unread.Remove(item.Key);
                    }
                    merged.Add(kept);
                    continue;
                }
                if (_unread.Remove(item.Key))
                    NoteRead(kept, keptPrint, item, readPrint);
            }
            merged.Add(Copy(item));
            Hold.Accept(item.Key, readPrint);
            _settled[item.Key] = (readPrint, Copy(item));
        }
        foreach (var item in session)
            if (!read.Contains(item.Key) && Hold.Keeps(item.Key, Fingerprint(item, mineRefs), string.Empty))
                merged.Add(item);
        return merged;
    }

    /// <summary>
    /// An item as read, with the materials the window has of it that no file of the mod stands for yet: one without a texture
    /// isn't written, so the read never has it, and it stays until it has one or is removed.
    /// </summary>
    private static PortItem WithUnwritten(PortItem read, PortItem kept)
    {
        var unwritten = kept.Materials.Where(m => m.ModPaths.Count == 0 && m.FromMod.Length == 0 && m.FromGame.Length == 0 && m.SourcePath.Length == 0
                                                  && !m.Textures.Exists(PortValidator.Filled)
                                                  && !read.Materials.Exists(r => string.Equals(r.Name, m.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unwritten.Count == 0)
            return read;
        var item = Copy(read);
        item.Materials.AddRange(unwritten.Select(m => m.Clone()));
        return item;
    }

    /// <summary>
    /// Whether the window shows <paramref name="item"/> as the user has it rather than as the mod was last read (see <see cref="Merge"/>):
    /// what it sets up in an option is then the window's alone, and is not read back from the mod after a move.
    /// </summary>
    public bool Holds(PortItem item) => HeldOf(Items?.Invoke() is { } all && all.Contains(item) ? all : [item]).Contains(item);

    /// <summary>
    /// The items of <paramref name="items"/> the window holds (see <see cref="Holds"/>): also one shown as read for now that waits
    /// for its write or has parts held back, since the next read may yet be kept over by it.
    /// </summary>
    private List<PortItem> HeldOf(IReadOnlyList<PortItem> items)
    {
        var mineRefs = MaterialRefs(items);
        var readRefs = MaterialRefs(Read.Items);
        return items.Where(item => Hold.Waits(item.Key) || (Read.Items.FirstOrDefault(i => i.Key == item.Key) is { } read
            ? Hold.Keeps(item.Key, Fingerprint(item, mineRefs), Fingerprint(read, readRefs))
            : Hold.Keeps(item.Key, Fingerprint(item, mineRefs), string.Empty))).ToList();
    }

    /// <summary>Called for an item held here whose models or materials a removed or joined option took out: one picked by its position may have moved.</summary>
    public Action<PortItem>? Reindexed { get; set; }

    /// <summary>
    /// Called once options changed address, with where each place (see <see cref="PackPlace"/>) is now: null for one that went.
    /// What the window picked by place follows.
    /// </summary>
    public Action<Func<string, string?>>? Readdressed { get; set; }

    /// <summary>Where each place is after options changed address: one that moved or joined another is there, one that went is null.</summary>
    internal static Func<string, string?> PlaceMap(IReadOnlyCollection<OptionRef> gone, IReadOnlyDictionary<OptionRef, OptionRef> moved,
        IReadOnlyDictionary<OptionRef, OptionRef> joined)
    {
        var ids = new PackIds([]);
        var went = gone.Where(option => !joined.ContainsKey(option)).Select(ids.Place).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var to = moved.ToDictionary(p => ids.Place(p.Key), p => ids.Place(p.Value), StringComparer.OrdinalIgnoreCase);
        foreach (var (from, into) in joined)
            to[ids.Place(from)] = ids.Place(into);
        return place => went.Contains(place) ? null : to.TryGetValue(place, out var now) ? now : place;
    }

    /// <summary>
    /// Saves into the mod what changed: the options and groups made or renamed here, then each item
    /// that moved since its last save, as the difference between its compile and the compile of the
    /// item as read. <paramref name="modName"/> and <paramref name="modDescription"/> are not saved (see below).
    /// </summary>
    public void Save(IReadOnlyList<PortItem> items, string modName, string modDescription)
    {
        var session = _editor.Session;
        if (session.Project is not { } project || Requests is not { } requests)
            return;

        // The name and description are not saved here: the Overview writes them into meta.json as they
        // are typed, and a save queued before a rename would put the old name back.
        session.SavingItems = true;
        try { SaveGroups(session, project, items); }
        finally { session.SavingItems = false; }

        var problems = Problems();
        var inputs = Inputs(new PackIds(project.Meta.Groups), problems);
        var refs = MaterialRefs(items);
        var sidecar = project.Sidecar;
        var changes = new List<SetUpChange>();
        bool outside = false;
        foreach (var item in items)
        {
            var print = Fingerprint(item, refs);
            if (!Hold.Moved(item.Key, print) || requests(item) is not { } request)
                continue;

            RememberProvided(project, item, inputs.OptionOf);
            var edited = LiveCompiler.Compile(request, inputs);
            var latest = Baseline(item.Key) ?? new LiveCompile();
            if (!_touched.TryGetValue(item.Key, out var touched))
                _touched[item.Key] = touched = new Touched();
            var baseline = Effective(latest, touched);
            Remember(session, edited.Files.Values.Concat(baseline.Files.Values));
            RememberMeta(sidecar, edited, baseline);

            var holds = Read.ManipulationsByItem.TryGetValue(item.Key, out var held)
                ? held.Select(h => ModMetaMerger.ManipulationKey(h.Option, h.Identity)).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var meta = new LiveMetaState
            {
                Holds         = holds,
                Applied       = touched.MetaApplied,
                AppliedGroups = touched.GroupsApplied,
                Before        = _metaBefore,
                GroupsBefore  = _groupsBefore,
            };
            var plan = LiveReconciler.Plan(baseline, edited, _before, touched.Applied, SharedKeys(item.Key), meta);
            foreach (var recipe in plan.Set)
                Touch(touched, latest, OptionRef.Parse(recipe.Option), recipe.GamePath);
            foreach (var (option, gamePath) in plan.Clear)
                Touch(touched, latest, option, gamePath);
            foreach (var manipulation in plan.Write)
                TouchMeta(touched, latest, manipulation.Option, manipulation.Identity);
            foreach (var (option, identity) in plan.Unwrite)
                TouchMeta(touched, latest, option, identity);
            foreach (var group in plan.SetGroups)
                TouchGroup(touched, latest, group.Id);
            foreach (var id in plan.ClearGroups)
                TouchGroup(touched, latest, id);

            if (session.ApplyLive(plan))
                Hold.Saved(item.Key, print);
            else
                Hold.Accept(item.Key, print);
            // Only an item set to such a file has its edit undone by that row; the others get their step.
            if (SetsOutside(plan, project.FolderPath))
                outside = true;
            else if (_settled.TryGetValue(item.Key, out var settled) && settled.Print != print)
                changes.Add(new SetUpChange(item.Key, settled.Item, settled.Print, Copy(item), print));
            _settled[item.Key] = (print, Copy(item));
            _unread.Add(item.Key);
            // A Parts group asked for and refused is kept as the user has it too, or the next read would untick it.
            Hold.Pending(item.Key, edited.Unplaced.Count > 0 || edited.Held.Count > 0 || edited.PartsRefused, ProblemsOf(problems, item.Key));
            if (edited.Held.Count > 0)
                _notSaved[item.Key] = edited.Held[0];
            else
                _notSaved.Remove(item.Key);
        }
        if (outside)
            Steps.Changed();
        if (changes.Count > 0)
            Steps.Edited(new SetUpStep(DateTimeOffset.UtcNow, changes.Count == 1
                ? $"Set-up of {items.First(i => i.Key == changes[0].Key).Subject.DisplayName}" : $"Set-up of {changes.Count} items", changes));
    }

    /// <summary>The sidecar's records of the item's materials provided elsewhere, as it has them now.</summary>
    private static void RememberProvided(ModProject project, PortItem item, Func<string?, OptionRef?> optionOf)
    {
        var now = item.Materials.Where(m => m.Provided).Select(m => ProvidedMaterial.Of(item, m, optionOf(m.Option ?? item.Meta.Option) ?? OptionRef.Default)).ToList();
        var records = project.Sidecar.ProvidedMaterials;
        var had = records.Where(p => p.Item == item.Key).ToList();
        if (JsonConvert.SerializeObject(had) == JsonConvert.SerializeObject(now))
            return;
        records.RemoveAll(p => p.Item == item.Key);
        records.AddRange(now);
        project.MarkSidecarDirty();
    }

    /// <summary>
    /// After the session's items are checked again: an item with parts held back whose problems changed
    /// is compiled again by the next save, edited or not. True when any is (the caller marks the pack dirty).
    /// </summary>
    public bool Recheck()
    {
        var problems = Problems();
        bool changed = false;
        foreach (var key in Hold.PendingItems.ToList())
            changed |= Hold.Recheck(key, ProblemsOf(problems, key));
        return changed;
    }

    /// <summary>The first error of each part of the session's items.</summary>
    private Dictionary<Target, string> Problems()
    {
        var problems = new Dictionary<Target, string>();
        foreach (var issue in Issues?.Invoke() ?? [])
            if (issue.Severity == Severity.Error)
                problems.TryAdd(issue.Target, issue.Message);
        return problems;
    }

    /// <summary>One item's problems as one string, the same for the same problems.</summary>
    private static string ProblemsOf(Dictionary<Target, string> problems, uint key)
        => string.Join("\n", problems.Where(p => p.Key.Item == key)
            .Select(p => $"{p.Key.Kind}/{p.Key.Index}/{p.Key.SubIndex}: {p.Value}").Order(StringComparer.Ordinal));

    /// <summary>
    /// Takes an item out of the mod: the files only it has (the keys of its compile as read and those
    /// its saves set, but none another item uses), its metadata entries and its part toggle group.
    /// </summary>
    public bool RemoveItem(PortItem item) => RemoveItems([item]);

    /// <summary><see cref="RemoveItem"/> for several items, in one write and one backup.</summary>
    public bool RemoveItems(IReadOnlyList<PortItem> items)
    {
        var session = _editor.Session;
        if (session.Project is not { } project || items.Count == 0)
            return false;
        var keys = items.Select(i => i.Key).ToHashSet();
        var others = Read.Items.Where(o => !keys.Contains(o.Key)).Select(o => Baseline(o.Key)).OfType<LiveCompile>().ToList();

        var files = new List<(OptionRef Option, string GamePath)>();
        var manipulations = new List<(OptionRef Option, string Identity)>();
        var groups = new List<string>();
        foreach (var key in keys)
        {
            _touched.TryGetValue(key, out var touched);
            files.AddRange(ItemRemoval.FilesOf(Baseline(key), touched?.Applied.Values ?? Enumerable.Empty<(OptionRef Option, string GamePath)>(), others));
            manipulations.AddRange((Read.ManipulationsByItem.GetValueOrDefault(key) ?? [])
                .Concat(touched?.MetaApplied.Values ?? Enumerable.Empty<(OptionRef Option, string Identity)>()));
            groups.AddRange(touched?.GroupsApplied ?? Enumerable.Empty<string>());
            if (Read.PartToggles.TryGetValue(key, out var own))
                groups.Add(own);
        }
        var added = project.Sidecar.AddedItems.Where(a => keys.Contains(a.Key)).ToList();

        var name = items.Count == 1 ? items[0].Subject.DisplayName : $"{items.Count} items";
        if (!session.RemoveItemFiles(name, files.Distinct().ToList(), manipulations.Distinct().ToList(), groups, added))
            return false;
        if (project.Sidecar.ProvidedMaterials.RemoveAll(p => keys.Contains(p.Item)) > 0)
            project.MarkSidecarDirty();
        foreach (var key in keys)
        {
            _touched.Remove(key);
            _notSaved.Remove(key);
            Hold.Forget(key);
            _settled.Remove(key);
        _unread.Remove(key);
            _removed[key] = DateTime.UtcNow;
        }
        return true;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Baselines
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The files an item makes as last read, each by the option carrying it and its game path; null when
    /// the read has no such item.
    /// </summary>
    public IReadOnlyList<(OptionRef Option, string GamePath)>? FilesOf(uint key)
        => Baseline(key)?.Files.Values.Select(recipe => (OptionRef.Parse(recipe.Option), PathNormalizer.GamePath(recipe.GamePath))).ToList();

    /// <summary>The compile of an item as last read; null when the read has no such item.</summary>
    private LiveCompile? Baseline(uint key)
    {
        if (!ReferenceEquals(_baselinesOf, Read))
        {
            _baselines.Clear();
            _baselinesOf = Read;
        }
        if (_baselines.TryGetValue(key, out var cached))
            return cached;

        LiveCompile? compile = null;
        if (Read.Items.FirstOrDefault(i => i.Key == key) is { } read && Requests?.Invoke(read) is { } request)
        {
            // Its Parts group named as the mod's items name it, as the reader read its set-up.
            request.PartsItemName = PartToggleGroups.NamingName(Read.Items, read);
            compile = LiveCompiler.Compile(request, Inputs(Read.Ids));
        }
        _baselines[key] = compile;
        return compile;
    }

    /// <summary>The item as read, with what it had at each key its saves touched before the first of them.</summary>
    private static LiveCompile Effective(LiveCompile latest, Touched touched)
    {
        var baseline = new LiveCompile { Label = latest.Label };
        foreach (var (key, recipe) in latest.Files)
            if (!touched.Applied.ContainsKey(key))
                baseline.Files[key] = recipe;
        foreach (var (key, original) in touched.Original)
            if (original != null)
                baseline.Files[key] = original;

        foreach (var manipulation in latest.Manipulations)
            if (!touched.MetaApplied.ContainsKey(ModMetaMerger.ManipulationKey(manipulation.Option, manipulation.Identity)))
                baseline.Manipulations.Add(manipulation);
        baseline.Manipulations.AddRange(touched.MetaOriginal.Values.OfType<LiveManipulation>());
        foreach (var group in latest.Groups)
            if (!touched.GroupsApplied.Contains(group.Id.ToString()))
                baseline.Groups.Add(group);
        baseline.Groups.AddRange(touched.GroupOriginal.Values.OfType<ModGroupOut>());
        return baseline;
    }

    /// <summary>The keys another item as read makes a file at.</summary>
    private HashSet<string> SharedKeys(uint key)
    {
        var shared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var other in Read.Items)
            if (other.Key != key && Baseline(other.Key) is { } compile)
                shared.UnionWith(compile.Files.Keys);
        return shared;
    }

    /// <summary>Keeps the replacement the mod has at each recipe's key, the first time this window comes to it.</summary>
    private void Remember(ModSession session, IEnumerable<ResourceReplacement> recipes)
    {
        foreach (var recipe in recipes)
        {
            var option = OptionRef.Parse(recipe.Option);
            var key = WriteConflict.KeyFor(option, PathNormalizer.GamePath(recipe.GamePath));
            if (!_before.ContainsKey(key))
                _before[key] = session.FindReplacement(recipe.GamePath, option)?.Clone();
        }
    }

    /// <summary>Keeps the sidecar's edit of each metadata entry and group of the compiles, the first time this window comes to it.</summary>
    private void RememberMeta(StudioProject sidecar, LiveCompile edited, LiveCompile baseline)
    {
        foreach (var manipulation in edited.Manipulations.Concat(baseline.Manipulations))
        {
            var key = ModMetaMerger.ManipulationKey(manipulation.Option, manipulation.Identity);
            if (_metaBefore.ContainsKey(key))
                continue;
            var edit = sidecar.Manipulations.FirstOrDefault(e => OptionRef.Parse(e.Option) == manipulation.Option && e.Identity == manipulation.Identity);
            _metaBefore[key] = edit == null ? null : new LiveManipulation(manipulation.Option, edit.Identity,
                edit.Removes ? new JObject() : JObject.Parse(edit.Json), edit.Removes, edit.Label);
        }
        foreach (var group in edited.Groups.Concat(baseline.Groups))
        {
            var id = group.Id.ToString();
            if (!_groupsBefore.ContainsKey(id))
                _groupsBefore[id] = sidecar.OwnedGroups.FirstOrDefault(g => string.Equals(g.Id, id, StringComparison.OrdinalIgnoreCase))?.Clone();
        }
    }

    private static void TouchMeta(Touched touched, LiveCompile latest, OptionRef option, string identity)
    {
        var key = ModMetaMerger.ManipulationKey(option, identity);
        if (touched.MetaApplied.ContainsKey(key))
            return;
        touched.MetaApplied[key] = (option, identity);
        touched.MetaOriginal[key] = latest.Manipulations.FirstOrDefault(m => m.Option == option && m.Identity == identity);
    }

    private static void TouchGroup(Touched touched, LiveCompile latest, string id)
    {
        if (!touched.GroupsApplied.Add(id))
            return;
        touched.GroupOriginal[id] = latest.Groups.FirstOrDefault(g => string.Equals(g.Id.ToString(), id, StringComparison.OrdinalIgnoreCase));
    }

    private static void Touch(Touched touched, LiveCompile latest, OptionRef option, string gamePath)
    {
        var path = PathNormalizer.GamePath(gamePath);
        var key = WriteConflict.KeyFor(option, path);
        if (touched.Applied.ContainsKey(key))
            return;
        touched.Applied[key] = (option, path);
        touched.Original[key] = latest.Files.GetValueOrDefault(key);
    }

    private LiveCompileInputs Inputs(PackIds ids, IReadOnlyDictionary<Target, string>? held = null) => new()
    {
        Held           = held ?? new Dictionary<Target, string>(),
        OptionOf       = ids.OptionOf,
        PresetPath     = MaterialPresetLibrary.FindPresetPath,
        PresetTemplate = PresetTemplate,
        OpacityScale   = OpacityScale,
        Groups         = _groups,
        VariantOptions = Read.VariantOptions,
        PartToggles    = Read.PartToggles,
        GroupPriority  = GroupPriority(),
        TakenNames     = ModGroupNames(),
    };

    /// <summary>One above the highest priority of the mod's groups, as a build sets its part toggle groups.</summary>
    private int GroupPriority()
    {
        if (_editor.Session.Project is not { } project)
            return 1;
        var meta = project.Meta;
        return meta.Groups.Select(g => Services.Check.JsonNumbers.GetInt(meta.CopyGroup(g.Id)?["Priority"], 0)).DefaultIfEmpty(0).Max() + 1;
    }

    /// <summary>As a build scales it: by the alpha cutoff of the material's bundled preset when it is translucent.</summary>
    private float OpacityScale(MaterialSetup mat)
        => PresetChecks.OpacityScale(mat.Translucent, mat.Translucent ? PresetTemplate(mat) : null);

    /// <summary>The bundled preset a material is made from, read once per preset; null when it has none.</summary>
    private MtrlInfo? PresetTemplate(MaterialSetup mat)
    {
        if (mat.SourcePath.Length > 0)
            return MaterialFile.Read(mat.SourcePath, out _);
        if (MaterialPresetLibrary.FindPresetPath(mat) is not { } preset)
            return null;
        if (!_presetTemplates.TryGetValue(preset, out var template))
        {
            var full = Path.Combine(_editor.Host.PluginDirectory, preset);
            try
            {
                template = File.Exists(full) ? MtrlReader.Read(File.ReadAllBytes(full)) : null;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or ArgumentException)
            {
                template = null;
            }
            _presetTemplates[preset] = template;
        }
        return template;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Groups
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Makes the groups and options made here, renames those renamed and sets changed option
    /// descriptions. What the mod gives each new one for an id replaces the one it had here, on the
    /// groups and wherever the items put things. Removed and reordered ones are left as the mod has them.
    /// </summary>
    private void SaveGroups(ModSession session, ModProject project, IReadOnlyList<PortItem> items)
    {
        using var one = project.OneChange("Changed options");
        var ids = Read.Ids;
        var groups = new Dictionary<Guid, Guid>();
        var places = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in _groups)
        {
            var read = Read.Groups.FirstOrDefault(g => g.Id == group.Id);
            var modGroup = read == null ? null : project.Meta.Groups.FirstOrDefault(g => ids.Group(g.Id) == group.Id);
            if (read == null || modGroup == null)
            {
                var type = group.Multi ? ModGroupType.Multi : ModGroupType.Single;
                var names = group.Options.Select(o => o.Name).ToList();
                string? madeId;
                List<OptionRef>? madeOptions = null;
                if (names.Count == 0)
                    madeId = session.AddGroup(group.Name, type);
                else
                {
                    madeOptions = session.MakeOptions(null, (group.Name, type), names);
                    madeId = madeOptions is { Count: > 0 } ? madeOptions[0].Group : null;
                }
                if (madeId == null)
                    continue;
                var newId = ids.Group(madeId);
                groups[group.Id] = newId;
                if (madeOptions != null)
                    Renumber(session, ids, group, newId, group.Options, madeOptions, places);
                group.Id = newId;
                continue;
            }

            if (group.Name.Trim().Length > 0 && group.Name.Trim() != read.Name)
                session.RenameGroup(modGroup.Id, group.Name);

            foreach (var option in group.Options)
            {
                if (read.Find(option.Id) is not { } was || ids.OptionOf(PackPlace.Of(group.Id, option.Id)) is not { } where)
                    continue;
                if (option.Name.Trim().Length > 0 && option.Name.Trim() != was.Name)
                    session.RenameOption(where, option.Name);
                if (option.Description != was.Description)
                    session.SetOptionDescription(where, option.Description);
            }

            var added = group.Options.Where(o => read.Find(o.Id) == null).ToList();
            if (added.Count > 0 && session.MakeOptions(modGroup.Id, null, added.Select(o => o.Name).ToList()) is { } made)
                Renumber(session, ids, group, group.Id, added, made, places);
        }

        if (groups.Count == 0 && places.Count == 0)
            return;
        foreach (var item in items)
        {
            item.Meta.Option = Moved(item.Meta.Option);
            foreach (var model in item.Models)
            {
                model.Option = Moved(model.Option);
                if (model.VariantGroup is { } g && groups.TryGetValue(g, out var to))
                    model.VariantGroup = to;
            }
            foreach (var material in item.Materials)
            {
                material.Option = Moved(material.Option);
                material.CopiedFrom = Moved(material.CopiedFrom);
                foreach (var tex in material.Textures)
                {
                    tex.Option = Moved(tex.Option);
                    if (tex.VariantGroup is { } g && groups.TryGetValue(g, out var to))
                        tex.VariantGroup = to;
                    foreach (var change in tex.Changes)
                        change.Place = Moved(change.Place)!;
                }
            }
            foreach (var rows in item.Meta.InPlaces)
                rows.Place = Moved(rows.Place)!;
            foreach (var timeline in item.Animation?.Timelines ?? [])
                foreach (var change in timeline.Changes)
                    change.Place = Moved(change.Place)!;
        }

        string? Moved(string? place) => place != null && places.TryGetValue(place, out var to) ? to : place;
    }

    /// <summary>Gives options made in the mod the ids the mod has for them, and sets their descriptions.</summary>
    private static void Renumber(ModSession session, PackIds ids, PackGroup group, Guid newGroupId, IReadOnlyList<PackOption> options,
        IReadOnlyList<OptionRef> made, Dictionary<string, string> places)
    {
        for (int i = 0; i < options.Count && i < made.Count; i++)
        {
            var option = options[i];
            var newId = ids.Option(made[i].Group, made[i].Option);
            places[PackPlace.Of(group.Id, option.Id)] = PackPlace.Of(newGroupId, newId);
            option.Id = newId;
            if (option.Description.Length > 0)
                session.SetOptionDescription(made[i], option.Description);
        }
    }

    /// <summary>Whether two lists of groups are the same as far as what is saved of them goes.</summary>
    private static bool SameGroups(IReadOnlyList<PackGroup> a, IReadOnlyList<PackGroup> b)
        => a.Count == b.Count && a.Zip(b).All(p => p.First.Id == p.Second.Id && p.First.Name == p.Second.Name
            && p.First.Options.Count == p.Second.Options.Count
            && p.First.Options.Zip(p.Second.Options).All(o => o.First.Id == o.Second.Id && o.First.Name == o.Second.Name
                                                             && o.First.Description == o.Second.Description));

    // ─────────────────────────────────────────────────────────────────────────
    // Items
    // ─────────────────────────────────────────────────────────────────────────

    private static string Fingerprint(PortItem item, (Func<Guid, string?> Linked, Func<MaterialSetup, string?> Pasted) refs)
        => ItemFingerprint.Of(item, item.IdentitySlots(), refs.Linked, refs.Pasted);

    /// <summary>
    /// Each material of the items by its item and position (see <see cref="ItemFingerprint.MaterialRef"/>), for a mesh part set to
    /// another item's material, and what a material pasted from a dyeable one is made dyeable from (<see cref="ItemFingerprint.PastedDyeables"/>).
    /// </summary>
    private static (Func<Guid, string?> Linked, Func<MaterialSetup, string?> Pasted) MaterialRefs(IReadOnlyList<PortItem> items)
    {
        var pasted = ItemFingerprint.PastedDyeables(items);
        var refs = new Dictionary<Guid, string>();
        foreach (var item in items)
            for (int m = 0; m < item.Materials.Count; m++)
                refs.TryAdd(item.Materials[m].Id, pasted(item.Materials[m]) is { } dyeable
                    ? $"{item.Key}:{m}:dyeable:{dyeable}" : ItemFingerprint.MaterialRef(item, m));
        return (id => refs.GetValueOrDefault(id), pasted);
    }

    private static PortItem Copy(PortItem item) => new(item.Subject)
    {
        Models    = item.Models.Select(m => m.Clone()).ToList(),
        Materials = item.Materials.Select(m => m.Clone()).ToList(),
        Meta      = item.Meta.Clone(),
        Animation = item.Animation?.Clone(),
    };
}
