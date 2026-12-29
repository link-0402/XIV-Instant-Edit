using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Resources;
using Newtonsoft.Json.Linq;
using TextureCost = InstantEdit.Services.TextureCompression.TextureCost;

namespace InstantEdit.Studio.Services.Project;

/// <summary>
/// An open mod read as the builder's items: what its files make, the groups it has, and the entries
/// of its contents shown as Other files (those no item takes in full, and each entry of an item made
/// of several, as its Files switch opens only the first).
/// </summary>
internal sealed record ModItems(
    IReadOnlyList<PortItem> Items,
    IReadOnlyList<PackGroup> Groups,
    IReadOnlyList<ModGroupView> KeptGroups,
    IReadOnlyDictionary<uint, string> PartToggles,
    IReadOnlyList<string> OtherRoots,
    IReadOnlyDictionary<uint, IReadOnlyList<string>> RootsByItem,
    PackIds Ids,
    IReadOnlyDictionary<string, OptionRef> VariantOptions,
    IReadOnlyDictionary<uint, IReadOnlyList<(OptionRef Option, string Identity)>> ManipulationsByItem)
{
    public static readonly ModItems Empty = new([], [], [], new Dictionary<uint, string>(), [], new Dictionary<uint, IReadOnlyList<string>>(), new PackIds([]),
        new Dictionary<string, OptionRef>(StringComparer.OrdinalIgnoreCase), new Dictionary<uint, IReadOnlyList<(OptionRef Option, string Identity)>>());
}

/// <summary>
/// The builder's ids for a mod's groups and options: the group's or option's own id when it is a GUID,
/// else one derived from its position, the same every time the mod is read.
/// </summary>
internal sealed class PackIds
{
    private readonly Dictionary<(Guid Group, Guid Option), OptionRef> _options = new();

    public PackIds(IReadOnlyList<ModGroupView> groups)
    {
        foreach (var group in groups)
            foreach (var option in group.Options.Concat(group.FileSets))
                _options.TryAdd((Group(group.Id), Option(group.Id, option.Ref.Option)), option.Ref);
    }

    public Guid Group(string modGroupId)
        => Guid.TryParse(modGroupId, out var id) ? id : MetaIds.Derive(Guid.Empty, "group/" + modGroupId);

    public Guid Option(string modGroupId, string modOptionId)
        => Guid.TryParse(modOptionId, out var id) ? id : MetaIds.Derive(Group(modGroupId), "option/" + modOptionId);

    /// <summary>Where an option's files go, as the builder saves it (see <see cref="PackPlace"/>).</summary>
    public string Place(OptionRef option)
        => option.IsDefault ? PackPlace.Default : PackPlace.Of(Group(option.Group), Option(option.Group, option.Option));

    /// <summary>The option a place names: the default files for "", null for null or a place this mod has no option for.</summary>
    public OptionRef? OptionOf(string? place)
    {
        if (place == null)
            return null;
        if (place.Length == 0)
            return OptionRef.Default;
        return PackPlace.TryParse(place, out var group, out var option) && _options.TryGetValue((group, option), out var found) ? found : null;
    }
}

/// <summary>
/// Reads the resource graph of an open mod as builder items. A model set is the item of each slot its
/// models are for (or the item they were added as), a hairstyle, face, tail or ear is a feature of the
/// lowest race it has models for, a weapon model is its weapon, and the animations of an emote are that
/// emote. Each item gets one race entry per model, one set-up per material (each race's copy folded
/// into one), a slot per texture, and the metadata the mod has for its set. No file is read: what the
/// files say is on the graph's nodes.
/// </summary>
internal static class ModItemReader
{
    private static readonly Regex PapPath = new(@"^chara/human/c(?<race>\d{4})/animation/a0001/bt_common/(?<key>.+)\.pap$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TmbPath = new(@"^chara/action/(?<key>.+)\.tmb$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex GearName = new(@"c(?<race>\d{4})(?<kind>[ea])(?<id>\d{4})_(?<slot>[a-z]{3})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex SkinMaterialPath = new(@"^chara/human/c(?<race>\d{4})/obj/(?:body/b|face/f)(?<id>\d{4})/material/(?:v\d{4}/)?mt_c\k<race>(?<kind>[bf])\k<id>_[^/]+\.mtrl$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex HairSkeletonPath = new(@"^chara/human/c(?<race>\d{4})/skeleton/hair/h(?<id>\d{4})/skl_c\k<race>h\k<id>\.sklb$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static ModItems Read(ResourceGraph graph, PenumbraModMeta meta, IReadOnlyList<AddedItem> added, IItemCatalog catalog,
        IReadOnlyList<ProvidedMaterial>? provided = null)
        => new Reader(meta, added, catalog, provided ?? []).Read(graph);

    /// <summary>The nodes one item took, before they are made into its set-up.</summary>
    private sealed class Draft(PortSubject subject)
    {
        public PortSubject Subject { get; } = subject;
        public List<ResourceNode> Models { get; } = new();
        public List<ResourceNode> Animations { get; } = new();

        /// <summary>Materials of its set and slot no model of the mod names (a recolor's, on the game's model).</summary>
        public List<ResourceNode> Materials { get; } = new();

        /// <summary>The game's materials whose textures the mod replaces, with no material of its own (a recolor of textures only), and those textures.</summary>
        public List<GameMaterial> GameMaterials { get; } = new();
        public List<ResourceNode> Textures { get; } = new();

        /// <summary>The effect files of an item the mod gives only an effect: where the item goes.</summary>
        public List<ResourceNode> Effects { get; } = new();

        /// <summary>Its first model, taken apart: the set and slot its metadata and part toggles are for.</summary>
        public ModelPathInfo? Model { get; set; }

        public List<string> Roots { get; } = new();
    }

    private sealed class Reader
    {
        private readonly PenumbraModMeta _meta;
        private readonly IReadOnlyList<AddedItem> _added;
        private readonly IItemCatalog _catalog;
        private readonly IReadOnlyList<ProvidedMaterial> _provided;
        private readonly PackIds _ids;
        private readonly Dictionary<string, uint> _addedBySet = new(StringComparer.Ordinal);
        private readonly Dictionary<uint, Draft> _drafts = new();
        private readonly List<Draft> _order = new();
        private readonly List<string> _otherRoots = new();
        private readonly Dictionary<OptionRef, string> _optionKeys = new();
        private readonly HashSet<string> _keyedGroups = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, OptionRef> _variantOptions = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(OptionRef Option, JObject Body, ParsedManipulation Parsed)> _manipulations = new();
        private readonly Dictionary<uint, IReadOnlyList<(OptionRef Option, string Identity)>> _manipulationsByItem = new();
        private readonly HashSet<string> _effectFiles = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The nodes an item took (its models and materials, and the files of its options' texture changes).</summary>
        private readonly HashSet<ResourceNode> _taken = new();

        /// <summary>The files read as variants of a model or texture.</summary>
        private readonly HashSet<ResourceNode> _variantNodes = new();

        /// <summary>The files some item's slot reads as its own: never another slot's change.</summary>
        private readonly HashSet<ResourceNode> _slotFiles = new();

        /// <summary>The place and path of each file read as a slot's own or as a change, across every item: one slot has each.</summary>
        private readonly HashSet<(OptionRef Place, string Path)> _claimed = new();

        /// <summary>Each item's reading of its slots' changes, run once every item's own slots are known.</summary>
        private readonly List<Action> _readChanges = new();

        /// <summary>The options of the mod's Single and Multi groups: with the default files, the places the window has.</summary>
        private readonly HashSet<OptionRef> _places = new();
        private ResourceGraph? _graph;

        public Reader(PenumbraModMeta meta, IReadOnlyList<AddedItem> added, IItemCatalog catalog, IReadOnlyList<ProvidedMaterial> provided)
        {
            _provided = provided;
            _meta = meta;
            _added = added;
            _catalog = catalog;
            _ids = new PackIds(meta.Groups);
            foreach (var group in meta.Groups.Where(g => g.Type is ModGroupType.Single or ModGroupType.Multi))
                foreach (var option in group.Options.Concat(group.FileSets))
                    _places.Add(option.Ref);
            foreach (var item in added)
                foreach (var path in item.Models)
                    if (ModelNaming.Parse(path) is { } info && SetSlot(info.Path, info) is { } key)
                        _addedBySet.TryAdd(key, item.Key);
            foreach (var option in meta.FileCarriers())
                foreach (var json in meta.Manipulations(option))
                    if (json["Manipulation"] is JObject body)
                        _manipulations.Add((option, body, MetaManipulations.Parse(json)));
        }

        public ModItems Read(ResourceGraph graph)
        {
            _graph = graph;
            foreach (var root in graph.Roots)
            {
                int taken = root.Id.StartsWith("set:", StringComparison.Ordinal) ? TakeSet(root)
                          : root.Section == ResourceSection.Animations ? TakeAnimations(root)
                          : 0;
                // A root partly taken is listed under its items and in Other files too, so no file drops out of sight.
                if (taken == 0 || taken < root.Nodes.Count)
                    _otherRoots.Add(root.Id);
            }
            TakeEffects(graph);
            foreach (var item in _added)
                if (!_drafts.ContainsKey(item.Key) && _catalog.Subject(item.Key) is { } subject)
                    DraftFor(subject);
            foreach (var record in _provided)
                if (!_drafts.ContainsKey(record.Item) && _catalog.Subject(record.Item) is { } subject)
                    DraftFor(subject);

            var items = _order.Select(Build).ToList();
            foreach (var read in _readChanges)
                read();
            // An entry whose every file an item took (an option's texture read as a change) is the items' now.
            _otherRoots.RemoveAll(id => graph.Roots.FirstOrDefault(r => r.Id == id) is { Nodes.Count: > 0 } root && root.Nodes.TrueForAll(_taken.Contains));
            var partToggles = new Dictionary<uint, string>();
            var kept = new List<ModGroupView>();
            foreach (var group in _meta.Groups)
            {
                if (group.Type is ModGroupType.Single or ModGroupType.Multi)
                    continue;
                var toggled = group.Type == ModGroupType.Imc ? PartToggleItems(group) : [];
                if (toggled.Count == 0)
                    kept.Add(group);
                foreach (var key in toggled)
                    partToggles.TryAdd(key, group.Id);
            }
            // The Parts group a build or a save made for an item (the mod's own toggle group says nothing of how one is set up).
            foreach (var item in items)
                if (item.Subject is GearSubject gear && partToggles.TryGetValue(item.Key, out var toggles) && Guid.TryParse(toggles, out var toggleId)
                    && toggleId == PartToggleGroups.IdFor(gear.Item.Slot, gear.Item.ModelId))
                    item.Meta.Parts = PartsSetup(toggles, PartToggleGroups.NamingName(items, item));

            var groups = _meta.Groups.Where(g => g.Type is ModGroupType.Single or ModGroupType.Multi).Select(g =>
            {
                var json = _meta.CopyGroup(g.Id);
                var options = json?["Options"] as JArray;
                return new PackGroup
                {
                    Id          = _ids.Group(g.Id),
                    Name        = g.Name,
                    Description = (string?)json?["Description"] ?? string.Empty,
                    Multi       = g.Type == ModGroupType.Multi,
                    Priority    = _meta.GroupPriority(g.Id),
                    Page        = _meta.GroupPage(g.Id),
                    Options     = g.Options.Select(o => new PackOption
                    {
                        Id          = _ids.Option(g.Id, o.Ref.Option),
                        Name        = o.Name,
                        Description = (string?)(options?.ElementAtOrDefault(o.Index) as JObject)?["Description"] ?? string.Empty,
                        OnByDefault = _meta.IsOptionDefault(g, o.Index),
                        Priority    = _meta.OptionPriority(o.Ref),
                        Key         = _optionKeys.GetValueOrDefault(o.Ref) ?? string.Empty,
                    }).ToList(),
                };
            }).ToList();

            // An item's Files switch opens only its first entry, so an item made of several keeps them all in Other files.
            var several = _order.Where(d => d.Roots.Count > 1).SelectMany(d => d.Roots).ToHashSet(StringComparer.Ordinal);
            var other = _otherRoots.ToHashSet(StringComparer.Ordinal);
            var listed = graph.Roots.Select(r => r.Id).Where(id => other.Contains(id) || several.Contains(id)).ToList();

            var rootsByItem = _order.ToDictionary(d => d.Subject.Key, d => (IReadOnlyList<string>)d.Roots);
            return new ModItems(items, groups, kept, partToggles, listed, rootsByItem, _ids, _variantOptions, _manipulationsByItem);
        }

        // ── Taking nodes ─────────────────────────────────────────────────────

        private int TakeSet(ResourceRoot root)
        {
            var models = root.Nodes
                .Where(n => n.Kind == ResourceKind.Model && (HasFile(n) || n.Pinned))
                .Select(n => (Node: n, Info: ModelNaming.Parse(n.GamePath)))
                .Where(m => m.Info != null)
                .Select(m => (m.Node, Info: m.Info!))
                .OrderBy(m => m.Info.Slot ?? (EquipSlot)int.MaxValue)   // stable: a set's items in slot order
                .ToList();

            int taken = 0;
            foreach (var (node, info) in models)
            {
                if (SubjectFor(info, models.Select(m => m.Info)) is not { } subject)
                    continue;
                var draft = DraftFor(subject);
                draft.Models.Add(node);
                draft.Model ??= info;
                if (!draft.Roots.Contains(root.Id))
                    draft.Roots.Add(root.Id);
                _taken.Add(node);
                taken++;
            }

            // A material no model of the mod names (top-level: nothing points at it) joins the item of the set
            // and slot it is named for, made when the mod has no model for it (a recolor on the game's model).
            var materials = root.Nodes
                .Where(n => n.Kind == ResourceKind.Material && HasFile(n))
                .Select(n => (Node: n, Info: NamedModel(n.GamePath)))
                .Where(m => m.Info != null)
                .Select(m => (m.Node, Info: m.Info!))
                .OrderBy(m => m.Info.Slot ?? (EquipSlot)int.MaxValue)
                .ToList();
            foreach (var (node, info) in materials)
            {
                // No item takes a body's models, so they say nothing of its materials.
                if (SubjectFor(info, models.Select(m => m.Info).Where(m => m.Kind != GameModelKind.Body)) is not { } subject)
                    continue;
                var draft = DraftFor(subject);
                draft.Materials.Add(node);
                draft.Model ??= info;
                if (!draft.Roots.Contains(root.Id))
                    draft.Roots.Add(root.Id);
                _taken.Add(node);
                taken++;
            }

            if (taken == 0 && root.GameMaterials.Count > 0)
                taken = TakeTextures(root);
            return taken;
        }

        /// <summary>
        /// Textures alone (a recolor on the game's materials) are the item of the game's materials that
        /// load them, when those load every one. Two of those materials of one name (two variant folders)
        /// would fold into one set-up, so such a set is left as it is; so is one whose materials of two
        /// races fold into one set-up (named for the base race) but load different textures.
        /// </summary>
        private int TakeTextures(ResourceRoot root)
        {
            var textures = root.Nodes.Where(HasFile).ToList();
            bool Loads(GameMaterial material, ResourceNode texture)
                => material.Textures.Any(t => string.Equals(t.GamePath, texture.GamePath, StringComparison.OrdinalIgnoreCase));
            static string Folded(GameMaterial material)
                => MaterialNaming.WithRaceCode(Path.GetFileNameWithoutExtension(material.GamePath), MaterialNaming.BaseRaceCode(PlayerGender.Male));
            static string Loaded(GameMaterial material)
                => string.Join("|", material.Textures.Select(t => t.GamePath.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal));
            if (textures.Count == 0 || !textures.TrueForAll(t => root.GameMaterials.Any(m => Loads(m, t)))
                || root.GameMaterials.GroupBy(m => Path.GetFileName(m.GamePath), StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1)
                || root.GameMaterials.GroupBy(Folded, StringComparer.OrdinalIgnoreCase).Any(g => g.Select(Loaded).Distinct(StringComparer.Ordinal).Count() > 1))
                return 0;

            var taken = new HashSet<ResourceNode>();
            foreach (var material in root.GameMaterials)
            {
                if (NamedModel(material.GamePath) is not { } info || SubjectFor(info, []) is not { } subject)
                    continue;
                var draft = DraftFor(subject);
                draft.GameMaterials.Add(material);
                draft.Model ??= info;
                if (!draft.Roots.Contains(root.Id))
                    draft.Roots.Add(root.Id);
                foreach (var texture in textures.Where(t => Loads(material, t)))
                {
                    if (!draft.Textures.Contains(texture))
                        draft.Textures.Add(texture);
                    taken.Add(texture);
                }
            }
            return taken.Count;
        }

        /// <summary>
        /// The gear model a material is named for (mt_c0101e6000_top_a: the set's top), when it is in that set's folder; for a
        /// body's or a face's material (mt_c0201b0001_bibo), that body or face.
        /// </summary>
        private static ModelPathInfo? NamedModel(string materialPath)
        {
            if (SkinMaterialPath.Match(materialPath) is { Success: true } skin)
                return ModelNaming.Parse(FeatureNaming.ModelGamePath(skin.Groups["kind"].Value is "b" or "B" ? SubjectKind.Body : SubjectKind.Face,
                    skin.Groups["race"].Value, ushort.Parse(skin.Groups["id"].Value, CultureInfo.InvariantCulture)));
            if (GearName.Match(Path.GetFileName(materialPath)) is not { Success: true } name)
                return null;
            var kind = name.Groups["kind"].Value.ToLowerInvariant();
            var id   = name.Groups["id"].Value;
            var path = $"chara/{(kind == "e" ? "equipment" : "accessory")}/{kind}{id}/model/c{name.Groups["race"].Value}{kind}{id}_{name.Groups["slot"].Value.ToLowerInvariant()}.mdl";
            return string.Equals(ResourceNaming.SetKey(path), ResourceNaming.SetKey(materialPath), StringComparison.OrdinalIgnoreCase)
                ? ModelNaming.Parse(path) : null;
        }

        private int TakeAnimations(ResourceRoot root)
        {
            int taken = 0;
            foreach (var node in root.Nodes)
            {
                if (!HasFile(node) || TimelineKey(node.GamePath, out _) is not { } key || _catalog.AnimationFor(key) is not { } target)
                    continue;
                var draft = DraftFor(new AnimationSubject(target));
                draft.Animations.Add(node);
                if (!draft.Roots.Contains(root.Id))
                    draft.Roots.Add(root.Id);
                taken++;
            }
            return taken;
        }

        /// <summary>
        /// Gear the mod gives an effect and no file of its own besides (a build of an item with an effect alone): the
        /// item an IMC row names, when the mod has the file that row's effect number loads in the row's option. The
        /// item is read as if it had the game's model, so its rows and effect are read as any other's.
        /// </summary>
        private void TakeEffects(ResourceGraph graph)
        {
            var taken = new HashSet<ResourceNode>();
            foreach (var (option, _, parsed) in _manipulations)
            {
                if (parsed.Imc is not { Entry.VfxId: > 0 and var number, Slot: { } slot } imc
                    || !imc.ObjectType.Equals("Equipment", StringComparison.OrdinalIgnoreCase) && !imc.ObjectType.Equals("Accessory", StringComparison.OrdinalIgnoreCase)
                    || _catalog.Gear(slot, imc.PrimaryId) is not { } gear
                    || ModelNaming.Parse(PathNormalizer.GamePath(new GearSubject(gear).ModelGamePath(RaceInfo.BaseFor(PlayerGender.Male)))) is not { } info
                    || ItemEffectTarget.FromModel(info.Path) is not { } target || SubjectFor(info, []) is not { } subject)
                    continue;
                var node = graph.FindAll(target.EffectPath(number)).FirstOrDefault(n => n.IsModContent && n.Option == option && HasFile(n));
                if (node == null || _drafts.TryGetValue(subject.Key, out var had) && had.Model != null)
                    continue;
                var draft = DraftFor(subject);
                draft.Model ??= info;
                if (!draft.Effects.Contains(node))
                    draft.Effects.Add(node);
                taken.Add(node);
                if (graph.Roots.FirstOrDefault(r => r.Nodes.Contains(node)) is { } root && !draft.Roots.Contains(root.Id))
                    draft.Roots.Add(root.Id);
            }
            // An entry of effect files alone is the items' now.
            _otherRoots.RemoveAll(id => graph.Roots.FirstOrDefault(r => r.Id == id) is { Nodes.Count: > 0 } root && root.Nodes.TrueForAll(taken.Contains));
        }

        /// <summary>The item a model is for: the one it was added as, else the game's item, weapon or feature of its set.</summary>
        private PortSubject? SubjectFor(ModelPathInfo info, IEnumerable<ModelPathInfo> rootModels)
        {
            if (SetSlot(info.Path, info) is { } key && _addedBySet.TryGetValue(key, out var addedKey) && _catalog.Subject(addedKey) is { } added
                && (info.Kind != GameModelKind.Body && info.Kind != GameModelKind.Face || rootModels.Any(m => m.Race == info.Race)))
                return added;
            switch (info.Kind)
            {
                case GameModelKind.Equipment or GameModelKind.Accessory when info.Slot is { } slot:
                    return _catalog.Gear(slot, info.PrimaryId) is { } item ? new GearSubject(item) : null;
                case GameModelKind.Weapon:
                    return _catalog.Weapon(info.PrimaryId, info.SecondaryId) is { } weapon ? new WeaponSubject(weapon) : null;
                case GameModelKind.Monster or GameModelKind.Demihuman:
                    return _catalog.Creature(info.Kind, info.PrimaryId, info.SecondaryId, info.Slot) is { } creature ? new CreatureSubject(creature) : null;
                // A material the mod has no model of its race for: a set's entry lists every race's, and each is that race's own.
                case GameModelKind.Body or GameModelKind.Face when !rootModels.Any(m => m.Kind == info.Kind && m.PrimaryId == info.PrimaryId && m.Race == info.Race):
                    return RaceInfo.FromCode(info.Race) is { } own && new FeatureSubject(FeatureKind(info.Kind), own, info.PrimaryId) is var feature
                           && _catalog.Has(feature) ? feature : null;
                case GameModelKind.Hair or GameModelKind.Face or GameModelKind.Tail or GameModelKind.Ear:
                    var race = rootModels.Where(m => m.Kind == info.Kind && m.PrimaryId == info.PrimaryId && RaceInfo.FromCode(m.Race) != null)
                        .Select(m => m.Race).DefaultIfEmpty().Min();
                    return RaceInfo.FromCode(race) is { } lowest ? new FeatureSubject(FeatureKind(info.Kind), lowest, info.PrimaryId) : null;
                default:
                    return null;
            }
        }

        private Draft DraftFor(PortSubject subject)
        {
            if (_drafts.TryGetValue(subject.Key, out var draft))
                return draft;
            _drafts[subject.Key] = draft = new Draft(subject);
            _order.Add(draft);
            return draft;
        }

        // ── Building items ───────────────────────────────────────────────────

        private PortItem Build(Draft draft)
        {
            var item = new PortItem(draft.Subject);
            if (draft.Subject is AnimationSubject animation)
            {
                // One just added, with no files yet, goes where it was added into.
                var added = draft.Animations.Count == 0 ? _added.FirstOrDefault(a => a.Key == animation.Key) : null;
                // Files only in several options: each has its own, and the item is in none of them.
                var options = draft.Animations.Select(n => n.Option).Distinct().ToList();
                var place = added != null ? OptionRef.Parse(added.Option)
                          : options.Count > 1 && !options.Contains(OptionRef.Default) ? OptionRef.Default : MostCommon(draft.Animations.Select(n => n.Option));
                item.Meta.Option = _ids.Place(place);
                item.Animation = Animation(animation.Target, draft.Animations, place, _ids);
                return item;
            }

            // One model in every option of a single-choice group (and not in the default files) is one entry with a variant per option.
            var variants = new List<(ModGroupView Group, List<ResourceNode> Nodes)>();
            foreach (var samePath in draft.Models.Where(HasFile).GroupBy(n => n.GamePath, StringComparer.OrdinalIgnoreCase))
                if (VariantsOf(samePath) is { } set)
                    variants.Add(set);
            var inVariant = variants.SelectMany(v => v.Nodes).ToHashSet();

            // An item with no model of its own (a recolor) goes where its materials, or its textures, are.
            var placed = draft.Models.Where(n => !inVariant.Contains(n)).ToList();
            var itemPlace = MostCommon((placed.Count > 0 || draft.Models.Count > 0 ? placed
                : draft.Materials.Count > 0 ? draft.Materials : draft.Textures.Count > 0 ? draft.Textures : draft.Effects).Select(PlaceOf));
            // Only materials provided elsewhere: it is where their textures are.
            if (draft.Models.Count + draft.Materials.Count + draft.Textures.Count + draft.Effects.Count == 0
                && _provided.Where(p => p.Item == draft.Subject.Key).Select(p => OptionRef.Parse(p.Option)).ToList() is { Count: > 0 } recorded)
                itemPlace = MostCommon(recorded);
            // One just added that has no model to list (a body) goes where it was added into.
            if (draft.Models.Count + draft.Materials.Count + draft.Textures.Count + draft.Effects.Count == 0
                && !_provided.Any(p => p.Item == draft.Subject.Key)
                && _added.FirstOrDefault(a => a.Key == draft.Subject.Key) is { } justAdded)
                itemPlace = OptionRef.Parse(justAdded.Option);
            item.Meta.Option = _ids.Place(itemPlace);

            var materials = new Materials(this, draft.Subject is FeatureSubject feature ? feature.Race.RaceCode : MaterialNaming.BaseRaceCode(PlayerGender.Male), itemPlace);
            materials.Expect(draft.Models.SelectMany(n => n.Children).Select(c => c.Node)
                .Where(n => n.Kind == ResourceKind.Material && HasFile(n)).Concat(draft.Materials));
            // Before the models, so a mesh naming one is linked to it.
            foreach (var record in _provided.Where(p => p.Item == item.Key))
                materials.AddProvided(record);
            // One entry per variant set (a game path), not per group: a group may carry several races' models.
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in draft.Models)
            {
                if (!inVariant.Contains(node))
                {
                    var entry = NewEntry(node);
                    entry.SourcePath = HasFile(node) ? SourceOf(node) : string.Empty;
                    entry.Option = Relative(PlaceOf(node), itemPlace);
                    entry.MaterialLinks = LinksOf(node, materials);
                    // A dummy, written or still waiting to be, is set up as one.
                    if (node.Replacement?.Generated?.Kind == GeneratedKind.DummyModel
                        || node.Dummy && node.Replacement?.Generated?.Kind != GeneratedKind.Model)
                    {
                        entry.UseDummy = true;
                        entry.SourcePath = string.Empty;
                    }
                    item.Models.Add(entry);
                    continue;
                }
                var set = variants.First(v => v.Nodes.Contains(node));
                if (!emitted.Add(node.GamePath))
                    continue;
                var variant = NewEntry(node);
                variant.UseVariants = true;
                variant.VariantGroup = _ids.Group(set.Group.Id);
                variant.VariantPaths = set.Nodes.Select(SourceOf).ToList();
                variant.VariantMaterialLinks = set.Nodes.Select(n => LinksOf(n, materials)).ToList();
                KeyOptions(set.Group, set.Nodes);
                item.Models.Add(variant);
            }
            foreach (var material in draft.Materials)
                materials.Add(material);
            foreach (var material in draft.GameMaterials)
                materials.AddGame(material, draft.Textures);
            item.Materials = materials.Finish(item.Models);
            // A race's model in another place is that place's own copy of the item's own one (the one with the item, else the first).
            foreach (var race in item.Models.Where(m => !m.UseVariants).GroupBy(m => m.RaceGender))
            {
                var own = race.FirstOrDefault(m => m.Option == null) ?? race.First();
                foreach (var copy in race.Where(m => m != own))
                    copy.IsOptionCopy = true;
            }
            ReadMeta(item, draft, itemPlace);
            ReadEffect(item, draft, itemPlace);
            return item;
        }

        private static RaceModelEntry NewEntry(ResourceNode node)
        {
            var entry = new RaceModelEntry();
            if (ModelNaming.Parse(node.GamePath) is { } info && RaceInfo.FromCode(info.Race) is { } race)
            {
                entry.Race = race.Race;
                entry.Gender = race.Gender;
            }
            return entry;
        }

        /// <summary>
        /// The emote's rows (and a row for any other timeline of it the mod has), with the files for each: those in
        /// <paramref name="itemPlace"/> are the item's own, those of another option that option's.
        /// </summary>
        private static AnimationSetup Animation(AnimationTarget target, List<ResourceNode> nodes, OptionRef itemPlace, PackIds ids)
        {
            var setup = AnimationSetup.For(target);
            var found = nodes.Select(n => (Node: n, Key: TimelineKey(n.GamePath, out var race)!, Race: race)).ToList();
            foreach (var key in found.Select(f => f.Key).Distinct(StringComparer.Ordinal))
                if (!setup.Timelines.Exists(t => t.Key == key))
                    setup.Timelines.Add(new AnimationTimelineSetup { Key = key, Label = key });

            var own = found.Where(f => f.Node.Option == itemPlace).ToList();
            setup.Races = (own.Count > 0 ? own : found).Where(f => f.Race != null).Select(f => f.Race!).Distinct().Order(StringComparer.Ordinal).ToList();
            foreach (var row in setup.Timelines)
            {
                List<string> races;
                (row.PapSource, row.TmbSource, races) = FilesOf(own.Where(f => f.Key == row.Key));
                if (races.Count > 0 && !races.SequenceEqual(setup.Races))
                    row.Races = races;
                foreach (var option in found.Where(f => f.Key == row.Key && f.Node.Option != itemPlace).GroupBy(f => f.Node.Option))
                {
                    var change = new AnimationChange { Place = ids.Place(option.Key) };
                    (change.PapSource, change.TmbSource, races) = FilesOf(option);
                    if (races.Count > 0 && !races.SequenceEqual(row.Races ?? setup.Races))
                        change.Races = races;
                    row.Changes.Add(change);
                }
            }
            return setup;

            static (string Pap, string Tmb, List<string> Races) FilesOf(IEnumerable<(ResourceNode Node, string Key, string? Race)> files)
            {
                var all = files.ToList();
                var paps = all.Where(f => f.Race != null).OrderBy(f => f.Race, StringComparer.Ordinal).ToList();
                return (paps.Count > 0 ? paps[0].Node.DiskPath : string.Empty, all.FirstOrDefault(f => f.Race == null).Node?.DiskPath ?? string.Empty,
                    paps.Select(p => p.Race!).Distinct().ToList());
            }
        }

        /// <summary>
        /// The EQP, EST and EQDP entries the mod has for the item's set and slot; each of those and of its IMC
        /// entries is one the item holds (<see cref="ModItems.ManipulationsByItem"/>). EQP and EST entries in the
        /// item's place are its own, those of another place that place's (<see cref="ItemMeta.InPlaces"/>), and those of
        /// the default files the item's own of a kind its place has none of; EQDP entries are read from any option.
        /// EQP entries of the set for a slot the item covers are its too (see <see cref="ReadCoveredEqp"/>).
        /// </summary>
        private void ReadMeta(PortItem item, Draft draft, OptionRef itemPlace)
        {
            if (draft.Model is not { } model)
                return;
            // A place's own rows; one with no EQP entry of its own keeps the item's, as one made in the window does.
            var ownEqp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PlaceMeta RowsIn(OptionRef option)
            {
                var place = _ids.Place(option);
                if (item.Meta.In(place) is not { } rows)
                    item.Meta.InPlaces.Add(rows = new PlaceMeta { Place = place });
                return rows;
            }
            var holds = new List<(OptionRef Option, string Identity)>();
            _manipulationsByItem[item.Key] = holds;
            bool gear = model.Kind is GameModelKind.Equipment or GameModelKind.Accessory;
            var estSlot = model.Kind switch
            {
                GameModelKind.Hair => "hair",
                GameModelKind.Face => "face",
                GameModelKind.Equipment when model.Slot == EquipSlot.Body => "body",
                GameModelKind.Equipment when model.Slot == EquipSlot.Head => "head",
                _ => null,
            };
            foreach (var (option, body, parsed) in _manipulations)
            {
                bool onSet = JsonNumbers.GetInt(body["SetId"], -1) == model.PrimaryId;
                bool sameSlot = SlotInfo.TryFromPenumbra(body.Value<string>("Slot"), out var bodySlot) && bodySlot == model.Slot;
                bool held = parsed.Type switch
                {
                    MetaType.Eqp or MetaType.Eqdp => gear && onSet && sameSlot,
                    MetaType.Est => estSlot != null && onSet && string.Equals(body.Value<string>("Slot"), estSlot, StringComparison.OrdinalIgnoreCase),
                    MetaType.Imc => parsed.Imc is { } imc && MetaManipulations.Targets(imc, model),
                    _ => false,
                };
                if (held)
                    holds.Add((option, parsed.Identity));
                switch (parsed.Type)
                {
                    case MetaType.Eqp when gear && onSet
                                        && SlotInfo.TryFromPenumbra(body.Value<string>("Slot"), out var slot) && slot == model.Slot
                                        && ulong.TryParse(body["Entry"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var eqp):
                        if (option == itemPlace || !IsPlace(option))
                            item.Meta.EqpEntry ??= eqp;
                        else if (ownEqp.Add(_ids.Place(option)))
                        {
                            var rows = RowsIn(option);
                            rows.EqpEntry = eqp;
                            rows.OwnEqp = true;
                        }
                        break;
                    case MetaType.Est when estSlot != null && onSet
                                        && string.Equals(body.Value<string>("Slot"), estSlot, StringComparison.OrdinalIgnoreCase)
                                        && RaceInfo.TryFromPenumbra(body.Value<string>("Race"), body.Value<string>("Gender"), out var race):
                        (option == itemPlace || !IsPlace(option) ? item.Meta.EstByRace : RowsIn(option).EstByRace)
                            .TryAdd(race.ToString("D4", CultureInfo.InvariantCulture), (ushort)JsonNumbers.GetInt(body["Entry"], 0));
                        break;
                    case MetaType.Eqdp when gear && parsed.Eqdp is { HasModel: false } eqdp && eqdp.SetId == model.PrimaryId && eqdp.Slot == model.Slot:
                        item.Meta.VanillaModelsOff.Add(eqdp.Race.ToString("D4", CultureInfo.InvariantCulture));
                        break;
                }
            }
            // An item in an option whose option has no rows of a kind takes the default files' rows of that kind as its own.
            bool eqpFromDefault = false;
            if (item.Meta.In(PackPlace.Default) is { } under)
            {
                if (item.Meta.EqpEntry == null && ownEqp.Remove(PackPlace.Default))
                {
                    eqpFromDefault = true;
                    item.Meta.EqpEntry = under.EqpEntry;
                    (under.EqpEntry, under.OwnEqp) = (null, false);
                }
                if (item.Meta.EstByRace.Count == 0)
                {
                    foreach (var (race, id) in under.EstByRace)
                        item.Meta.EstByRace[race] = id;
                    under.EstByRace.Clear();
                }
                if (under.EstByRace.Count == 0 && !ownEqp.Contains(PackPlace.Default))
                    item.Meta.InPlaces.Remove(under);
            }
            if (gear)
                ReadCoveredEqp(item, model, itemPlace, eqpFromDefault, holds);
            // A place with rows but no EQP of its own keeps none: the item's applies there underneath (PlaceMeta.OwnEqp).
            if (model.Kind == GameModelKind.Hair)
                foreach (var file in _meta.AllFiles())
                    if (HairSkeletonPath.Match(file.GamePath) is { Success: true } match)
                        item.Meta.ModHairSkeletons.Add((match.Groups["race"].Value, ushort.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture)));
        }

        /// <summary>
        /// The EQP entries of the item's set for slots it may cover (<see cref="ItemMeta.CoveredEqp"/>), beside its own entry in the
        /// same place: a slot the mod has no item of the set for, unless that entry shows it. Where the mod has no entry the
        /// game's isn't known here, so the slot counts as covered.
        /// </summary>
        private void ReadCoveredEqp(PortItem item, ModelPathInfo model, OptionRef itemPlace, bool eqpFromDefault, List<(OptionRef Option, string Identity)> holds)
        {
            var rows = new List<(OptionRef Option, string Identity, EquipSlot Slot, ulong Entry)>();
            foreach (var (option, body, parsed) in _manipulations)
                if (parsed.Type == MetaType.Eqp && JsonNumbers.GetInt(body["SetId"], -1) == model.PrimaryId
                    && SlotInfo.TryFromPenumbra(body.Value<string>("Slot"), out var slot) && slot != model.Slot
                    && ulong.TryParse(body["Entry"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var entry))
                    rows.Add((option, parsed.Identity, slot, entry));
            if (rows.Count == 0)
                return;
            bool Elsewhere(EquipSlot slot)
                => _drafts.Values.Any(d => d.Model is { Kind: GameModelKind.Equipment } other && other.PrimaryId == model.PrimaryId && other.Slot == slot);
            foreach (var (option, identity, slot, entry) in rows)
            {
                bool own = option == itemPlace || !IsPlace(option) || option.IsDefault && eqpFromDefault;
                var place = own ? null : item.Meta.In(_ids.Place(option));
                if (!own && place is not { OwnEqp: true } || Elsewhere(slot))
                    continue;
                var covered = EqpInfo.Covered(model.Slot ?? EquipSlot.Body, (own ? item.Meta.EqpEntry : place!.EqpEntry) ?? 0,
                    other => rows.Where(r => r.Option == option && r.Slot == other).Select(r => r.Entry).FirstOrDefault(), Elsewhere);
                if (covered.Contains(slot) && (own ? item.Meta.CoveredEqp : place!.CoveredEqp).TryAdd(slot, entry))
                    holds.Add((option, identity));
            }
        }

        /// <summary>
        /// The effect the mod gives a gear item (<see cref="ItemMeta.Effect"/>): the file its place has under an
        /// effect number its IMC rows there name (the place's and the default files' rows, lowest number first).
        /// An item whose rows name only the game's own effects keeps none, and so does one whose effect file
        /// another slot of the set already took, as the set's slots share one effect folder: its set-up shows
        /// the file without holding it.
        /// </summary>
        private void ReadEffect(PortItem item, Draft draft, OptionRef place)
        {
            if (draft.Model is not { } model || ItemEffectTarget.FromModel(model.Path) is not { } target)
                return;
            var numbers = _manipulations
                .Where(m => (m.Option == place || m.Option.IsDefault) && m.Parsed is { Type: MetaType.Imc, Imc: { } imc } && MetaManipulations.Targets(imc, model))
                .Select(m => m.Parsed.Imc!.Entry.VfxId)
                .Where(number => number != 0)
                .Distinct()
                .Order();
            foreach (var number in numbers)
            {
                var path = target.EffectPath(number);
                if (!_meta.TryGetFile(place, path, out _))
                    continue;
                if (!_effectFiles.Add($"{place.Serialize()}|{path}"))
                    return;
                var node = _graph?.FindAll(path).FirstOrDefault(n => n.IsModContent && n.Option == place && HasFile(n));
                var effect = new ItemEffectSetup { Number = number };
                // A copy of a game effect still waiting to be written is read as that copy.
                if (node?.Replacement is { Removes: false } pending && !string.IsNullOrWhiteSpace(pending.GameSource))
                    effect.GamePath = pending.GameSource;
                else if (node != null)
                    effect.File = SourceOf(node);
                else
                    return;
                item.Meta.Effect = effect;
                return;
            }
        }

        /// <summary>The items an Imc group switches single attributes of (one bit per option): their part toggles.</summary>
        private List<uint> PartToggleItems(ModGroupView group)
        {
            if (_meta.CopyGroup(group.Id) is not { } json || json["Identifier"] is not JObject identifier
                || MetaManipulations.ParseImc(identifier, json["DefaultEntry"]) is not { } imc
                || json["Options"] is not JArray { Count: > 0 } options
                || !options.All(o => o is JObject option && BitOperations.PopCount((uint)JsonNumbers.GetInt(option["AttributeMask"], 0)) == 1))
                return [];
            return _order.Where(d => d.Model is { } model && MetaManipulations.Targets(imc, model)).Select(d => d.Subject.Key).ToList();
        }

        /// <summary>
        /// How a Parts group made here is set up, as the item keeps it (normalised: null for the group as made by default): its
        /// name, each option's name by the letter its attribute bit stands for, and the options not picked by default as off.
        /// </summary>
        private PartToggleSetup? PartsSetup(string groupId, string itemName)
        {
            if (_meta.CopyGroup(groupId) is not { } json || json["Options"] is not JArray options)
                return null;
            long defaults = json["DefaultSettings"] is JValue { Type: JTokenType.Integer } picked ? (long)picked : 0;
            var setup = new PartToggleSetup { Name = (string?)json["Name"] ?? string.Empty };
            for (int i = 0; i < options.Count; i++)
            {
                int mask = JsonNumbers.GetInt((options[i] as JObject)?["AttributeMask"], 0);
                if (BitOperations.PopCount((uint)mask) != 1)
                    continue;
                var letter = ((char)('a' + BitOperations.TrailingZeroCount(mask))).ToString();
                setup.Parts[letter] = new PartSetup { Name = (string?)options[i]["Name"] ?? string.Empty, Off = i >= 63 || (defaults & (1L << i)) == 0 };
            }
            return PartToggleSetup.Normalised(setup, PartToggleGroups.DefaultName(itemName));
        }

        // ── Places and variants ──────────────────────────────────────────────

        /// <summary>
        /// The nodes of one file that every option of a single-choice group carries, in option order. None when
        /// the default files carry it too: each option's file is then its own copy, or a change.
        /// </summary>
        private (ModGroupView Group, List<ResourceNode> Nodes)? VariantsOf(IEnumerable<ResourceNode> sameFile)
        {
            var nodes = sameFile.Where(HasFile).ToList();
            if (nodes.Exists(n => n.Option.IsDefault))
                return null;
            foreach (var group in _meta.Groups)
            {
                if (group.Type != ModGroupType.Single || group.FileSets.Count < 2)
                    continue;
                var picked = group.FileSets.Select(o => nodes.FirstOrDefault(n => n.Option == o.Ref)).ToList();
                if (picked.TrueForAll(n => n != null))
                    return (group, picked.OfType<ResourceNode>().ToList());
            }
            return null;
        }

        /// <summary>
        /// Keys a variant group's options by the file each holds, the way the builder names a variant's
        /// option (<see cref="PortSession.VariantKeys"/>), so it finds them again. One file in two options
        /// gets a number after its name in the second.
        /// </summary>
        private void KeyOptions(ModGroupView group, List<ResourceNode> nodes)
        {
            // Each variant file's own option, for every set of the group (a group may carry several races' files).
            foreach (var node in nodes)
            {
                _variantOptions.TryAdd(SourceOf(node), node.Option);
                _variantNodes.Add(node);
            }
            if (!_keyedGroups.Add(group.Id))
                return;
            var keys = PortSession.VariantKeys(nodes.Select(SourceOf).ToList());
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in nodes)
            {
                var key = keys[SourceOf(node)];
                for (int n = 2; !used.Add(key); n++)
                    key = $"{keys[SourceOf(node)]} {n}";
                _optionKeys[node.Option] = key;
            }
        }

        /// <summary>Where a node's file goes: its option, or for a game model listed for an added item, that item's.</summary>
        private OptionRef PlaceOf(ResourceNode node)
        {
            if (!node.Pinned || node.IsModContent)
                return node.Option;
            var added = _added.FirstOrDefault(a => a.Models.Exists(p => string.Equals(PathNormalizer.GamePath(p), node.GamePath, StringComparison.OrdinalIgnoreCase)));
            return added == null ? node.Option : OptionRef.Parse(added.Option);
        }

        /// <summary>The place most of them are in; the default files win a tie, then the first.</summary>
        private static OptionRef MostCommon(IEnumerable<OptionRef> places)
        {
            var counts = places.GroupBy(p => p).Select(g => (Place: g.Key, Count: g.Count())).ToList();
            if (counts.Count == 0)
                return OptionRef.Default;
            int most = counts.Max(c => c.Count);
            return counts.Exists(c => c.Place.IsDefault && c.Count == most) ? OptionRef.Default : counts.First(c => c.Count == most).Place;
        }

        /// <summary>
        /// Whether an option is a place the window shows (the default files, or an option of a Single or Multi group): only
        /// there can a file be an option's own copy or change; one of another group's (a Combining container) folds into the item's as before.
        /// </summary>
        private bool IsPlace(OptionRef option) => option.IsDefault || _places.Contains(option);

        /// <summary>A place as the builder saves it under what it belongs to: null when it is the same place.</summary>
        private string? Relative(OptionRef place, OptionRef parent) => place == parent ? null : _ids.Place(place);

        /// <summary>The node has a file of the mod's, or one being added, that is not being taken out.</summary>
        private static bool HasFile(ResourceNode node)
            => node.Origin is OriginKind.ModFile or OriginKind.Added && node.Replacement is not { Removes: true };

        /// <summary>The file a node is made from: what its replacement takes, else the mod's own.</summary>
        private static string SourceOf(ResourceNode node)
            => node.Replacement is { Removes: false } replacement && !string.IsNullOrWhiteSpace(replacement.SourcePath) ? replacement.SourcePath : node.DiskPath;

        /// <summary>Which set-up each mesh uses: as a model being made here was set up, else as its file names them.</summary>
        private static List<int> LinksOf(ResourceNode model, Materials materials)
        {
            var read = materials.Links(model);
            if (model.Replacement?.Generated is not { Kind: GeneratedKind.Model or GeneratedKind.DummyModel } generated)
                return read;
            // It links to the item's materials it will name (see ResourceGraphBuilder): each is a set-up, in that order.
            foreach (var material in model.Children.Select(c => c.Node).Where(n => n.Kind == ResourceKind.Material && HasFile(n)))
                materials.Add(material);
            return generated.Links is { } saved ? materials.SavedLinks(saved.ToList(), generated.WrittenNames) : read;
        }

        private static string? SetSlot(string gamePath, ModelPathInfo info)
            => ResourceNaming.SetKey(gamePath) is { } set ? $"{set}|{info.Kind}|{info.Slot}" : null;

        private static SubjectKind FeatureKind(GameModelKind kind) => kind switch
        {
            GameModelKind.Hair => SubjectKind.Hair,
            GameModelKind.Face => SubjectKind.Face,
            GameModelKind.Tail => SubjectKind.Tail,
            GameModelKind.Body => SubjectKind.Body,
            _                  => SubjectKind.Ear,
        };

        /// <summary>
        /// An item's material set-ups, each race's copy of a material in one place folded into one (named for
        /// <c>raceCode</c>), with the slot each of its textures fills. A material of the same name in another
        /// place is that place's own copy, after the item's own materials; one read from the same file as a
        /// set-up's stays folded into it.
        /// </summary>
        private sealed class Materials(Reader reader, string raceCode, OptionRef itemPlace)
        {
            /// <summary>Where a copy's index starts until <see cref="Finish"/> puts the copies after the item's own materials.</summary>
            private const int CopyBase = 1 << 20;

            private readonly Dictionary<(string Name, OptionRef Place), int> _byKey = new();
            private readonly Dictionary<string, ResourceNode> _ownNode = new(StringComparer.OrdinalIgnoreCase);
            private readonly List<MaterialSetup> _copies = new();
            private readonly Dictionary<MaterialSetup, OptionRef> _placeOf = new(ReferenceEqualityComparer.Instance);
            private readonly Dictionary<MaterialSetup, HashSet<string>> _files = new(ReferenceEqualityComparer.Instance);
            private readonly Dictionary<TextureSlot, ResourceNode> _slotNodes = new(ReferenceEqualityComparer.Instance);

            /// <summary>The item's own set-ups; with <see cref="Finish"/>, its copies after them.</summary>
            public List<MaterialSetup> Setups { get; } = new();

            /// <summary>
            /// The material files the item will read, so the own one of each name is known before any is read: the one
            /// in the item's place, else the first in a place the window has, else the first.
            /// </summary>
            public void Expect(IEnumerable<ResourceNode> materials)
            {
                foreach (var material in materials)
                {
                    var name = NameOf(material);
                    _files_in.Add((name.ToLowerInvariant(), material.Option));
                    if (!_ownNode.TryGetValue(name, out var had)
                        || had.Option != itemPlace && (material.Option == itemPlace || !reader.IsPlace(had.Option) && reader.IsPlace(material.Option)))
                        _ownNode[name] = material;
                }
            }

            /// <summary>
            /// The set-ups, copies last with the models' links to them moved there, each copy's textures the original writes
            /// shared, and the files other places have at an own slot's path read as that slot's changes.
            /// </summary>
            public List<MaterialSetup> Finish(List<RaceModelEntry> models)
            {
                Reorder(models);
                int own = Setups.Count;
                foreach (var copy in _copies)
                {
                    var place = _placeOf[copy];
                    var originals = Setups.Where(s => string.Equals(s.Name, copy.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                    foreach (var slot in copy.Textures)
                    {
                        if (slot.IsShared || slot.UseVariants || string.IsNullOrWhiteSpace(slot.GamePath))
                            continue;
                        var path = PathNormalizer.GamePath(slot.GamePath);
                        // A copy reads the original's texture from the default files; an original in an option has it written again in the copy's.
                        bool elsewhere = _slotNodes.TryGetValue(slot, out var node) && node.Option != place;
                        if (elsewhere || originals.Exists(o => _placeOf[o].IsDefault && o.Textures.Exists(t => !t.IsShared && !string.IsNullOrWhiteSpace(t.GamePath)
                                                                                     && PathNormalizer.SameGamePath(t.GamePath, path))))
                            Share(slot, path);
                    }
                }
                Setups.AddRange(_copies);
                if (_copies.Count > 0)
                    ModelMaterialLinks.Remap(models, i => i >= CopyBase ? own + i - CopyBase : i);
                reader._slotFiles.UnionWith(_slotNodes.Where(slot => !slot.Key.IsShared).Select(slot => slot.Value));   // a copy's shared slot leaves its file to the original's change
                reader._readChanges.Add(() => ReadChanges(own));   // once every item's own files are known
                return Setups;
            }

            /// <summary>A copy's slot made to read what is at <paramref name="path"/>, as a material pasted into an option reads its original's.</summary>
            private static void Share(TextureSlot slot, string path)
            {
                slot.SharedGamePath = path;
                slot.SharedFrom     = null;
                slot.GamePath       = string.Empty;
                slot.SourcePath     = string.Empty;
                slot.Option         = null;
                slot.UseWhiteDummy  = false;
                slot.Changes.Clear();
            }

            /// <summary>
            /// The file another place has at the path an own slot of the item's own materials writes: that slot's change there,
            /// unless it is the slot's own file, any item's own file for a slot, a variant, or in a place the window doesn't have.
            /// One path's files go to the first slot of any item that writes it. A placeholder takes none: its options' files
            /// stay under Other files.
            /// </summary>
            private void ReadChanges(int own)
            {
                var claimed = reader._claimed;
                for (int m = 0; m < own; m++)
                {
                    foreach (var slot in Setups[m].Textures)
                    {
                        if (slot.UseVariants || slot.UseWhiteDummy || slot.IsShared || string.IsNullOrWhiteSpace(slot.GamePath) || !_slotNodes.TryGetValue(slot, out var node))
                            continue;
                        var path = PathNormalizer.GamePath(slot.GamePath);
                        if (!claimed.Add((node.Option, path)) || reader._graph is not { } graph)
                            continue;
                        foreach (var other in graph.FindAll(path))
                        {
                            if (!other.IsModContent || !HasFile(other) || other.Option == node.Option || !reader.IsPlace(other.Option) || reader._variantNodes.Contains(other)
                                || reader._slotFiles.Contains(other)
                                || string.Equals(other.DiskPath, node.DiskPath, StringComparison.OrdinalIgnoreCase) || !claimed.Add((other.Option, path)))
                                continue;
                            slot.Changes.Add(new TextureChange { Place = reader._ids.Place(other.Option), SourcePath = SourceOf(other) });
                            reader._taken.Add(other);
                        }
                    }
                }
            }

            private MaterialSetup At(int index) => index >= CopyBase ? _copies[index - CopyBase] : Setups[index];

            private string NameOf(ResourceNode material) => MaterialNaming.WithRaceCode(Path.GetFileNameWithoutExtension(material.GamePath), raceCode);

            /// <summary>
            /// Which set-up each mesh uses: the one its material was folded into, or Keep for a material
            /// the mod does not carry (the game's, a body mod's, or one nothing has).
            /// </summary>
            public List<int> Links(ResourceNode model)
            {
                var links = new List<int>();
                for (int mesh = 0; mesh < model.MeshSlots.Count; mesh++)
                {
                    var trimmed = model.OwnMaterial(mesh).Replace('\\', '/').Trim().TrimStart('/');
                    var link = ModelMaterialLinks.Keep;
                    if (trimmed.Length > 0)
                    {
                        var requested = trimmed.Contains('/') ? PathNormalizer.GamePath(trimmed) : ResourceNaming.RelativeMaterialPath(model.GamePath, trimmed);
                        var fileName = Path.GetFileName(requested);
                        var material = model.Children.Select(c => c.Node)
                            .FirstOrDefault(n => n.Kind == ResourceKind.Material && string.Equals(n.FileName, fileName, StringComparison.OrdinalIgnoreCase));
                        if (material != null && HasFile(material))
                            link = IndexOf(material);
                        else if (_providedNames.TryGetValue(MaterialNaming.WithRaceCode(Path.GetFileNameWithoutExtension(fileName), raceCode), out var provided))
                            link = provided;
                    }
                    links.Add(link);
                }
                return links;
            }

            private readonly Dictionary<string, int> _providedNames = new(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<(string Name, OptionRef Place)> _files_in = new();

            /// <summary>Where each provided set-up stood in the item's list when it was saved.</summary>
            private readonly Dictionary<MaterialSetup, int> _recordedAt = new(ReferenceEqualityComparer.Instance);

            /// <summary>
            /// A written model's saved links count the list as it was saved; while set-ups are still being read, a
            /// provided one is elsewhere in it, so each link goes by the name the model was written with.
            /// </summary>
            public List<int> SavedLinks(List<int> saved, IReadOnlyList<string> names)
            {
                if (_recordedAt.Count == 0)
                    return saved;
                for (int i = 0; i < saved.Count; i++)
                {
                    int at = saved[i];
                    if (at < 0 || at >= names.Count)
                        continue;
                    var name = MaterialNaming.WithRaceCode(names[at], raceCode);
                    int found = Setups.FindIndex(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)
                                                      || string.Equals(MaterialNaming.WithRaceCode(s.Name, raceCode), name, StringComparison.OrdinalIgnoreCase));
                    if (found >= 0)
                        saved[i] = found;
                }
                return saved;
            }

            /// <summary>Puts the provided set-ups back where they stood, and the models' links with them.</summary>
            private void Reorder(List<RaceModelEntry> models)
            {
                if (_recordedAt.Count == 0)
                    return;
                var order = Setups.Where(s => !_recordedAt.ContainsKey(s)).ToList();
                foreach (var (setup, at) in _recordedAt.Where(p => Setups.Contains(p.Key)).OrderBy(p => p.Value))
                    order.Insert(Math.Clamp(at, 0, order.Count), setup);
                var moved = Setups.Select(s => order.IndexOf(s)).ToList();
                ModelMaterialLinks.Remap(models, i => i < moved.Count ? moved[i] : i);
                Setups.Clear();
                Setups.AddRange(order);
            }

            /// <summary>
            /// Adds a material the mod only has textures of: the set-up its record keeps, each slot read from the mod's file
            /// at its path. One the mod has a .mtrl of by now is read from that instead.
            /// </summary>
            public void AddProvided(ProvidedMaterial record)
            {
                var name = MaterialNaming.WithRaceCode(record.Material.Name, raceCode);
                var option = OptionRef.Parse(record.Option);
                if (_files_in.Contains((name.ToLowerInvariant(), option)))
                    return;
                var setup = record.Material.Clone();
                setup.Option = reader.Relative(option, itemPlace);
                for (int t = 0; t < setup.Textures.Count; t++)
                {
                    var had = setup.Textures[t];
                    if (had.IsShared || string.IsNullOrWhiteSpace(had.GamePath) || reader._graph is not { } graph)
                        continue;
                    var nodes = graph.FindAll(PathNormalizer.GamePath(had.GamePath))
                        .Where(n => n.IsModContent && HasFile(n) && reader.IsPlace(n.Option)).ToList();
                    if (nodes.Count == 0)
                        continue;
                    var slot = Slot(had.Type, nodes, option);
                    slot.Postfix = had.Postfix;
                    setup.Textures[t] = slot;
                    reader._taken.UnionWith(nodes.Where(n => n.Option == (nodes.Find(x => x.Option == option) ?? nodes[0]).Option));
                }
                _placeOf[setup] = option;
                _files[setup] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int index;
                if (_providedNames.ContainsKey(name))
                {
                    setup.IsOptionCopy = true;
                    _copies.Add(setup);
                    index = CopyBase + _copies.Count - 1;
                }
                else
                {
                    Setups.Add(setup);
                    index = Setups.Count - 1;
                    _providedNames[name] = index;
                    _recordedAt[setup] = record.Index;
                }
                _byKey.TryAdd(Key(name, option), index);
            }

            /// <summary>Adds a material no mesh links to (or finds the set-up it was folded into).</summary>
            public void Add(ResourceNode material) => IndexOf(material);

            /// <summary>
            /// Adds a game material the mod replaces only textures of: a slot per texture role it uses,
            /// the mod's texture where it has one, else the game's, shared. It is made from the game's
            /// material while its shader stays.
            /// </summary>
            public void AddGame(GameMaterial material, IReadOnlyList<ResourceNode> textures)
            {
                var fileName = Path.GetFileNameWithoutExtension(material.GamePath);
                var name = MaterialNaming.WithRaceCode(fileName, raceCode);
                if (_byKey.TryGetValue((name, itemPlace), out var index))
                {
                    At(index).ModPaths.TryAdd(RaceCodeIn(fileName), material.GamePath);
                    return;
                }
                var shaderType = material.ShaderPackage is { } shpk && ShaderInfo.FromShaderPack(shpk) is { } shader ? shader : ShaderType.Character;
                var setup = new MaterialSetup { Name = name, ShaderType = shaderType, ModShader = shaderType, FromGame = material.GamePath };
                setup.ModPaths[RaceCodeIn(fileName)] = material.GamePath;
                var byType = material.Textures
                    .Where(t => Array.IndexOf(TextureTypeInfo.Labels, t.Role) >= 0)
                    .GroupBy(t => TextureTypeInfo.FromIndex(Array.IndexOf(TextureTypeInfo.Labels, t.Role)), t => t.GamePath);
                foreach (var paths in byType)
                {
                    var path = paths.First();
                    var nodes = textures.Where(n => string.Equals(n.GamePath, path, StringComparison.OrdinalIgnoreCase)).ToList();
                    setup.Textures.Add(nodes.Count > 0
                        ? Slot(paths.Key, nodes, itemPlace)
                        : new TextureSlot { Type = paths.Key, Postfix = MaterialNaming.DefaultPostfix(paths.Key), SharedGamePath = path });
                }
                _byKey[Key(name, itemPlace)] = Setups.Count;
                _placeOf[setup] = itemPlace;
                _files[setup] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Setups.Add(setup);
            }

            private int IndexOf(ResourceNode material)
            {
                var fileName = Path.GetFileNameWithoutExtension(material.GamePath);
                var name = MaterialNaming.WithRaceCode(fileName, raceCode);
                if (_byKey.TryGetValue(Key(name, material.Option), out var index))
                {
                    At(index).ModPaths.TryAdd(RaceCodeIn(fileName), material.GamePath);
                    NoteOrigin(At(index), material);
                    _files[At(index)].Add(material.DiskPath);
                    return index;
                }
                // A copy in another place: the own one of its name is read first, where it would be without copies.
                if (_ownNode.TryGetValue(name, out var ownNode) && ownNode.Option != material.Option && !_byKey.ContainsKey(Key(name, ownNode.Option)))
                    IndexOf(ownNode);
                // The same file as a set-up of its name (an option pointing at the default files' .mtrl), or a place the
                // window doesn't have, is that set-up (the item's own first).
                var same = _byKey.Where(k => k.Key.Name == Key(name, material.Option).Name).Select(k => k.Value).Order().ToList();
                int hit = same.FindIndex(at => _files[At(at)].Contains(material.DiskPath) || !reader.IsPlace(material.Option));
                if (hit >= 0)
                {
                    _byKey[Key(name, material.Option)] = same[hit];
                    return same[hit];
                }
                bool copy = same.Count > 0;

                var shaderType = material.ShaderPackage is { } shpk && ShaderInfo.FromShaderPack(shpk) is { } shader ? shader : ShaderType.Character;
                var setup = new MaterialSetup
                {
                    Name       = name,
                    ShaderType = shaderType,
                    ModShader  = shaderType,
                    FromMod    = material.GamePath,
                    Option     = reader.Relative(material.Option, itemPlace),
                    IsOptionCopy = copy,
                    CopiedFrom   = copy ? reader._ids.Place(material.Option) : null,   // its own file, read from there
                };
                // A material being made here is set up as it was made: its file is not read until it is written.
                if (material.Replacement is { Removes: false, Authored: { } made })
                {
                    setup.ShaderType  = made.ShaderType;
                    setup.ModShader   = made.ModShader;
                    setup.FromMod     = made.FromMod;
                    setup.FromGame    = made.FromGame;
                    // Edited in the Files view: a copy of the mod's or the game's material, which only its replacement says.
                    // One without a bundled preset starts from the game's anyway (see LiveCompiler).
                    if (setup.FromMod.Length == 0 && setup.FromGame.Length == 0
                        && (material.Replacement.CloneModMaterial || material.Replacement.CloneGameMaterial && MaterialPresetLibrary.FindPresetPath(made) != null))
                    {
                        var origin = PathNormalizer.GamePath(material.Replacement.TemplateGamePath);
                        (setup.FromMod, setup.FromGame) = material.Replacement.CloneModMaterial ? (origin, string.Empty) : (string.Empty, origin);
                        setup.ModShader = made.ShaderType;
                    }
                    setup.Translucent = made.Translucent;
                    setup.ShowBackfaces = made.ShowBackfaces;
                    setup.Template    = made.Template;
                    setup.SourcePath  = made.SourcePath;
                }
                setup.ModPaths[RaceCodeIn(fileName)] = material.GamePath;
                NoteOrigin(setup, material);
                setup.Textures.AddRange(Textures(material));
                _placeOf[setup] = material.Option;
                _files[setup] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { material.DiskPath };
                if (copy)
                {
                    _copies.Add(setup);
                    index = CopyBase + _copies.Count - 1;
                }
                else
                {
                    Setups.Add(setup);
                    index = Setups.Count - 1;
                }
                _byKey[Key(name, material.Option)] = index;
                return index;
            }

            /// <summary>A material made here from one somewhere else (a renamed one) is made from that one again.</summary>
            private static void NoteOrigin(MaterialSetup setup, ResourceNode material)
            {
                if (material.Replacement is { Removes: false, Authored: not null } made && (made.CloneModMaterial || made.CloneGameMaterial)
                    && PathNormalizer.GamePath(made.TemplateGamePath) is var origin && !PathNormalizer.SameGamePath(origin, material.GamePath))
                    setup.Origins[material.GamePath] = origin;
            }

            /// <summary>A set-up's key: its name in any case, and the place it is read in.</summary>
            private static (string Name, OptionRef Place) Key(string name, OptionRef place) => (name.ToLowerInvariant(), place);

            /// <summary>A slot per texture role the material uses, the first texture of each role; a texture in every option of a group is its variants.</summary>
            private IEnumerable<TextureSlot> Textures(ResourceNode material)
            {
                var byType = material.Children
                    .Where(c => c.Node.Kind == ResourceKind.Texture && c.Node.Replacement is not { Removes: true }
                                && Array.IndexOf(TextureTypeInfo.Labels, c.Role) >= 0)
                    .GroupBy(c => TextureTypeInfo.FromIndex(Array.IndexOf(TextureTypeInfo.Labels, c.Role)), c => c.Node);
                bool skin = SkinMaterialPath.IsMatch(material.GamePath);
                foreach (var nodes in byType)
                {
                    var slot = Slot(nodes.Key, nodes.ToList(), material.Option);
                    // A skin's texture the mod has no file for is the game's, which other skins use too: a file put there gets a path of its own.
                    if (skin && !slot.UseVariants && nodes.All(n => !HasFile(n) && n.Replacement == null))
                    {
                        slot.GamePath      = string.Empty;
                        slot.UseWhiteDummy = false;
                    }
                    yield return slot;
                }
            }

            /// <summary>
            /// The slot of one role, read from the first of its textures (the one in the material's place, when there is one);
            /// a texture in every option of a group is its variants.
            /// </summary>
            private TextureSlot Slot(TextureType type, List<ResourceNode> nodes, OptionRef materialPlace)
            {
                var first = nodes.Find(n => n.Option == materialPlace) ?? nodes[0];
                var slot = new TextureSlot
                {
                    Type     = type,
                    Postfix  = MaterialNaming.DefaultPostfix(type),
                    GamePath = first.GamePath,
                };
                if (reader.VariantsOf(nodes.Where(n => n.GamePath == first.GamePath)) is { } variants)
                {
                    slot.UseVariants  = true;
                    slot.VariantGroup = reader._ids.Group(variants.Group.Id);
                    slot.VariantPaths = variants.Nodes.Select(SourceOf).ToList();
                    reader.KeyOptions(variants.Group, variants.Nodes);
                }
                else if (HasFile(first))
                {
                    slot.SourcePath = SourceOf(first);
                    slot.Option     = reader.Relative(first.Option, materialPlace);
                }

                // A texture being made here is set up as it was made, not as the file it replaces is.
                if (first.Replacement is { Removes: false } replacement)
                {
                    if (!slot.UseVariants && replacement.Generated?.Slot is { } made)
                        slot = MadeSlot(slot, made);
                    else
                        slot.Compression = replacement.Compression;
                }
                else if (first.Texture is { } header)
                {
                    if (CompressionOf(header.Format) is { } compression)
                        slot.Compression = compression;
                    slot.UseWhiteDummy = header is { Width: 16, Height: 16 };
                }
                if (!slot.UseVariants && HasFile(first))
                    _slotNodes[slot] = first;
                return slot;
            }

            /// <summary>The slot a texture was made from, at the path, role and place the mod has it; other places' files are read after.</summary>
            private static TextureSlot MadeSlot(TextureSlot read, TextureSlot made)
            {
                var slot = made.Clone();
                slot.Type           = read.Type;
                slot.GamePath       = read.GamePath;
                slot.Option         = read.Option;
                slot.SharedGamePath = string.Empty;
                slot.UseVariants    = false;
                slot.VariantGroup   = null;
                slot.VariantPaths   = new List<string>();
                slot.VariantNames.Clear();
                slot.Changes.Clear();
                return slot;
            }

            private static string RaceCodeIn(string name) => MaterialNaming.RaceCodeIn(name);

            private static TextureCompression? CompressionOf(uint format) => format switch
            {
                TextureCost.Bc7 => TextureCompression.Bc7,
                TextureCost.Bc5 => TextureCompression.Bc5,
                TextureCost.Bc3 => TextureCompression.Bc3,
                _ when (format & 0xF000) == 0x1000 => TextureCompression.None,
                _ => null,
            };
        }

        /// <summary>The timeline an animation file is for, by the paths the builder writes them at; the pap's race, null for a tmb.</summary>
        private static string? TimelineKey(string gamePath, out string? race)
        {
            race = null;
            if (PapPath.Match(gamePath) is { Success: true } pap)
            {
                var code = pap.Groups["race"].Value;
                if (!ushort.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || RaceInfo.FromCode(value) == null)
                    return null;
                race = code;
                return pap.Groups["key"].Value;
            }
            return TmbPath.Match(gamePath) is { Success: true } tmb ? tmb.Groups["key"].Value : null;
        }
    }
}
