using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Services;
using Lumina.Data.Files;
using Lumina.Excel.Sheets;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Studio.Services;

/// <summary>
/// Provides slot + item browsing over the game's Item sheet so the user can
/// pick which piece of gear the imported outfit should replace.
/// </summary>
public sealed class GameDataService : IItemNames, Check.IItemVariants, Project.IItemCatalog
{
    private readonly IDataManager _data;
    private readonly IPluginLog   _log;

    /// <summary>Searchable equipment/accessory items (model-backed only), by slot.</summary>
    private volatile Dictionary<EquipSlot, List<GameItem>>? _itemsBySlot;
    private Dictionary<uint, GameItem>?            _itemsByRowId;
    private Dictionary<(bool Accessory, ushort SetId), List<(string Name, EquipSlot Slot)>>? _itemsBySet;
    private int                                    _cacheCount;
    private readonly object                        _cacheLock = new();

    /// <summary>The game's files for worker threads: existence and bytes only, nothing memoised.</summary>
    internal IVanillaFiles VanillaFiles { get; }

    /// <summary>
    /// The gear that uses a model set. Read-only once the item cache is built (it is published whole),
    /// so it is safe from the resource graph's worker; empty until then.
    /// </summary>
    IReadOnlyList<(string Name, EquipSlot Slot)> IItemNames.ForSet(bool accessory, ushort setId)
    {
        if (_itemsBySlot == null)
            return Array.Empty<(string, EquipSlot)>();
        return _itemsBySet != null && _itemsBySet.TryGetValue((accessory, setId), out var list)
            ? list
            : Array.Empty<(string, EquipSlot)>();
    }

    private sealed class GameFiles : IVanillaFiles
    {
        private readonly IDataManager _data;

        public GameFiles(IDataManager data) => _data = data;

        public bool Exists(string gamePath)
        {
            try { return _data.FileExists(gamePath); }
            catch (Exception) { return false; }
        }

        public byte[]? TryReadBytes(string gamePath)
        {
            try { return _data.GetFile(gamePath)?.Data; }
            catch (Exception) { return null; }
        }
    }

    // Per-item probes the validator asks about every tick; the answers never change
    // while the game is running, so each is computed once.
    private readonly Dictionary<(EquipSlot, ushort), HashSet<RaceGender>> _nativeRaces = new();
    private readonly Dictionary<(EquipSlot, ushort), bool>                _hasVanillaTemplate = new();

    public GameDataService(IDataManager data, IPluginLog log)
    {
        _data = data;
        _log  = log;
        VanillaFiles = new GameFiles(data);
    }

    /// <summary>A searchable game item from the Item excel sheet.</summary>
    public sealed class GameItem
    {
        public uint      RowId        { get; init; }
        public string    Name         { get; init; } = string.Empty;
        public ushort    ModelId      { get; init; }
        public ushort    Variant      { get; init; }
        public EquipSlot Slot         { get; init; }
        public bool      IsAccessory  { get; init; }

        /// <summary>The item's icon id, for the browser's tiles.</summary>
        public uint      Icon         { get; init; }

        public string ModelIdPadded  => ModelId.ToString("D4");
        public string ModelIdDisplay => $"{ModelIdPadded}-{Variant}";
    }

    /// <summary>All items for a slot, sorted by name. Triggers a cache build if needed.</summary>
    public List<GameItem> GetAllItemsForSlot(EquipSlot slot)
        => GetItemCache().TryGetValue(slot, out var list) ? list : new();

    /// <summary>Looks an item up by row ID (used to restore the last selection).</summary>
    public GameItem? GetItemByRowId(uint rowId)
    {
        GetItemCache();
        return _itemsByRowId != null && _itemsByRowId.TryGetValue(rowId, out var item)
            ? item
            : null;
    }

    /// <summary>Total number of cached items. Builds the cache if needed.</summary>
    public int CacheCount
    {
        get
        {
            GetItemCache();
            return _cacheCount;
        }
    }

    /// <summary>True once the item cache exists, so callers can avoid triggering a build on the render thread.</summary>
    public bool IsItemCacheReady => _itemsBySlot != null;

    /// <summary>Builds the item cache on a worker thread, so the first window draw does not stall the game.</summary>
    public System.Threading.Tasks.Task WarmUpAsync()
        => System.Threading.Tasks.Task.Run(() => GetItemCache());

    /// <summary>Whether this item has a vanilla material to clone. Cached per item.</summary>
    public bool HasVanillaMaterialTemplate(EquipSlot slot, ushort modelId)
    {
        lock (_hasVanillaTemplate)
        {
            if (_hasVanillaTemplate.TryGetValue((slot, modelId), out var known))
                return known;
        }

        bool found = false;
        for (int letter = 1; letter <= 26 && !found; letter++)
        {
            var path = MaterialNaming.MaterialGamePath(slot, modelId, MaterialNaming.DefaultName(slot, modelId, letter));
            try { found = _data.FileExists(path); }
            catch (Exception ex) { _log.Debug(ex, "[Studio] FileExists check failed for {0}", path); }
        }

        lock (_hasVanillaTemplate)
            _hasVanillaTemplate[(slot, modelId)] = found;
        return found;
    }

    /// <summary>
    /// Returns the race/gender combinations that already have their own model file
    /// for this item by default (as opposed to falling back to another race's model).
    /// </summary>
    public HashSet<RaceGender> GetNativeModelRaces(EquipSlot slot, ushort modelId)
    {
        lock (_nativeRaces)
        {
            if (_nativeRaces.TryGetValue((slot, modelId), out var cached))
                return cached;
        }

        var result = ProbeNativeModelRaces(slot, modelId);
        lock (_nativeRaces)
            _nativeRaces[(slot, modelId)] = result;
        return result;
    }

    private HashSet<RaceGender> ProbeNativeModelRaces(EquipSlot slot, ushort modelId)
    {
        var result = new HashSet<RaceGender>();
        foreach (var rg in RaceInfo.AllRaces)
        {
            var path = ModelNaming.ModelGamePath(slot, modelId, rg.RaceCode);
            try
            {
                if (_data.FileExists(path))
                    result.Add(rg);
            }
            catch (Exception ex)
            {
                _log.Debug(ex, "[Studio] FileExists check failed for {0}", path);
            }
        }
        return result;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Port subjects (gear and character features)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Highest feature id probed. Hair, face, tail and ear ids all stay well below this.</summary>
    private const int MaxFeatureId = 999;

    private readonly Dictionary<SubjectKind, System.Threading.Tasks.Task<IReadOnlyDictionary<RaceGender, IReadOnlyList<ushort>>>> _featureScans = new();
    private readonly Dictionary<(SubjectKind, ushort), HashSet<RaceGender>> _featureNativeRaces = new();
    private readonly Dictionary<string, IReadOnlyList<string>> _vanillaMaterialNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Every id of a feature kind that exists in the game, per race — found by probing the
    /// model path of each candidate id. Scanned once per kind on a worker; returns null until
    /// that scan has finished (the browser shows a wait state). Races with no ids are left out.
    /// </summary>
    internal IReadOnlyDictionary<RaceGender, IReadOnlyList<ushort>>? GetFeatureIds(SubjectKind kind)
    {
        System.Threading.Tasks.Task<IReadOnlyDictionary<RaceGender, IReadOnlyList<ushort>>> scan;
        lock (_featureScans)
        {
            if (!_featureScans.TryGetValue(kind, out scan!))
                _featureScans[kind] = scan = System.Threading.Tasks.Task.Run(() => ScanFeatureIds(kind));
        }
        return scan.IsCompletedSuccessfully ? scan.Result : null;
    }

    private IReadOnlyDictionary<RaceGender, IReadOnlyList<ushort>> ScanFeatureIds(SubjectKind kind)
    {
        var result = new Dictionary<RaceGender, IReadOnlyList<ushort>>();
        foreach (var rg in FeatureNaming.CandidateRaces(kind))
        {
            var ids = new List<ushort>();
            for (ushort id = 1; id <= MaxFeatureId; id++)
                if (HasFeature(new FeatureSubject(kind, rg, id)))
                    ids.Add(id);
            if (ids.Count > 0)
                result[rg] = ids;
        }
        // Every race is listed for bodies, with the ones of the race whose skin it wears.
        if (kind == SubjectKind.Body)
            foreach (var rg in RaceInfo.AllRaces)
                if (result.TryGetValue(RaceInfo.SkinOwner(rg), out var worn))
                    result.TryAdd(rg, worn);
        _log.Information("[Studio] {0} scan: {1} id(s) across {2} race(s)", kind, result.Values.Sum(l => l.Count), result.Count);
        return result;
    }

    /// <summary>Whether the game has a feature: its model, or for one of materials only its skin material.</summary>
    private bool HasFeature(FeatureSubject feature)
        => feature.MaterialsOnly ? SkinOf(feature).Count > 0 : Exists(feature.ModelGamePath(feature.Race));

    /// <summary>The game's skin materials of a face or a body (an Au Ra face has two); none for anything else.</summary>
    internal IReadOnlyList<(string GamePath, MtrlInfo Material)> SkinOf(PortSubject subject)
    {
        var found = new List<(string GamePath, MtrlInfo Material)>();
        if (subject is not FeatureSubject feature)
            return found;
        foreach (var ending in FeatureNaming.MaterialEndings(feature.Kind).Where(e => e is "a" or "fac_a" or "fac_b"))
            if (TryReadMaterial(GameMaterialPath(feature, ending)) is { } material
                && ShaderInfo.FromShaderPack(material.Material.ShaderPackageName) == ShaderType.Skin)
                found.Add(material);
        return found;
    }

    private static string GameMaterialPath(FeatureSubject feature, string ending)
        => feature.MaterialGamePath($"mt_c{feature.Race.RaceCode}{feature.IdDisplay}_{ending}", feature.Race);

    /// <summary>The race a weapon's single model row is kept under; weapons ignore it when building paths.</summary>
    internal static RaceGender WeaponRace => RaceInfo.BaseFor(PlayerGender.Male);

    /// <summary>
    /// Races that ship their own vanilla model for this subject. Gear: races with their own
    /// model for the item. Hair and other features: races that have this id at all.
    /// </summary>
    internal HashSet<RaceGender> GetNativeRaces(PortSubject subject)
    {
        if (subject is GearSubject gear)
            return GetNativeModelRaces(gear.Item.Slot, gear.Item.ModelId);

        // A weapon has one model for everyone, kept under the placeholder race its model row uses.
        if (subject is WeaponSubject or CreatureSubject)
            return Exists(subject.ModelGamePath(default)) ? new HashSet<RaceGender> { WeaponRace } : new HashSet<RaceGender>();

        if (subject is not FeatureSubject feature)
            return new HashSet<RaceGender>();
        var key = (feature.Kind, feature.Id);
        lock (_featureNativeRaces)
        {
            if (_featureNativeRaces.TryGetValue(key, out var cached))
                return cached;
        }

        var result = RaceInfo.AllRaces.Where(rg => HasFeature(new FeatureSubject(feature.Kind, rg, feature.Id))).ToHashSet();
        lock (_featureNativeRaces)
            _featureNativeRaces[key] = result;
        return result;
    }

    /// <summary>
    /// The material names the vanilla model of <paramref name="subject"/> for <paramref name="race"/>
    /// references, as written in the model (e.g. "/mt_c0101h0005_hir_a.mtrl"). Empty when there
    /// is no vanilla model; for a feature without one, the materials the game has for it. Cached per model path.
    /// </summary>
    internal IReadOnlyList<string> GetVanillaMaterialNames(PortSubject subject, RaceGender race)
    {
        var path = subject.ModelGamePath(race);
        lock (_vanillaMaterialNames)
        {
            if (_vanillaMaterialNames.TryGetValue(path, out var cached))
                return cached;
        }

        IReadOnlyList<string> names = subject is FeatureSubject { MaterialsOnly: true } feature
            ? FeatureNaming.MaterialEndings(feature.Kind).Select(ending => GameMaterialPath(feature, ending)).Where(Exists)
                .Select(found => found[found.LastIndexOf('/')..]).ToList()
            : Exists(path)
            ? GetVanillaModel(path, out _)?.MaterialNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>()
            : new List<string>();
        lock (_vanillaMaterialNames)
            _vanillaMaterialNames[path] = names;
        return names;
    }

    /// <summary>The race whose vanilla files describe a subject: a feature's own race, or gear's first native race.</summary>
    internal RaceGender? ReferenceRace(PortSubject subject)
        => subject.BaseRace ?? GetNativeRaces(subject).OrderBy(rg => rg.RaceCode, StringComparer.Ordinal).Cast<RaceGender?>().FirstOrDefault();

    /// <summary>Whether there is a vanilla material to clone for this subject when a shader has no bundled preset.</summary>
    internal bool HasVanillaMaterial(PortSubject subject)
    {
        if (subject is GearSubject gear)
            return HasVanillaMaterialTemplate(gear.Item.Slot, gear.Item.ModelId);
        var race = ReferenceRace(subject);
        return race != null && GetVanillaMaterialNames(subject, race.Value).Count > 0;
    }

    /// <summary>
    /// A vanilla material to clone for <paramref name="materialName"/> (or at it, when it is a game path): the vanilla material of
    /// that exact name if there is one, else the first material the vanilla model uses, else
    /// (gear) any material in the item's folder.
    /// </summary>
    internal (string GamePath, MtrlInfo Material)? FindVanillaMaterial(PortSubject subject, string materialName, RaceGender? race)
    {
        // Memoised: the validator asks every few seconds, and vanilla files never change. Callers
        // must not edit the returned material (the patcher works on a clone).
        var key = $"{subject.Key}|{materialName}|{race?.RaceCode}";
        lock (_vanillaMaterials)
            if (_vanillaMaterials.TryGetValue(key, out var cached))
                return cached;

        var found = FindVanillaMaterialUncached(subject, materialName, race);
        lock (_vanillaMaterials)
            _vanillaMaterials[key] = found;
        return found;
    }

    private readonly Dictionary<string, (string GamePath, MtrlInfo Material)?> _vanillaMaterials = new();

    private (string GamePath, MtrlInfo Material)? FindVanillaMaterialUncached(PortSubject subject, string materialName, RaceGender? race)
    {
        var exact = TryReadMaterial(materialName.StartsWith("chara/", StringComparison.Ordinal) ? materialName
            : subject.MaterialGamePath(subject.MaterialNameFor(materialName, race), race));
        if (exact != null)
            return exact;

        var reference = race ?? ReferenceRace(subject);
        if (reference != null)
        {
            foreach (var name in GetVanillaMaterialNames(subject, reference.Value))
            {
                var found = TryReadVanillaMaterial(subject, name, reference.Value);
                if (found != null)
                    return found;
            }
        }

        return subject is GearSubject gear ? FindVanillaMaterialTemplate(gear.Item.Slot, gear.Item.ModelId) : null;
    }

    /// <summary>
    /// The vanilla model's materials as editable set-ups: each material's name, its shader,
    /// and a texture slot per texture role it binds. Null when there is no vanilla model.
    /// </summary>
    internal List<MaterialSetup>? ReadVanillaMaterialLayout(PortSubject subject, RaceGender race)
    {
        var names = GetVanillaMaterialNames(subject, race);
        if (names.Count == 0)
            return null;

        var result = new List<MaterialSetup>();
        foreach (var referenced in names)
        {
            var name = MaterialNaming.SanitizeFileName(referenced.TrimStart('/'));
            var setup = new MaterialSetup { Name = name, ShaderType = subject.Kind is SubjectKind.Gear or SubjectKind.Weapon or SubjectKind.Minion or SubjectKind.Mount ? ShaderType.Character : ShaderType.Hair };

            var mtrl = TryReadVanillaMaterial(subject, referenced, race);
            if (mtrl != null)
            {
                var info = mtrl.Value.Material;
                setup.ShaderType = ShaderInfo.FromShaderPack(info.ShaderPackageName) ?? setup.ShaderType;
                if (setup.ShaderType == ShaderType.Skin && subject is FeatureSubject { MultiRace: false })
                    setup.Template = mtrl.Value.GamePath;
                foreach (var type in MaterialPatcher.TextureTypes(info))
                    setup.Textures.Add(new TextureSlot { Type = type, Postfix = MaterialNaming.DefaultPostfix(type), Compression = TextureCompression.Auto });
            }

            result.Add(setup);
        }
        return result;
    }

    /// <summary>The vanilla material a vanilla model references, from the first of the subject's places that has it.</summary>
    private (string GamePath, MtrlInfo Material)? TryReadVanillaMaterial(PortSubject subject, string referencedName, RaceGender race)
    {
        foreach (var path in subject.VanillaMaterialPaths(referencedName, race))
            if (TryReadMaterial(path) is { } found)
                return found;
        return null;
    }

    private (string GamePath, MtrlInfo Material)? TryReadMaterial(string path)
    {
        try
        {
            if (!_data.FileExists(path))
                return null;
            var raw = _data.GetFile(path)?.Data;
            return raw != null ? (path, MtrlReader.Read(raw)) : null;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "[Studio] Failed to read vanilla material {0}", path);
            return null;
        }
    }

    internal bool Exists(string path)
    {
        try { return _data.FileExists(path); }
        catch (Exception ex)
        {
            _log.Debug(ex, "[Studio] FileExists check failed for {0}", path);
            return false;
        }
    }

    /// <summary>Reads the raw, unmodified bytes of a game file, or null if it doesn't exist.</summary>
    // -- Metadata tables (EQP, EST) ------------------------------------------

    private EqpReader? _eqp;
    private bool _eqpLoaded;
    private readonly Dictionary<(string RaceCode, bool Accessory), EqdpReader?> _eqdp = new();
    private readonly Dictionary<(SubjectKind Kind, ushort Id, string RaceCode), RaceGender> _materialRaces = new();
    private readonly Dictionary<string, EstReader?> _est = new();

    /// <summary>The game's equipment parameters for a set id: what a piece hides or shows. 0 when unknown.</summary>
    public ulong VanillaEqp(ushort setId)
    {
        lock (_est)
        {
            if (!_eqpLoaded)
            {
                _eqp = EqpReader.Load(this);
                _eqpLoaded = true;
            }
        }
        return _eqp?.Entry(setId) ?? 0;
    }

    /// <summary>
    /// The race's own equipment deformer bits for a set id: which of its slots the game has a
    /// material and a model of its own for. 0 when the game has no entry, which is exactly when a
    /// port writing that race's files has to add one.
    /// </summary>
    public ushort VanillaEqdp(RaceGender race, bool accessory, ushort setId)
    {
        var key = (race.RaceCode, accessory);
        lock (_eqdp)
        {
            if (!_eqdp.TryGetValue(key, out var reader))
                _eqdp[key] = reader = EqdpReader.Load(this, race, accessory);
            return reader?.Entry(setId) ?? 0;
        }
    }

    /// <summary>
    /// The race a model's materials are actually looked up under — which is not always the race
    /// wearing them. The game swaps the race code in a material name for the one it shares that
    /// material under: for gear the wearer's own race when its Eqdp material bit is set, otherwise
    /// the base race of its gender; for a character feature the race its vanilla model's own
    /// material names point at (a Miqo'te hair's materials live under c0201). Writing a material
    /// anywhere else leaves it where the game never looks.
    /// </summary>
    internal RaceGender MaterialRaceFor(PortSubject subject, RaceGender modelRace)
    {
        if (subject is GearSubject gear)
            return MaterialNaming.GearMaterialRace(gear.Item.Slot, modelRace,
                VanillaEqdp(modelRace, SlotInfo.IsAccessory(gear.Item.Slot), gear.Item.ModelId));

        if (subject is not FeatureSubject feature)
            return modelRace;   // weapons: one race-shared set
        if (feature.Kind == SubjectKind.Body)
            return feature.Race;   // a body is the race's whose skin it is
        var key = (feature.Kind, feature.Id, modelRace.RaceCode);
        lock (_materialRaces)
        {
            if (_materialRaces.TryGetValue(key, out var cached))
                return cached;
        }

        var race = ProbeMaterialRace(feature, modelRace);
        lock (_materialRaces)
            _materialRaces[key] = race;
        return race;
    }

    /// <summary>
    /// Reads the sharing out of the game's own files: the race's model for this id names the race it
    /// takes its materials from, and where the game has no model for that id, the race's first
    /// feature of the kind does — the sharing follows the race, not the id. Falls back to the base
    /// race of the gender, which is what everything else falls back to.
    /// </summary>
    private RaceGender ProbeMaterialRace(FeatureSubject feature, RaceGender modelRace)
    {
        foreach (var id in new[] { feature.Id, (ushort)1 })
        {
            var probe = new FeatureSubject(feature.Kind, modelRace, id);
            foreach (var name in GetVanillaMaterialNames(probe, modelRace))
            {
                if (!FeatureNaming.TryReadRaceCode(feature.Kind, name, out var code))
                    continue;
                foreach (var rg in RaceInfo.AllRaces)
                {
                    if (rg.RaceCode == code)
                        return rg;
                }
            }
        }
        return RaceInfo.BaseFor(modelRace.Gender);
    }

    /// <summary>
    /// The races a port writes a copy of each material for: one per race its models resolve their
    /// materials to (see <see cref="MaterialRaceFor"/>), so every model finds the .mtrl the game
    /// will ask it for. With nothing set up, gear keeps the name it was given.
    /// </summary>
    internal IReadOnlyList<RaceGender?> MaterialRaces(PortSubject subject, IReadOnlyList<RaceModelEntry> models)
        => MaterialNaming.MaterialRaces(subject, models, race => MaterialRaceFor(subject, race));

    /// <summary>The skeleton the game ships for a hair id on a race, or null when that race has no entry for it.</summary>
    public ushort? VanillaHairSkeleton(RaceGender race, ushort hairId)
        => Est(EstReader.HairPath)?.Entry(race.RaceCode, hairId);

    /// <summary>The extra skeleton the game gives a race for a hair, face, hat ("Head") or top ("Body"), or null when it has no entry.</summary>
    public ushort? VanillaSkeleton(string estSlot, RaceGender race, ushort setId)
        => EstReader.PathOf(estSlot) is { } path ? Est(path)?.Entry(race.RaceCode, setId) : null;

    private EqpReader? _gmp;
    private bool _gmpLoaded;

    /// <summary>The game's visor entry for a head piece's set id; 0 when it has none.</summary>
    public ulong VanillaGmp(ushort setId)
    {
        lock (_est)
        {
            if (!_gmpLoaded)
            {
                _gmp = EqpReader.Load(this, GameMetaValues.GmpPath);   // laid out as the equipment parameters are
                _gmpLoaded = true;
            }
        }
        return _gmp?.Entry(setId) ?? 0;
    }

    /// <summary>A variant's own entry (from 1) in a variant table, as meta.json holds one; null when the table doesn't have it.</summary>
    public Newtonsoft.Json.Linq.JObject? VanillaImc(string imcPath, int part, int variant)
    {
        try
        {
            if (!_data.FileExists(imcPath) || _data.GetFile<ImcFile>(imcPath) is not { } imc || variant < 1 || variant > imc.Count)
                return null;
            var parts = imc.GetParts();
            if (part >= parts.Length)
                return null;
            var entry = parts[part].Variants[variant - 1];
            return new Newtonsoft.Json.Linq.JObject
            {
                ["MaterialId"] = (long)entry.MaterialId, ["DecalId"] = (long)entry.DecalId, ["VfxId"] = (long)entry.VfxId,
                ["MaterialAnimationId"] = (long)entry.MaterialAnimationId, ["AttributeMask"] = (long)entry.AttributeMask,
                ["SoundId"] = (long)(entry.SoundId >> 10),   // see GetImcOverridesForcingV1
            };
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "[Studio] Failed to read IMC file {0}", imcPath);
            return null;
        }
    }

    private EstReader? Est(string gamePath)
    {
        lock (_est)
        {
            if (!_est.TryGetValue(gamePath, out var reader))
                _est[gamePath] = reader = EstReader.Load(this, gamePath);
            return reader;
        }
    }

    /// <summary>Every hair id on a race that has a skeleton entry, with the skeleton it uses.</summary>
    public IReadOnlyList<(ushort HairId, ushort SkeletonId)> HairSkeletonEntries(RaceGender race)
        => Est(EstReader.HairPath)?.EntriesFor(race.RaceCode) ?? Array.Empty<(ushort, ushort)>();

    /// <summary>The vanilla hair on a race that uses this skeleton, so a port can borrow its bones.</summary>
    public ushort? HairUsingSkeleton(RaceGender race, ushort skeletonId)
        => Est(EstReader.HairPath)?.SetUsing(race.RaceCode, skeletonId);

    /// <summary>Whether a race actually has the hair skeleton an EST entry would point at.</summary>
    public bool HasHairSkeleton(RaceGender race, ushort skeletonId)
        => skeletonId != 0 && Exists($"chara/human/c{race.RaceCode}/skeleton/hair/h{skeletonId:D4}/skl_c{race.RaceCode}h{skeletonId:D4}.sklb");

    public byte[]? GetVanillaFileBytes(string gamePath)
    {
        try
        {
            return _data.GetFile(gamePath)?.Data;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Studio] Failed to read vanilla file {0}", gamePath);
            return null;
        }
    }

    /// <summary>
    /// Reads and parses the skeleton/bone metadata of the vanilla, unmodified model
    /// at a game path, or null if it doesn't exist or fails to parse. Reads raw bytes
    /// and parses them with <see cref="VanillaModelReader"/> rather than Lumina's own
    /// typed model reader, which throws on every retail model tested against the
    /// currently installed Dalamud/Lumina build — see VanillaModelReader's doc comment.
    /// </summary>
    public VanillaModelInfo? GetVanillaModel(string gamePath, out string? error)
    {
        error = null;
        try
        {
            var bytes = _data.GetFile(gamePath)?.Data;
            if (bytes == null)
            {
                error = "file not found";
                return null;
            }
            return VanillaModelReader.Read(bytes);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Studio] Failed to read vanilla model {0}", gamePath);
            error = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// Finds a vanilla material to use as a clone target for a new .mtrl: tries every
    /// letter suffix ("_a".."_z") at the v0001 material folder (which virtually always has
    /// at least a "_a" material). Returns null if nothing usable is found. Fallback for
    /// shader types with no bundled preset — see <see cref="MaterialPresetLibrary"/>.
    /// </summary>
    public (string GamePath, MtrlInfo Material)? FindVanillaMaterialTemplate(EquipSlot slot, ushort modelId)
    {
        for (int letter = 1; letter <= 26; letter++)
        {
            var name = MaterialNaming.DefaultName(slot, modelId, letter);
            var path = MaterialNaming.MaterialGamePath(slot, modelId, name);
            try
            {
                if (!_data.FileExists(path)) continue;

                var raw = _data.GetFile(path)?.Data;
                if (raw != null)
                    return (path, MtrlReader.Read(raw));
            }
            catch (Exception ex)
            {
                _log.Debug(ex, "[Studio] Failed to read candidate material template {0}", path);
            }
        }
        return null;
    }

    /// <summary>
    /// Reads the item's IMC file and builds one <see cref="ModImcOverride"/> per variant it
    /// has, each forcing that variant's MaterialId back to 1 while preserving every other
    /// field, so the mod's material shows regardless of which recolor/dye variant the
    /// equipped item instance actually uses. Returns null if the IMC file doesn't exist,
    /// the slot's part isn't present in it, or it fails to parse.
    /// </summary>
    public List<ModImcOverride>? GetImcOverridesForcingV1(EquipSlot slot, ushort modelId)
    {
        var path = MaterialNaming.ImcGamePath(slot, modelId);
        try
        {
            var imc = _data.GetFile<ImcFile>(path);
            if (imc == null) return null;

            int partIdx = SlotInfo.ImcPartIndex(slot);
            var parts = imc.GetParts();
            if (partIdx >= parts.Length || (imc.PartMask & (1 << partIdx)) == 0)
                return null;

            var part = parts[partIdx];
            var overrides = new List<ModImcOverride>(imc.Count);
            for (int v = 1; v <= imc.Count; v++)
            {
                var entry = part.Variants[v - 1];
                overrides.Add(new ModImcOverride
                {
                    Slot                = slot,
                    SetId               = modelId,
                    Variant             = (byte)v,
                    DecalId             = entry.DecalId,
                    VfxId               = entry.VfxId,
                    MaterialAnimationId = entry.MaterialAnimationId,
                    AttributeMask       = entry.AttributeMask,
                    // Lumina's ImcFile.ImageChangeData.SoundId returns the raw unshifted
                    // high bits (bug: missing ">> 10"); correct it here.
                    SoundId             = (byte)(entry.SoundId >> 10),
                });
            }
            return overrides;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "[Studio] Failed to read IMC file {0}", path);
            return null;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Internal helpers
    // ─────────────────────────────────────────────────────────────────────────

    private Dictionary<EquipSlot, List<GameItem>> GetItemCache()
    {
        var ready = _itemsBySlot;
        if (ready != null) return ready;

        // The cache can be warmed on a worker while the window asks for it; build once.
        lock (_cacheLock)
            return _itemsBySlot ?? BuildItemCache();
    }

    private Dictionary<EquipSlot, List<GameItem>> BuildItemCache()
    {
        var bySlot   = new Dictionary<EquipSlot, List<GameItem>>();
        var byRowId  = new Dictionary<uint, GameItem>();
        var weapons  = new List<WeaponModel>();

        try
        {
            var sheet = _data.GetExcelSheet<Item>();
            if (sheet == null) goto done;

            foreach (var row in sheet)
            {
                var name = row.Name.ToString();
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (row.ModelMain == 0) continue;

                var primaryId = (ushort)(row.ModelMain & 0xFFFF);
                if (primaryId == 0) continue;

                if (AddWeapon(row, name, weapons)) continue;
                if (!TryGetEquipSlot(row, out var slot, out var isAcc)) continue;

                var variant = (ushort)((row.ModelMain >> 16) & 0xFFFF);

                var item = new GameItem
                {
                    RowId       = row.RowId,
                    Name        = name,
                    ModelId     = primaryId,
                    Variant     = variant,
                    Slot        = slot,
                    IsAccessory = isAcc,
                    Icon        = row.Icon,
                };

                if (!bySlot.TryGetValue(slot, out var list))
                {
                    list = new List<GameItem>();
                    bySlot[slot] = list;
                }
                list.Add(item);
                byRowId[item.RowId] = item;
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Studio] Failed to build item cache");
        }

        done:
        foreach (var list in bySlot.Values)
            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        var bySet = new Dictionary<(bool, ushort), List<(string, EquipSlot)>>();
        foreach (var item in byRowId.Values.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            var key = (item.IsAccessory, item.ModelId);
            if (!bySet.TryGetValue(key, out var names))
                bySet[key] = names = new List<(string, EquipSlot)>();
            names.Add((item.Name, item.Slot));
        }

        weapons.Sort((a, b) =>
        {
            int c = string.Compare(a.Category, b.Category, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        _weapons      = weapons;
        _weaponsByKey = weapons.GroupBy(w => (w.RowId, w.OffHand)).ToDictionary(g => g.Key, g => g.First());
        _itemsByRowId = byRowId;
        _itemsBySet   = bySet;
        _cacheCount   = byRowId.Count;
        _itemsBySlot  = bySlot;   // published last: readers treat non-null as "fully built"
        _log.Information("[Studio] Item cache built: {0} equipment/accessory items, {1} weapon models", _cacheCount, weapons.Count);
        return bySlot;
    }

    // ── Animations ───────────────────────────────────────────────────────────

    private readonly object _animationLock = new();
    private System.Threading.Tasks.Task<(IReadOnlyList<AnimationTarget> Emotes, IReadOnlyList<AnimationTarget> Others)>? _animationScan;
    private Dictionary<uint, AnimationTarget>? _animationsByKey;
    private Func<string, string>? _papResolver;

    /// <summary>
    /// Emotes (with their start and end timelines) or every other action timeline, for the browser.
    /// Read from the sheets once, on a worker; null until that has finished.
    /// </summary>
    internal IReadOnlyList<AnimationTarget>? AnimationTargets(bool emotes)
    {
        var scan = StartAnimationScan();
        return scan.IsCompletedSuccessfully ? (emotes ? scan.Result.Emotes : scan.Result.Others) : null;
    }

    /// <summary>How far reading the emote list has got; asking starts it.</summary>
    internal AnimationScanState AnimationScanStatus
    {
        get
        {
            var scan = StartAnimationScan();
            return !scan.IsCompleted ? AnimationScanState.Pending
                 : scan.IsCompletedSuccessfully ? AnimationScanState.Ready
                 : AnimationScanState.Failed;
        }
    }

    /// <summary>The emote or timeline a saved key names, or null. Waits for the sheets to be read if they are not yet.</summary>
    internal AnimationTarget? GetAnimationTarget(uint key)
    {
        var scan = StartAnimationScan();
        try { scan.Wait(); }
        catch (AggregateException) { return null; }
        lock (_animationLock)
        {
            _animationsByKey ??= scan.Result.Emotes.Concat(scan.Result.Others).GroupBy(t => t.Key).ToDictionary(g => g.Key, g => g.First());
            return _animationsByKey.TryGetValue(key, out var target) ? target : null;
        }
    }

    /// <summary>The path the game loads for a requested body PAP path, through its PAP load table; identity when the table can't be read.</summary>
    internal Func<string, string> PapResolver()
    {
        lock (_animationLock)
        {
            if (_papResolver != null)
                return _papResolver;
            try
            {
                var bytes = _data.GetFile(InstantEdit.Services.Animations.PapLoadTable.GamePath)?.Data;
                var table = bytes != null ? new InstantEdit.Services.Animations.PapLoadTable(bytes) : null;
                _papResolver = table != null ? table.Resolve : p => p;
            }
            catch (Exception ex) when (ex is System.IO.InvalidDataException or System.IO.IOException)
            {
                _log.Warning(ex, "[Studio] Could not read the PAP load table; every race writes its own path");
                _papResolver = p => p;
            }
            return _papResolver;
        }
    }

    private System.Threading.Tasks.Task<(IReadOnlyList<AnimationTarget> Emotes, IReadOnlyList<AnimationTarget> Others)> StartAnimationScan()
    {
        lock (_animationLock)
            return _animationScan ??= System.Threading.Tasks.Task.Run(ReadAnimationTargets);
    }

    private (IReadOnlyList<AnimationTarget> Emotes, IReadOnlyList<AnimationTarget> Others) ReadAnimationTargets()
    {
        var timelines = new Dictionary<ushort, (string Key, byte LoadType)>();
        foreach (var row in _data.GetExcelSheet<ActionTimeline>())
            if (row.RowId is > 0 and <= ushort.MaxValue)
                timelines[(ushort)row.RowId] = (row.Key.ExtractText(), row.LoadType);

        AnimationTimelineRef? Ref(uint id)
            => id is > 0 and <= ushort.MaxValue && timelines.TryGetValue((ushort)id, out var t) && t.Key.Length > 0
                ? Animation.EmoteCatalog.Ref((ushort)id, t.Key, t.LoadType)
                : null;

        var emotes = new List<AnimationTarget>();
        var used = new HashSet<ushort>();
        foreach (var emote in _data.GetExcelSheet<Emote>())
        {
            var name = emote.Name.ExtractText();
            if (string.IsNullOrWhiteSpace(name))
                continue;

            // The emote's own timelines, then its mode's start and end (sitting, dozing), as AnimationCatalog groups them.
            var ids = emote.ActionTimeline.Select(t => t.RowId).ToList();
            if (emote.EmoteMode.RowId > 0 && emote.EmoteMode.IsValid)
            {
                var mode = emote.EmoteMode.Value;
                if (mode.StartEmote.RowId > 0 && mode.StartEmote.IsValid)
                    ids.InsertRange(0, mode.StartEmote.Value.ActionTimeline.Select(t => t.RowId));
                if (mode.EndEmote.RowId > 0 && mode.EndEmote.IsValid)
                    ids.AddRange(mode.EndEmote.Value.ActionTimeline.Select(t => t.RowId));
            }
            var refs = ids.Distinct().Select(Ref).OfType<AnimationTimelineRef>().GroupBy(r => r.Key).Select(g => g.First()).ToList();
            if (refs.Count == 0)
                continue;
            foreach (var r in refs) used.Add(r.Id);

            var command = emote.TextCommand.IsValid ? emote.TextCommand.Value.Command.ExtractText() : string.Empty;
            emotes.Add(new AnimationTarget(AnimationSubject.EmoteTag | emote.RowId, name, emote.Icon, command, refs));
        }

        var others = timelines.Where(t => !used.Contains(t.Key) && t.Value.Key.Length > 0)
            .Select(t => new AnimationTarget(AnimationSubject.TimelineTag | t.Key, t.Value.Key, 0, string.Empty,
                new[] { Animation.EmoteCatalog.Ref(t.Key, t.Value.Key, t.Value.LoadType) }))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        emotes.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        _log.Information("[Studio] Animation targets: {0} emotes, {1} other timelines", emotes.Count, others.Count);
        return (emotes, others);
    }

    // ── Items of an open mod (the mod reader's lookups) ──────────────────────

    private Dictionary<(EquipSlot Slot, ushort SetId), GameItem>? _gearBySet;
    private Dictionary<(ushort Id, ushort Body), WeaponModel>? _weaponsByModel;
    private Dictionary<string, AnimationTarget>? _animationsByTimeline;

    bool Project.IItemCatalog.Ready => IsItemCacheReady && AnimationScanStatus != AnimationScanState.Pending;

    GameItem? Project.IItemCatalog.Gear(EquipSlot slot, ushort setId)
    {
        if (!IsItemCacheReady)
            return null;
        Dictionary<(EquipSlot, ushort), GameItem> index;
        lock (_cacheLock)
        {
            if (_gearBySet == null)
            {
                _gearBySet = new();
                foreach (var item in _itemsByRowId!.Values.OrderBy(i => i.RowId))
                {
                    _gearBySet.TryAdd((item.Slot, item.ModelId), item);
                    // Rings fit either hand: a left ring's model is the same item.
                    if (item.Slot is EquipSlot.RingRight or EquipSlot.RingLeft)
                        _gearBySet.TryAdd((item.Slot == EquipSlot.RingRight ? EquipSlot.RingLeft : EquipSlot.RingRight, item.ModelId), item);
                }
            }
            index = _gearBySet;
        }
        return index.GetValueOrDefault((slot, setId));
    }

    WeaponModel? Project.IItemCatalog.Weapon(ushort id, ushort body)
    {
        if (!IsItemCacheReady)
            return null;
        Dictionary<(ushort, ushort), WeaponModel> index;
        lock (_cacheLock)
        {
            if (_weaponsByModel == null)
            {
                _weaponsByModel = new();
                foreach (var weapon in _weapons.OrderBy(w => w.OffHand).ThenBy(w => w.RowId))
                    _weaponsByModel.TryAdd((weapon.Id, weapon.Body), weapon);
            }
            index = _weaponsByModel;
        }
        return index.GetValueOrDefault((id, body));
    }

    AnimationTarget? Project.IItemCatalog.AnimationFor(string timelineKey)
    {
        var scan = StartAnimationScan();
        if (!scan.IsCompletedSuccessfully)
            return null;
        Dictionary<string, AnimationTarget> index;
        lock (_animationLock)
        {
            if (_animationsByTimeline == null)
            {
                _animationsByTimeline = new(StringComparer.Ordinal);
                foreach (var target in scan.Result.Emotes.Concat(scan.Result.Others).OrderBy(t => t.Key))
                    foreach (var timeline in target.Timelines)
                        _animationsByTimeline.TryAdd(timeline.Key, target);
            }
            index = _animationsByTimeline;
        }
        return index.GetValueOrDefault(timelineKey);
    }

    CreatureModel? Project.IItemCatalog.Creature(GameModelKind kind, ushort id, ushort body, EquipSlot? part)
    {
        if (kind is not (GameModelKind.Monster or GameModelKind.Demihuman))
            return null;
        ReadCreatures();
        return _creaturesByModel!.GetValueOrDefault((kind == GameModelKind.Demihuman, id, body, kind == GameModelKind.Demihuman ? part : null))?[0];
    }

    bool Project.IItemCatalog.Has(FeatureSubject feature) => GetNativeRaces(feature).Contains(feature.Race);

    PortSubject? Project.IItemCatalog.Subject(uint key) => PortSubject.FromKey(key, this);

    // ── Minions and mounts ───────────────────────────────────────────────────

    private readonly object _creatureLock = new();
    private IReadOnlyList<CreatureModel>? _minions;
    private IReadOnlyList<CreatureModel>  _mounts = Array.Empty<CreatureModel>();
    private Dictionary<uint, CreatureModel> _creaturesByKey = new();
    private Dictionary<(bool Demihuman, ushort Id, ushort Body, EquipSlot? Part), List<CreatureModel>>? _creaturesByModel;

    private static readonly EquipSlot[] DemihumanParts = { EquipSlot.Head, EquipSlot.Body, EquipSlot.Hands, EquipSlot.Legs, EquipSlot.Feet };

    /// <summary>Every minion or every mount, sorted by name; a demihuman mount once per part. Read from the sheets on first use.</summary>
    internal IReadOnlyList<CreatureModel> GetCreatures(CreatureKind kind)
    {
        ReadCreatures();
        return kind == CreatureKind.Minion ? _minions! : _mounts;
    }

    /// <summary>The other minions and mounts that show the same model (part), whose look a set-up changes too.</summary>
    internal IReadOnlyList<CreatureModel> CreaturesSharing(CreatureModel creature)
    {
        ReadCreatures();
        return _creaturesByModel!.TryGetValue((creature.Demihuman, creature.Id, creature.Body, creature.Part), out var all)
            ? all.Where(c => CreatureSubject.KeyOf(c) != CreatureSubject.KeyOf(creature)).ToList()
            : Array.Empty<CreatureModel>();
    }

    /// <summary>The minion or mount (part) a saved key names, or null.</summary>
    internal CreatureModel? GetCreature(uint key)
    {
        ReadCreatures();
        return _creaturesByKey.GetValueOrDefault(key);
    }

    private void ReadCreatures()
    {
        if (_minions != null)
            return;
        lock (_creatureLock)
        {
            if (_minions != null)
                return;
            var minions = new List<CreatureModel>();
            var mounts  = new List<CreatureModel>();
            var sets    = new Dictionary<string, ImcFile?>(StringComparer.Ordinal);
            try
            {
                foreach (var row in _data.GetExcelSheet<Companion>())
                    if (row.Model.RowId != 0 && row.Model.IsValid)
                        AddCreatures(CreatureKind.Minion, row.RowId, row.Singular.ExtractText(), row.Icon, row.Model.Value, minions, sets);
                foreach (var row in _data.GetExcelSheet<Mount>())
                    if (row.ModelChara.RowId != 0 && row.ModelChara.IsValid)
                        AddCreatures(CreatureKind.Mount, row.RowId, row.Singular.ExtractText(), row.Icon, row.ModelChara.Value, mounts, sets);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[Studio] Failed to read the minions and mounts");
            }

            minions.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            mounts.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            var all = minions.Concat(mounts).ToList();
            _creaturesByKey   = all.GroupBy(CreatureSubject.KeyOf).ToDictionary(g => g.Key, g => g.First());
            // Minions first, then mounts, lowest row first: the mod reader names a shared model after the first.
            _creaturesByModel = all.OrderBy(c => c.Kind).ThenBy(c => c.RowId)
                .GroupBy(c => (c.Demihuman, c.Id, c.Body, c.Part)).ToDictionary(g => g.Key, g => g.ToList());
            _mounts  = mounts;
            _minions = minions;   // published last: readers treat non-null as "fully read"
            _log.Information("[Studio] Creatures read: {0} minions, {1} mount models", minions.Count, mounts.Count);
        }
    }

    /// <summary>
    /// Adds a minion or mount with a monster model, or one entry per part a demihuman model has.
    /// Each remembers the material folder its own IMC variant reads.
    /// </summary>
    private void AddCreatures(CreatureKind kind, uint rowId, string sheetName, uint icon, ModelChara model, List<CreatureModel> into,
        Dictionary<string, ImcFile?> imcFiles)
    {
        var name = CreatureNaming.DisplayName(sheetName.Trim());
        if (name.Length == 0 || model.Type is not (2 or 3) || model.Model == 0)
            return;
        bool demihuman = model.Type == 2;
        var variant = (ushort)Math.Max((int)model.Variant, 1);
        var basic = new CreatureModel(kind, rowId, name, icon, demihuman, model.Model, model.Base, variant, null);
        IEnumerable<CreatureModel> entries = demihuman
            ? DemihumanParts.Select(part => basic with { Part = part }).Where(c => Exists(CreatureNaming.ModelGamePath(c)))
            : new[] { basic };
        foreach (var entry in entries)
            into.Add(entry with { MaterialSet = OwnMaterialSet(entry, imcFiles) });
    }

    /// <summary>The material id of the creature's IMC variant (its part's, for a demihuman), or 1 when the file can't be read.</summary>
    private byte OwnMaterialSet(CreatureModel creature, Dictionary<string, ImcFile?> imcFiles)
    {
        var path = CreatureNaming.ImcGamePath(creature);
        try
        {
            if (!imcFiles.TryGetValue(path, out var imc))
                imcFiles[path] = imc = Exists(path) ? _data.GetFile<ImcFile>(path) : null;
            int partIdx = creature.Part is { } part ? SlotInfo.ImcPartIndex(part) : 0;
            var parts = imc?.GetParts();
            if (imc == null || parts == null || partIdx >= parts.Length || creature.Variant > imc.Count)
                return 1;
            var id = parts[partIdx].Variants[creature.Variant - 1].MaterialId;
            return id == 0 ? (byte)1 : id;
        }
        catch (Exception)
        {
            return 1;
        }
    }

    /// <summary>
    /// The creature's IMC overrides, one per variant of its model (its part's, for a demihuman), each
    /// forcing the material back to v0001 and keeping every other field. Null when the IMC file
    /// can't be read, or when Penumbra takes no IMC entries for the model (<see cref="CreatureNaming.TakesImc"/>).
    /// </summary>
    internal List<ModImcOverride>? GetCreatureImcOverridesForcingV1(CreatureModel creature)
    {
        if (!CreatureNaming.TakesImc(creature))
            return null;
        var path = CreatureNaming.ImcGamePath(creature);
        try
        {
            var imc = _data.GetFile<ImcFile>(path);
            if (imc == null) return null;
            int partIdx = creature.Part is { } part ? SlotInfo.ImcPartIndex(part) : 0;
            var parts = imc.GetParts();
            if (partIdx >= parts.Length || creature.Demihuman && (imc.PartMask & (1 << partIdx)) == 0)
                return null;

            var variants = parts[partIdx].Variants;
            var overrides = new List<ModImcOverride>(imc.Count);
            for (int v = 1; v <= imc.Count; v++)
            {
                var entry = variants[v - 1];
                overrides.Add(new ModImcOverride
                {
                    Object              = creature.Demihuman ? ImcObject.Demihuman : ImcObject.Monster,
                    Slot                = creature.Part ?? default,
                    SetId               = creature.Id,
                    SecondaryId         = creature.Body,
                    Variant             = (byte)v,
                    DecalId             = entry.DecalId,
                    VfxId               = entry.VfxId,
                    MaterialAnimationId = entry.MaterialAnimationId,
                    AttributeMask       = entry.AttributeMask,
                    // Lumina's SoundId keeps the raw high bits; see GetImcOverridesForcingV1.
                    SoundId             = (byte)(entry.SoundId >> 10),
                });
            }
            return overrides;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "[Studio] Failed to read IMC file {0}", path);
            return null;
        }
    }

    // ── Weapons ──────────────────────────────────────────────────────────────

    private IReadOnlyList<WeaponModel> _weapons = Array.Empty<WeaponModel>();
    private Dictionary<(uint RowId, bool OffHand), WeaponModel> _weaponsByKey = new();

    /// <summary>Every weapon model, one per hand an item shows a model in, sorted by class then name. Built with the item cache.</summary>
    internal IReadOnlyList<WeaponModel> GetWeapons()
    {
        GetItemCache();
        return _weapons;
    }

    /// <summary>The weapon model of an item's main or off hand, or null.</summary>
    internal WeaponModel? GetWeapon(uint rowId, bool offHand)
    {
        GetItemCache();
        return _weaponsByKey.TryGetValue((rowId, offHand), out var weapon) ? weapon : null;
    }

    /// <summary>
    /// Adds a weapon item's models (main hand, and the off hand where it has a model of its own)
    /// and returns true; false for anything that is not a weapon. Shields and other off-hand-only
    /// items show their main model in the off hand.
    /// </summary>
    private static bool AddWeapon(Item row, string name, List<WeaponModel> weapons)
    {
        try
        {
            if (row.EquipSlotCategory.RowId == 0)
                return false;
            var category = row.EquipSlotCategory.Value;
            if (category.MainHand <= 0 && category.OffHand <= 0)
                return false;

            string label;
            try { label = row.ItemUICategory.RowId != 0 ? row.ItemUICategory.Value.Name.ToString() : string.Empty; }
            catch (Exception) { label = string.Empty; }

            static WeaponModel? Model(Item row, string name, string label, ulong model, bool offHand)
            {
                var id = (ushort)model;
                return id == 0 ? null : new WeaponModel(row.RowId, name, row.Icon, label, id, (ushort)(model >> 16), (ushort)(model >> 32), offHand);
            }

            if (Model(row, name, label, row.ModelMain, offHand: category.MainHand <= 0) is { } main)
                weapons.Add(main);
            if (category.MainHand > 0 && Model(row, name, label, row.ModelSub, offHand: true) is { } off)
                weapons.Add(off);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// The weapon's IMC overrides, one per variant, each forcing the variant's material back to the
    /// v0001 folder the build writes while keeping every other field (see <see cref="GetImcOverridesForcingV1"/>).
    /// Null when the IMC file can't be read. A dual-wield off hand reads its main hand's IMC
    /// (<see cref="WeaponNaming.ImcOwnerId"/>), so its overrides are that file's and change the main hand too.
    /// </summary>
    internal List<ModImcOverride>? GetWeaponImcOverridesForcingV1(WeaponModel weapon)
    {
        var owner = WeaponNaming.ImcOwnerId(weapon.Id);
        var path = WeaponNaming.ImcGamePath(owner, weapon.Body);
        try
        {
            var imc = _data.GetFile<ImcFile>(path);
            if (imc == null) return null;
            var parts = imc.GetParts();
            if (parts.Length == 0) return null;

            var part = parts[0];
            var overrides = new List<ModImcOverride>(imc.Count);
            for (int v = 1; v <= imc.Count; v++)
            {
                var entry = part.Variants[v - 1];
                overrides.Add(new ModImcOverride
                {
                    Object              = weapon.OffHand ? ImcObject.OffHand : ImcObject.MainHand,
                    SetId               = owner,
                    SecondaryId         = weapon.Body,
                    Variant             = (byte)v,
                    DecalId             = entry.DecalId,
                    VfxId               = entry.VfxId,
                    MaterialAnimationId = entry.MaterialAnimationId,
                    AttributeMask       = entry.AttributeMask,
                    // Lumina's SoundId keeps the raw high bits; see GetImcOverridesForcingV1.
                    SoundId             = (byte)(entry.SoundId >> 10),
                });
            }
            return overrides;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "[Studio] Failed to read IMC file {0}", path);
            return null;
        }
    }

    // ── Item names by model and variant (for mod checks) ─────────────────────

    private readonly object _variantLock = new();
    private volatile Dictionary<(GameModelKind, ushort, ushort, EquipSlot?, int), List<string>>? _itemsByVariant;

    /// <summary>
    /// The items that use a model in an IMC variant: gear by set, slot and variant (an item counts for
    /// every slot it covers; rings for both hands), weapons by model, body and variant. Built once,
    /// on first use, from whatever thread asks.
    /// </summary>
    public IReadOnlyList<string> Names(GameModelKind kind, ushort primaryId, ushort secondaryId, EquipSlot? slot, int variant)
    {
        var index = _itemsByVariant;
        if (index == null)
            lock (_variantLock)
                index = _itemsByVariant ??= BuildVariantIndex();
        var key = kind == GameModelKind.Weapon ? (kind, primaryId, secondaryId, (EquipSlot?)null, variant) : (kind, primaryId, (ushort)0, slot, variant);
        return index.TryGetValue(key, out var names) ? names : Array.Empty<string>();
    }

    private Dictionary<(GameModelKind, ushort, ushort, EquipSlot?, int), List<string>> BuildVariantIndex()
    {
        var index = new Dictionary<(GameModelKind, ushort, ushort, EquipSlot?, int), List<string>>();
        void Add((GameModelKind, ushort, ushort, EquipSlot?, int) key, string name)
        {
            if (!index.TryGetValue(key, out var list))
                index[key] = list = new List<string>();
            if (!list.Contains(name))
                list.Add(name);
        }
        void AddWeapon(ulong model, string name)
        {
            if (model != 0)
                Add((GameModelKind.Weapon, (ushort)model, (ushort)(model >> 16), null, (int)((model >> 32) & 0xFFFF)), name);
        }

        try
        {
            foreach (var row in _data.GetExcelSheet<Item>())
            {
                var name = row.Name.ToString();
                if (string.IsNullOrWhiteSpace(name) || row.EquipSlotCategory.RowId == 0)
                    continue;
                var category = row.EquipSlotCategory.Value;
                if (category.MainHand > 0 || category.OffHand > 0)
                {
                    AddWeapon(row.ModelMain, name);
                    AddWeapon(row.ModelSub, name);
                    continue;
                }
                var set = (ushort)row.ModelMain;
                var variant = (int)((row.ModelMain >> 16) & 0xFFFF);
                if (set == 0)
                    continue;
                foreach (var slot in SlotsOf(category))
                    Add((SlotInfo.IsAccessory(slot) ? GameModelKind.Accessory : GameModelKind.Equipment, set, 0, slot, variant), name);
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Studio] Failed to index items by variant");
        }
        return index;
    }

    private static IEnumerable<EquipSlot> SlotsOf(EquipSlotCategory category)
    {
        if (category.Head > 0) yield return EquipSlot.Head;
        if (category.Body > 0) yield return EquipSlot.Body;
        if (category.Gloves > 0) yield return EquipSlot.Hands;
        if (category.Legs > 0) yield return EquipSlot.Legs;
        if (category.Feet > 0) yield return EquipSlot.Feet;
        if (category.Ears > 0) yield return EquipSlot.Earring;
        if (category.Neck > 0) yield return EquipSlot.Neck;
        if (category.Wrists > 0) yield return EquipSlot.Wrists;
        // Rings fit either hand.
        if (category.FingerR > 0 || category.FingerL > 0)
        {
            yield return EquipSlot.RingRight;
            yield return EquipSlot.RingLeft;
        }
    }

    /// <summary>
    /// Inspects the item's <c>EquipSlotCategory</c> sub-row to determine which
    /// equipment slot it occupies. Returns false for weapons, offhands and anything
    /// outside the ten slots we support.
    /// </summary>
    private static bool TryGetEquipSlot(Item row, out EquipSlot slot, out bool isAcc)
    {
        slot  = EquipSlot.Body;
        isAcc = false;

        try
        {
            var catRowId = row.EquipSlotCategory.RowId;
            if (catRowId == 0) return false;

            var cat = row.EquipSlotCategory.Value;

            // 1 means the item sits in the slot, -1 that it only blocks it (a hooded coat blocks the
            // head), so only positive values count, as in SlotsOf.

            // Equipment (prefix 'e')
            if (cat.Head   > 0) { slot = EquipSlot.Head;      return true; }
            if (cat.Body   > 0) { slot = EquipSlot.Body;      return true; }
            if (cat.Gloves > 0) { slot = EquipSlot.Hands;     return true; }
            if (cat.Legs   > 0) { slot = EquipSlot.Legs;      return true; }
            if (cat.Feet   > 0) { slot = EquipSlot.Feet;      return true; }

            // Accessories (prefix 'a')
            if (cat.Ears     > 0) { slot = EquipSlot.Earring;   isAcc = true; return true; }
            if (cat.Neck     > 0) { slot = EquipSlot.Neck;      isAcc = true; return true; }
            if (cat.Wrists   > 0) { slot = EquipSlot.Wrists;    isAcc = true; return true; }
            if (cat.FingerR  > 0) { slot = EquipSlot.RingRight; isAcc = true; return true; }
            if (cat.FingerL  > 0) { slot = EquipSlot.RingLeft;  isAcc = true; return true; }
        }
        catch
        {
            // Sub-row might not resolve for some items — skip silently
        }

        return false;
    }
}
