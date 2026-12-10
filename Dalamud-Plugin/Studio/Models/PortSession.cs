using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Sims;
using InstantEdit.Studio.Services.Stash;

namespace InstantEdit.Studio.Models;

/// <summary>A short-lived message for the status bar — the answer to an action the user just took.</summary>
internal sealed record StatusMessage(string Text, Severity Severity, DateTime At);

/// <summary>
/// What the editors both modes share (texture slots) need from the session they edit for: Build
/// mode's modpack (<see cref="PortSession"/>), or a mod open in Edit mode (<see cref="ModSession"/>).
/// </summary>
internal interface ISetUpSession
{
    /// <summary>Records that a set-up was edited in place.</summary>
    void MarkDirty();

    void Notify(string text, Severity severity);
}

/// <summary>
/// Build mode's modpack: every item in it with its race models and materials, plus which node of
/// the tree is selected. Panels read and edit this directly and call <see cref="MarkDirty"/>; the
/// session batches the writes into <see cref="Configuration"/>, so typing into a field does not
/// serialise the whole plugin config on every keystroke. A build turns the pack into a mod (see
/// <see cref="BuildController"/>); the mod knows nothing of the pack afterwards.
///
/// Items stay keyed by <see cref="PortSubject.Key"/> in <c>Configuration.*ByItem</c> (the gear
/// item row id, as always), so saved set-ups load unchanged. Mesh slots are no longer a layer of
/// their own — each material is one slot — and set-ups saved with shared or renamed slots are
/// folded into plain materials on load (see <see cref="MeshSlotFolding"/>).
/// </summary>
internal sealed partial class PortSession : ISetUpSession, IItemShelf
{
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan StatusLifetime = TimeSpan.FromSeconds(10);

    private readonly StudioHost _host;
    private readonly IPackStore _store;
    private readonly DraftStore? _draft;
    private readonly ModStore? _mod;
    private readonly Stopwatch _sinceDirty = new();
    private bool _dirty;

    public PortSession(StudioHost host, DraftStore draft)
    {
        _host  = host;
        _store = draft;
        _draft = draft;
        ActiveStage    = (StageId)Math.Clamp(draft.LastStage, 0, (int)StageId.Build);
        ModName        = draft.ModName;
        ModDescription = draft.ModDescription;
    }

    /// <summary>An open mod's items, read from its files; edits are saved into the mod.</summary>
    public PortSession(StudioHost host, ModStore mod)
    {
        _host  = host;
        _store = mod;
        _mod   = mod;
        ActiveStage    = StageId.Details;
        ModName        = mod.ModName;
        ModDescription = mod.ModDescription;
    }

    /// <summary>The draft modpack this session edits; an open mod has none.</summary>
    private DraftStore Draft => _draft ?? throw new InvalidOperationException("An open mod has no modpack.");

    /// <summary>Whether this session shows an open mod rather than the draft modpack.</summary>
    public bool ForMod => _mod != null;

    // ── Document ─────────────────────────────────────────────────────────────

    /// <summary>Every item in the modpack, in <c>Configuration.ModpackItems</c> order. Empty until <see cref="EnsureLoaded"/>.</summary>
    public List<PortItem> Items { get; } = new();

    /// <summary>False until the game's item list is ready and every modpack item has been read.</summary>
    public bool Loaded { get; private set; }

    public string ModName        { get; set; } = string.Empty;
    public string ModDescription { get; set; } = string.Empty;

    /// <summary>Bumped on every edit; the validator re-runs when it changes.</summary>
    public int Revision { get; private set; }

    /// <summary>Latest validation result, set by the main window's validation tick.</summary>
    public IReadOnlyList<PortIssue> Issues { get; set; } = Array.Empty<PortIssue>();

    // ── Focus ────────────────────────────────────────────────────────────────

    public StageId ActiveStage { get; private set; }

    /// <summary>The tree node the inspector shows.</summary>
    public Target? Selection { get; set; }

    private Target? _reveal;

    public StatusMessage? Status { get; private set; }

    // ─────────────────────────────────────────────────────────────────────────
    // Loading
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads every modpack item once the game's item list is available (gear subjects are
    /// resolved from it). Cheap after the first successful call. Returns whether items are loaded.
    /// </summary>
    public bool EnsureLoaded()
    {
        if (_mod != null) return FollowMod(_mod);
        if (Loaded) return true;
        if (!_host.GameData.IsItemCacheReady) return false;

        var draft = Draft;
        // Animation items resolve from the emote list, read on a worker: wait for it here rather
        // than blocking the frame inside FromKey.
        var animations = _host.GameData.AnimationScanStatus;
        if (!ModpackLoading.CanResolve(draft.Keys, animations))
            return false;

        // Links saved per material slot of the file: every mesh takes what its slot had.
        draft.MigrateLinks(ReadMeshSlots);

        var folded = new List<string>();
        bool pruned = false;
        int unreadable = 0;

        foreach (var key in draft.Keys.ToList())
        {
            var subject = PortSubject.FromKey(key, _host.GameData);
            if (subject == null)
            {
                if (!ModpackLoading.IsGone(key, animations))
                {
                    unreadable++;   // stays saved; it comes back once the emote list can be read
                    continue;
                }
                draft.Keys.Remove(key);
                pruned = true;
                continue;
            }
            var item = LoadItem(subject, out var unused);
            Items.Add(item);
            if (unused.Count > 0)
                folded.Add($"{subject.DisplayName}: {string.Join(", ", unused)}");
        }

        Loaded = true;
        if (pruned) draft.SaveSettings();
        SyncVariantGroups();   // set-ups from before groups were the user's get one per slot of variants

        // Restore the last selection, if it is still in the pack.
        var last = draft.LastItem;
        if (FindItem(last) != null)
            Selection = new Target(TargetKind.Item, last);

        if (folded.Count > 0)
        {
            MarkDirty();   // saves the folded form
            Notify("Mesh slots now map directly to materials. Unused materials were kept and will still be written: " +
                   string.Join("; ", folded), Severity.Warning);
        }
        if (unreadable > 0)
            Notify($"Could not read the emote list, so {unreadable} animation item(s) were skipped. They will return next time the plugin loads.", Severity.Warning);
        Revision++;
        return true;
    }

    /// <summary>
    /// An open mod's session takes its items from each new read of the mod (called every frame), but
    /// keeps its own copy of an item while the hold says so (see <see cref="ModStore.Merge"/>). The
    /// selection stays while its item is still there. Returns whether the mod has been read.
    /// </summary>
    private bool FollowMod(ModStore mod)
    {
        if (!mod.Refresh())
            return Loaded;

        var merged = mod.Merge(Items);
        Items.Clear();
        Items.AddRange(merged);
        // A name or description typed here and not saved yet stays.
        if (!_dirty)
        {
            ModName        = mod.ModName;
            ModDescription = mod.ModDescription;
        }
        RefreshVariantFiles();
        if (Selection is { } selected && FindItem(selected.Item) == null)
            Selection = null;
        Loaded = true;
        Revision++;
        return true;
    }

    /// <summary>The material slot each mesh of a local .mdl uses, or null when it cannot be read.</summary>
    /// <summary>Converts the per-slot links of files that couldn't be read before (see <see cref="ModelMaterialLinks.ConvertPending"/>). True when any changed.</summary>
    private static bool ConvertPendingLinks(IEnumerable<RaceModelEntry> models)
    {
        bool changed = false;
        foreach (var model in models)
            changed |= ModelMaterialLinks.ConvertPending(model, ReadMeshSlots);
        return changed;
    }

    private static IReadOnlyList<int>? ReadMeshSlots(string path)
    {
        try
        {
            return File.Exists(path) ? ModelMaterialRewriter.ReadMeshMaterialSlots(File.ReadAllBytes(path)) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private PortItem LoadItem(PortSubject subject, out List<string> unused)
    {
        var item = Draft.Restore(subject, out unused);
        if (subject is AnimationSubject)
            return item;

        EnsureFixedModel(item);
        SortModels(item);
        return item;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Items
    // ─────────────────────────────────────────────────────────────────────────

    public PortItem? FindItem(uint key) => key == 0 ? null : Items.Find(i => i.Key == key);

    /// <summary>Whether <paramref name="key"/> is one of the items in the current modpack.</summary>
    public bool IsInModpack(uint key) => _draft?.Keys.Contains(key) ?? FindItem(key) != null;

    /// <summary>Whether a set-up is saved for <paramref name="key"/>, in the modpack or kept from before it was removed.</summary>
    public bool HasWork(uint key) => FindItem(key) is { } item ? item.HasWork : _draft?.HasSavedWork(key) ?? false;

    /// <summary>
    /// Adds a subject to the modpack (loading any set-up saved for it earlier), or finds it if it
    /// is already there, and selects and reveals its node.
    /// </summary>
    public PortItem AddItem(PortSubject subject)
    {
        EnsureLoaded();
        var item = FindItem(subject.Key);
        if (item == null)
        {
            bool fresh = !Draft.HasSavedSetup(subject.Key);
            item = LoadItem(subject, out var unused);
            if (fresh)
                ShowEverything(item);
            Items.Add(item);
            Draft.Add(subject.Key);
            MarkDirty();
            if (unused.Count > 0)
                Notify($"Kept {string.Join(", ", unused)} as separate materials because mesh slots now map directly to materials.", Severity.Warning);
        }

        Focus(new Target(TargetKind.Item, subject.Key));
        return item;
    }

    /// <summary>
    /// A new gear item starts with EQP flags that hide nothing (see <see cref="EqpInfo.ShowAll"/>), marked as the default:
    /// an item with no set-up doesn't write it (<see cref="ItemMeta.EqpToBuild"/>).
    /// </summary>
    private void ShowEverything(PortItem item)
    {
        if (item.Subject is not GearSubject gear || !EqpInfo.HasEntry(gear.Item.Slot))
            return;
        ulong vanilla = _host.GameData.VanillaEqp(gear.Item.ModelId);
        if (vanilla == 0)
            return;   // the table couldn't be read or has no row: leave it to the user
        ulong all = EqpInfo.ShowAll(gear.Item.Slot, vanilla);
        item.Meta.EqpEntry     = all == vanilla ? null : all;
        item.Meta.EqpIsDefault = item.Meta.EqpEntry != null;
    }

    // The game's item browser adds to the modpack.
    string IItemShelf.ShelfName      => "modpack";
    int    IItemShelf.ShelfCount     => Items.Count;
    uint   IItemShelf.ShelfSelection => CurrentItem?.Key ?? 0;
    bool   IItemShelf.OnShelf(uint key) => IsInModpack(key);
    void   IItemShelf.AddToShelf(PortSubject subject) => AddItem(subject);

    /// <summary>Removes an item from the modpack. Its saved models/materials are kept, so adding it back restores them.</summary>
    /// <param name="tell">False when the caller says what happened (an open mod's item was removed from the mod).</param>
    public void RemoveItem(uint key, bool tell = true)
    {
        var item = FindItem(key);
        if (item == null) return;

        Flush();   // keep its latest edits
        Items.Remove(item);
        Draft.Remove(key);

        if (Selection is { } sel && sel.Item == key)
            Selection = null;
        Revision++;
        if (tell)
            Notify($"Removed {item.Subject.DisplayName} from the modpack. Its setup will be restored if you add it again.", Severity.Info);
    }

    /// <summary>
    /// Starts a new mod: every item is removed and its saved models and materials are deleted, so
    /// adding one again starts from scratch, and the name, description and id go too — the next
    /// build makes a mod of its own, and the one built before stays in Penumbra as it is.
    /// </summary>
    public void ResetModpack()
    {
        var draft = Draft;
        int count = Items.Count;
        var keys = Items.Select(i => i.Key).ToList();
        Items.Clear();
        _variantFiles.Clear();
        ModName        = string.Empty;
        ModDescription = string.Empty;
        Selection = null;
        _reveal = null;
        _dirty = false;
        PendingDyeableFit = null;
        DyeableBuild.Clear();
        draft.Reset(keys);   // also forgets the last build's report: the new modpack has not been built
        Revision++;
        Notify($"Started a new mod. {count} item(s) removed from the modpack.", Severity.Info);
    }

    /// <summary>
    /// A single-race feature always has exactly one model entry, for its own race; the tree
    /// shows it as a fixed row instead of offering races to add.
    /// </summary>
    private static void EnsureFixedModel(PortItem item)
    {
        // A weapon has one model for everyone: always exactly one row, kept under a placeholder race.
        if (!item.Subject.HasRaces)
        {
            var only = GameDataService.WeaponRace;
            var keep = item.Models.FirstOrDefault() ?? new RaceModelEntry();
            keep.Race = only.Race;
            keep.Gender = only.Gender;
            item.Models.Clear();
            item.Models.Add(keep);
            return;
        }

        if (item.Subject.BaseRace is not { } race)
            return;   // gear belongs to no race: every model is added by hand

        // A character feature was picked for one race in the browser, so that race always has a
        // model row. Hair may add more races on top; the others belong to their race alone.
        if (!item.Subject.MultiRace)
            item.Models.RemoveAll(m => m.RaceGender != race);
        if (!item.Models.Any(m => m.RaceGender == race))
            item.Models.Insert(0, new RaceModelEntry { Race = race.Race, Gender = race.Gender });
    }

    /// <summary>
    /// The races a model may still be added for: gear can claim any race (with an Eqdp override),
    /// while a feature is limited to races the game actually has this id for - the others could
    /// never equip it.
    /// </summary>
    public List<RaceGender> AddableRaces(PortItem item)
    {
        if (!item.Subject.MultiRace)
            return new List<RaceGender>();

        var configured = item.Models.Select(m => m.RaceGender).ToHashSet();
        IEnumerable<RaceGender> candidates = item.Subject is GearSubject
            ? RaceInfo.AllRaces
            : _host.GameData.GetNativeRaces(item.Subject);
        return candidates.Where(rg => !configured.Contains(rg))
            .OrderBy(rg => rg.RaceCode, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The skeleton this hair uses on a race: the entry the user set, else the one the game ships
    /// for this id. Null when neither exists (the hair has no extra bones).
    /// </summary>
    public ushort? EffectiveHairSkeleton(PortItem item, RaceGender race)
        => EffectiveHairSkeleton(item, race, _host.GameData);

    /// <summary>
    /// The skeleton this race's hair loads: what the user set, else the game's own entry for that
    /// race, else the entry of the race the port was opened for — a race the game has no entry for
    /// still needs one, and the port's own skeleton is the one its model fits. Null when there is
    /// nothing sensible to write, which is when the fallback skeleton does not exist for the race.
    /// </summary>
    public static ushort? EffectiveHairSkeleton(PortItem item, RaceGender race, GameDataService gameData)
    {
        if (item.Subject is not FeatureSubject { Kind: SubjectKind.Hair } hair)
            return null;

        if (item.Meta.EstByRace.TryGetValue(race.RaceCode, out var set))
            return set == 0 ? null : set;

        if (gameData.VanillaHairSkeleton(race, hair.Id) is { } vanilla and not 0)
            return vanilla;

        if (race != hair.Race
            && gameData.VanillaHairSkeleton(hair.Race, hair.Id) is { } baseline and not 0
            && gameData.HasHairSkeleton(race, baseline))
            return baseline;

        return null;
    }

    /// <summary>
    /// Which vanilla model a generated dummy takes its skeleton from. Normally the port's own id,
    /// but a hair pointed at another skeleton borrows the bones of the vanilla hair that uses it,
    /// so the generated model already fits the skeleton the mod asks the game to load.
    /// </summary>
    public (string GamePath, ushort? FromHairId) DummyBase(PortItem item, RaceGender race)
    {
        var own = item.Subject.ModelGamePath(race);
        if (item.Subject is not FeatureSubject { Kind: SubjectKind.Hair } hair)
            return (own, null);

        if (EffectiveHairSkeleton(item, race) is not { } skeleton)
            return (own, null);

        var source = _host.GameData.HairUsingSkeleton(race, skeleton);
        if (source == null || source == hair.Id)
            return (own, null);

        var path = FeatureNaming.ModelGamePath(SubjectKind.Hair, race.RaceCode, source.Value);
        return _host.GameData.Exists(path) ? (path, source) : (own, null);
    }

    /// <summary>Switches a race's own vanilla model of this gear on or off (see <see cref="VanillaModels"/>).</summary>
    public void SetVanillaModel(PortItem item, RaceGender race, bool on)
    {
        if (on) item.Meta.VanillaModelsOff.Remove(race.RaceCode);
        else    item.Meta.VanillaModelsOff.Add(race.RaceCode);
        MarkDirty();
    }

    /// <summary>The race a feature port was opened for, which cannot be removed: it is what the port replaces.</summary>
    public static bool IsBaseRace(PortItem item, RaceGender race) => item.Subject.BaseRace == race;

    /// <summary>
    /// Replaces an item's materials with the vanilla model's own — their names, shaders and
    /// texture roles — so the port's model and materials line up with what the game expects.
    /// </summary>
    public void MatchVanillaMaterials(PortItem item)
    {
        var subject = item.Subject;
        var race = _host.GameData.ReferenceRace(subject);
        var layout = race != null ? _host.GameData.ReadVanillaMaterialLayout(subject, race.Value) : null;
        if (layout == null || layout.Count == 0)
        {
            Notify($"No vanilla model found for {subject.DisplayName}.", Severity.Warning);
            return;
        }

        foreach (var material in layout)
            ApplyTextureDefaults(material);
        item.Materials.Clear();
        item.Materials.AddRange(layout);
        ModelMaterialLinks.Remap(item.Models, ModelMaterialLinks.Reset);
        Focus(new Target(TargetKind.Material, item.Key, 0));
        MarkDirty();
        Notify($"Matched {layout.Count} vanilla material(s): {string.Join(", ", layout.Select(m => m.Name))}.", Severity.Info);
    }

    // ── Materials fitted to a model ──────────────────────────────────────────

    private readonly MaterialFitJobs _fits = new();

    /// <summary>
    /// Sets <paramref name="item"/>'s materials up from the model at <paramref name="modelPath"/>: one for each
    /// material it names, with textures from the stash (see <see cref="MaterialFit"/>). The work runs off the
    /// render thread, and <see cref="ApplyFinishedFit"/> puts the materials in once it is done, while the item
    /// still has the materials it has now and still builds from that model. Asked again for the same item, the
    /// earlier fit is dropped.
    /// </summary>
    /// <param name="otherPreset">The preset + Material suggests for a subject other than gear or a weapon, or null.</param>
    /// <param name="onlyFromStash">Fit only a model of a stash folder (a model dropped or picked); any other keeps its own material paths, and nothing is said.</param>
    /// <param name="alsoOpened">Folders of loose files read as if opened in the stash, for this fit only (XIV Bridge's build tool).</param>
    public void FitMaterialsToModel(PortItem item, string modelPath, MaterialPreset? otherPreset, bool onlyFromStash = false,
        IReadOnlyList<string>? alsoOpened = null)
    {
        if (item.Animation != null)
            return;
        var request = new MaterialFitRequest(item.Key, modelPath, item.Materials.ToArray(), item.Subject, NamingRace(item), otherPreset, onlyFromStash);
        var cfg = _host.Configuration;
        var saved = cfg.LastSimsOutputDir;
        var opened = cfg.StashOpenedFolders.Concat(alsoOpened ?? []).ToList();
        var merged = cfg.StashMergedFolders.Select(g => g.ToList()).ToList();
        var host = _host;
        _fits.Start(request, cancel =>
        {
            // The cache folder is made sure of on disk, so it is looked up here rather than on the render thread.
            var cache = Services.Backups.BackupFolder.TryResolve(() => host.CacheRoot, out _);
            var roots = PackageImportPaths.StashRoots(saved, cache, Path.GetTempPath());
            return MaterialFitJobs.Run(request, roots, StashFolders.Opened(opened), cancel, StashFolders.Merged(merged),
                (ex, message) => StudioServices.Log.Warning(ex, "{0}", message));
        });
        // Whether a dropped model is from the stash is only known once the fit has looked, so only Fit to model says it started.
        if (!onlyFromStash)
            Notify(MaterialFitJobs.Starting(modelPath), Severity.Info);
    }

    /// <summary>
    /// The part masks the stash has for a dyeable material, found as Fit to model finds them (see
    /// <see cref="MaterialFitJobs.PartMasksFor"/>), off the render thread, in the stash folders the fit reads.
    /// </summary>
    public Task<IReadOnlyList<string>> FindPartMasks(DyeableBuildSource source)
    {
        var cfg = _host.Configuration;
        var saved = cfg.LastSimsOutputDir;
        var opened = cfg.StashOpenedFolders.ToList();
        var merged = cfg.StashMergedFolders.Select(g => g.ToList()).ToList();
        var host = _host;
        return Task.Run(() =>
        {
            var cache = Services.Backups.BackupFolder.TryResolve(() => host.CacheRoot, out _);
            var roots = PackageImportPaths.StashRoots(saved, cache, Path.GetTempPath());
            return MaterialFitJobs.PartMasksFor(source, roots, StashFolders.Opened(opened), CancellationToken.None, StashFolders.Merged(merged));
        });
    }

    /// <summary>Whether a material of an item of the pack has this very slot (not an equal one).</summary>
    public bool HoldsSlot(TextureSlot slot)
        => Items.Any(item => item.Materials.Any(mat => mat.Textures.Any(tex => ReferenceEquals(tex, slot))));

    /// <summary>
    /// A finished fit with materials that could be made dyeable from their diffuse, held until the user picks which
    /// (<see cref="ConfirmDyeableFit"/>, <see cref="KeepDiffuses"/>, <see cref="CancelDyeableFit"/>). While it waits,
    /// no other finished fit is taken.
    /// </summary>
    public PendingFit? PendingDyeableFit { get; private set; }

    /// <summary>Whether a fit for the item is still being worked out (it may end without a change, see <see cref="ApplyFinishedFit"/>).</summary>
    public bool FitRunning(uint item) => _fits.IsRunning(item);

    /// <summary>Whether any fit is still being worked out.</summary>
    public bool AnyFitRunning => _fits.Count > 0;

    /// <summary>
    /// Called once per frame from the Build draw: puts in the materials of a fit that has finished, if its item still
    /// wants them. A fit with candidates to make dyeable waits in <see cref="PendingDyeableFit"/> for the user.
    /// </summary>
    public void ApplyFinishedFit()
    {
        // A waiting fit whose item changed meanwhile goes: its popup closes without a change.
        if (PendingDyeableFit is { } waiting && DyeableFit.Stale(waiting, FindItem(waiting.Done.Request.Item)))
            PendingDyeableFit = null;
        if (!DyeableFit.TakeNextFit(_fits, PendingDyeableFit, out var done))
            return;
        var request = done.Request;
        if (done.Error != null)
            StudioServices.Log.Warning(done.Error, "[Studio] Could not fit materials to {0}", request.ModelPath);
        var item = FindItem(request.Item);
        if (!MaterialFitJobs.StillWanted(request, item))
            return;

        var file = Path.GetFileName(request.ModelPath);
        if (done.Outcome is not { } outcome)
        {
            if (done.Error != null)
                Notify($"Could not set up materials from {file}.", Severity.Warning);
            return;
        }
        if (outcome.NotInStash)
            return;   // dropped from outside the stash: the model keeps its own material paths
        if (MaterialFitJobs.Problem(outcome, request.ModelPath, ModelStamp.Of(request.ModelPath)) is { } problem)
        {
            Notify(problem, Severity.Warning);
            return;
        }

        var fit = outcome.Fit!;
        if (fit.Candidates.Count > 0)
        {
            // Nothing is made dyeable without the user's say: the popup shows these choices.
            PendingDyeableFit = new PendingFit(done, request.OnlyFromStash, DyeableFit.Defaults(fit.Candidates).ToList());
            return;
        }
        PutFit(item, request, fit, 0);
    }

    /// <summary>Puts in the pending fit with the choices the user made, while its item still wants it.</summary>
    public void ConfirmDyeableFit()
    {
        if (TakePending() is not { } taken)
            return;
        var fit = taken.Pending.Done.Outcome!.Fit!;
        PutFit(taken.Item, taken.Pending.Done.Request, fit, DyeableFit.Apply(fit, taken.Pending.Choices));
    }

    /// <summary>Puts in the pending fit as it was found, none made dyeable, while its item still wants it.</summary>
    public void KeepDiffuses()
    {
        if (TakePending() is { } taken)
            PutFit(taken.Item, taken.Pending.Done.Request, taken.Pending.Done.Outcome!.Fit!, 0);
    }

    /// <summary>Drops the pending fit: the item keeps what it has.</summary>
    public void CancelDyeableFit() => PendingDyeableFit = null;

    /// <summary>
    /// The pending fit, taken out, and its item while it still wants the fit; null when there is none or it is stale, and
    /// with a warning when its model was written again while the popup was open.
    /// </summary>
    private (PendingFit Pending, PortItem Item)? TakePending()
    {
        var pending = PendingDyeableFit;
        PendingDyeableFit = null;
        if (pending?.Done.Outcome is not { Fit: not null } outcome)
            return null;
        var request = pending.Done.Request;
        var item = FindItem(request.Item);
        if (!MaterialFitJobs.StillWanted(request, item))
            return null;
        if (MaterialFitJobs.Problem(outcome, request.ModelPath, ModelStamp.Of(request.ModelPath)) is { } problem)
        {
            Notify(problem, Severity.Warning);
            return null;
        }
        return (pending, item);
    }

    private void PutFit(PortItem item, MaterialFitRequest request, MaterialFitResult fit, int dyeable)
    {
        foreach (var material in fit.Materials)
            ApplyFitDefaults(material);
        item.Materials.Clear();
        item.Materials.AddRange(fit.Materials);
        ModelMaterialLinks.Remap(item.Models, ModelMaterialLinks.Reset);
        if (MaterialFitJobs.TakesSelection(request, Selection))
            Focus(new Target(TargetKind.Material, item.Key, 0));
        MarkDirty();
        Notify(MaterialFitJobs.Message(fit, request.ModelPath, dyeable), Severity.Info);
    }

    private void ApplyFitDefaults(MaterialSetup material)
        => FitDefaults(material, _host.Configuration.HairBaseMask, _host.Configuration.HairBaseNormal);

    /// <summary>
    /// What a fitted material starts with (see <see cref="TextureDefaults"/>). A hair's made mask and normal
    /// take the base mask and base normal picked in Settings as their bases; one with no diffuse takes them as its
    /// files (the normal with its alpha map added, unless the base is a game .tex), and keeps its placeholders without
    /// them. A placeholder keeps an alpha map picked for it but doesn't use it. A base moved or deleted since it was
    /// picked is left out.
    /// </summary>
    internal static void FitDefaults(MaterialSetup material, string hairBaseMask = "", string hairBaseNormal = "")
    {
        if (material.ShaderType == ShaderType.Hair && File.Exists(hairBaseNormal)
            && material.Textures.FirstOrDefault(t => t.Type == TextureType.Normal) is { UseVariants: false, IsShared: false } normal)
        {
            if (normal.UseDiffuseNormal && string.IsNullOrWhiteSpace(normal.NormalSourcePath))
                normal.NormalSourcePath = hairBaseNormal;
            else if (normal.UseWhiteDummy && string.IsNullOrWhiteSpace(normal.SourcePath))
            {
                normal.UseWhiteDummy   = false;
                normal.SourcePath      = hairBaseNormal;
                normal.UseAlphaOverlay = !string.IsNullOrWhiteSpace(normal.AlphaSourcePath) && !TextureSources.IsTex(hairBaseNormal);
            }
        }
        if (material.ShaderType == ShaderType.Hair && File.Exists(hairBaseMask)
            && material.Textures.FirstOrDefault(t => t.Type == TextureType.Mask) is { UseVariants: false, IsShared: false } mask)
        {
            if (mask.UseHairDiffuseMask && string.IsNullOrWhiteSpace(mask.NormalSourcePath))
                mask.NormalSourcePath = hairBaseMask;
            else if (mask.UseWhiteDummy && string.IsNullOrWhiteSpace(mask.SourcePath))
            {
                mask.UseWhiteDummy = false;
                mask.SourcePath    = hairBaseMask;
            }
        }
        TextureDefaults(material, hairBaseMask, hairBaseNormal);
        foreach (var slot in material.Textures.Where(t => t.UseWhiteDummy))
            slot.UseAlphaOverlay = false;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Stage / focus
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Switches the visible stage. Remembered across sessions with the next save.</summary>
    public void GoToStage(StageId stage)
    {
        ActiveStage = stage;
        if (_draft != null)
            _draft.LastStage = (int)stage;
    }

    /// <summary>Selects <paramref name="target"/>, opens its stage, and asks the view that shows it to bring it into view.</summary>
    public void Focus(Target target)
    {
        if (target.Kind != TargetKind.Build)
        {
            Selection = target;
            if (target.Item != 0 && _draft != null && _draft.LastItem != target.Item)
                _draft.LastItem = target.Item;   // any subject key; saved with the next flush
        }
        GoToStage(target.Stage);
        _reveal = target;
    }

    /// <summary>What <see cref="Focus"/> asked to bring into view and no view has shown yet.</summary>
    public Target? PendingReveal => _reveal;

    /// <summary>True once for the row that <see cref="Focus"/> asked to bring into view.</summary>
    public bool TakeScrollRequest(Target row)
    {
        if (_reveal != row) return false;
        _reveal = null;
        return true;
    }

    public bool IsSelected(Target t) => Selection == t;

    /// <summary>The item the selection lies in.</summary>
    public PortItem? CurrentItem => Selection is { } s ? FindItem(s.Item) : null;

    /// <summary>The selected material, or the material of the selected texture.</summary>
    public MaterialSetup? CurrentMaterial
    {
        get
        {
            if (Selection is not { Kind: TargetKind.Material or TargetKind.Texture } s) return null;
            var item = FindItem(s.Item);
            return item != null && s.Index >= 0 && s.Index < item.Materials.Count ? item.Materials[s.Index] : null;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Status messages
    // ─────────────────────────────────────────────────────────────────────────

    public void Notify(string text, Severity severity) => Status = new StatusMessage(text, severity, DateTime.UtcNow);

    /// <summary>The current status message, or null once it has aged out.</summary>
    public StatusMessage? LiveStatus
        => Status != null && DateTime.UtcNow - Status.At < StatusLifetime ? Status : null;

    // ─────────────────────────────────────────────────────────────────────────
    // Models
    // ─────────────────────────────────────────────────────────────────────────

    public void AddModel(PortItem item, RaceGender rg)
    {
        if (!AddableRaces(item).Contains(rg)) return;
        var entry = new RaceModelEntry { Race = rg.Race, Gender = rg.Gender };
        item.Models.Add(entry);
        SortModels(item);
        Focus(new Target(TargetKind.Model, item.Key, item.Models.IndexOf(entry)));
        MarkDirty();
    }

    /// <summary>Sets a race to build from one model file, as picking one does.</summary>
    public void SetModelFile(RaceModelEntry model, string path)
    {
        model.SourcePath = path;
        model.UseVariants = model.UseDummy = model.IsVanillaDummy = false;
        MarkDirty();
    }

    public void RemoveModel(PortItem item, int index)
    {
        if (index < 0 || index >= item.Models.Count || !item.Subject.MultiRace) return;
        if (IsBaseRace(item, item.Models[index].RaceGender)) return;   // the race the port was opened for
        item.Models.RemoveAt(index);
        Selection = new Target(TargetKind.Item, item.Key);
        MarkDirty();
    }

    /// <summary>
    /// Writes a copy of the model the build would generate for this race — the vanilla
    /// skeleton with one empty mesh part per material — to a temp folder, so it can be
    /// opened and modelled in Blender via InstantEdit. The entry itself is left alone.
    /// </summary>
    public void ExportDummyModel(PortItem item, RaceModelEntry entry)
    {
        var subject = item.Subject;
        if (item.Materials.Count == 0)
        {
            Notify("Add a material first. Each material becomes an empty mesh part.", Severity.Warning);
            return;
        }

        var (gamePath, fromHair) = DummyBase(item, entry.RaceGender);
        var vanilla = _host.GameData.GetVanillaModel(gamePath, out var readError);
        if (vanilla == null)
        {
            Notify($"Could not read vanilla model at {gamePath}.{(readError != null ? $" ({readError})" : "")}", Severity.Error);
            return;
        }

        var materialNames = item.Materials
            .Select(m => $"{MaterialNaming.SanitizeFileName(subject.MaterialNameFor(m.Name, entry.RaceGender))}.mtrl")
            .ToList();

        byte[] bytes;
        try
        {
            bytes = DummyModelBuilder.Build(vanilla, materialNames);
        }
        catch (Exception ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Failed to build dummy model for {0}", gamePath);
            Notify($"Could not build the dummy model: {ex.Message}", Severity.Error);
            return;
        }

        var dir = Path.Combine(Path.GetTempPath(), "InstantEdit.Studio", "vanilla-models");
        Directory.CreateDirectory(dir);
        var fileName = subject is GearSubject gear
            ? $"{SanitizeFolderName(gear.Item.Name)}_{entry.RaceGender.RaceCode}_{SlotInfo.KeyMap[gear.Item.Slot]}.mdl"
            : Path.GetFileName(gamePath);
        var path = Path.Combine(dir, fileName);
        File.WriteAllBytes(path, bytes);

        ImGuiSetClipboard(path);
        var borrowed = fromHair != null ? $", using hair {fromHair}'s skeleton" : string.Empty;
        Notify($"Saved dummy model for {entry.RaceGender.DisplayName} to {path} " +
               $"({materialNames.Count} empty mesh part(s){borrowed}). Path copied to clipboard.", Severity.Info);
    }

    /// <summary>Copies text to the clipboard through ImGui, which owns it while the game runs.</summary>
    private static void ImGuiSetClipboard(string text) => Dalamud.Bindings.ImGui.ImGui.SetClipboardText(text);

    /// <summary>Keeps the model list ordered by race code (0101, 0201, 0301, …) rather than insertion order.</summary>
    private static void SortModels(PortItem item)
        => item.Models.Sort((a, b) => string.CompareOrdinal(a.RaceGender.RaceCode, b.RaceGender.RaceCode));

    // ─────────────────────────────────────────────────────────────────────────
    // Materials
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Adds a material from a preset, or an empty one (shader only, no textures) when <paramref name="preset"/> is null.</summary>
    public void AddMaterial(PortItem item, MaterialPreset? preset, ShaderType emptyShader = ShaderType.Character)
    {
        string name = item.Subject.DefaultMaterialName(item.Materials.Count + 1, NamingRace(item));
        var material = preset != null
            ? MaterialSetup.FromPreset(preset, name)
            : new MaterialSetup { Name = name, ShaderType = emptyShader };
        ApplyTextureDefaults(material);
        MaterialSetup.NewGearDefaults(material);
        item.Materials.Add(material);
        Focus(new Target(TargetKind.Material, item.Key, item.Materials.Count - 1));
        MarkDirty();
    }

    /// <summary>
    /// Re-applies a preset to a material: its shader, and its texture slots in preset order. Slots of a
    /// role the preset also has are kept as they are (files and settings); the rest are dropped.
    /// </summary>
    public void ApplyPreset(MaterialSetup mat, MaterialPreset preset)
    {
        ApplyPresetTo(mat, preset, _host.Configuration.HairBaseMask, _host.Configuration.HairBaseNormal);
        MarkDirty();
    }

    /// <summary><see cref="ApplyPreset(MaterialSetup, MaterialPreset)"/> without a session, with the hair bases picked in Settings given.</summary>
    internal static void ApplyPresetTo(MaterialSetup mat, MaterialPreset preset, string hairBaseMask = "", string hairBaseNormal = "")
    {
        mat.ShaderType = preset.Shader;
        mat.Template   = preset.Template;
        var old   = mat.Textures.ToList();
        var added = new List<TextureSlot>();
        mat.Textures.Clear();
        foreach (var type in preset.Textures)
        {
            var same = old.Where(t => t.Type == type).ToList();
            if (same.Count == 0)
            {
                var slot = new TextureSlot { Type = type, Postfix = MaterialNaming.DefaultPostfix(type) };
                MaterialSetup.FillPlaceholder(slot, preset);
                same.Add(slot);
                added.Add(slot);
            }
            mat.Textures.AddRange(same);
        }
        // Add alpha, From diffuse and From maps belong to some shaders' slots (see TextureSlotEditor); the build applies them on any.
        foreach (var slot in mat.Textures)
        {
            if (preset.Shader != ShaderType.Hair && !GameNormal.ReadsBlueAsOpacity(preset.Shader))
                slot.UseAlphaOverlay = false;
            if (preset.Shader != ShaderType.Character)
            {
                slot.UseMadeMask = false;
                slot.UseDyeable  = false;
            }
            if (preset.Shader is not (ShaderType.Character or ShaderType.Hair) && slot.UseDiffuseNormal)
            {
                (slot.SourcePath, slot.NormalSourcePath) = (slot.NormalSourcePath, string.Empty);
                slot.UseDiffuseNormal = false;
            }
            if (preset.Shader != ShaderType.Hair && slot.UseHairDiffuseMask)
            {
                (slot.SourcePath, slot.NormalSourcePath) = (slot.NormalSourcePath, string.Empty);
                slot.UseHairDiffuseMask = false;
            }
        }
        TextureDefaults(mat, hairBaseMask, hairBaseNormal, added);
    }

    // ── Material clipboard ───────────────────────────────────────────────────

    /// <summary>The material last copied, as it was at the time, and the subject it was copied from.</summary>
    public MaterialSetup? CopiedMaterial { get; private set; }
    public PortSubject?   CopiedFrom     { get; private set; }

    /// <summary>The item the material was copied from.</summary>
    private uint _copiedItem;

    /// <summary>Called after a material is copied: the mod window copies its file too, for an option's Paste.</summary>
    public Action<PortItem, MaterialSetup>? MaterialCopied { get; set; }

    public void CopyMaterial(PortItem item, int index)
    {
        if (index < 0 || index >= item.Materials.Count) return;
        CopiedMaterial = item.Materials[index].Clone();
        CopiedFrom     = item.Subject;
        _copiedItem    = item.Key;
        Notify($"Copied \"{CopiedMaterial.Name}\". Right-click a model or an option to paste it.", Severity.Info);
        MaterialCopied?.Invoke(item, item.Materials[index]);
    }

    /// <summary>Why the copied material can't go into <paramref name="place"/> as that option's own copy, or null when it can.</summary>
    public string? WhyNoPasteInto(string place)
    {
        if (CopiedMaterial is not { } copied)
            return "Copy a material first.";
        if (FindItem(_copiedItem) is not { } item)
            return "The source item is no longer in the modpack.";
        return item.Materials.Any(m => string.Equals(m.Name, copied.Name, StringComparison.OrdinalIgnoreCase) && PlaceOf(item, m) == place)
            ? "This option already has this material."
            : null;
    }

    /// <summary>
    /// Pastes the copied material into <paramref name="place"/> as that option's own copy (see
    /// <see cref="MaterialCopy.IntoPlace"/>): the same name, so it replaces the original while the option is on.
    /// </summary>
    public void PasteMaterialInto(string place)
    {
        if (WhyNoPasteInto(place) is { } why)
        {
            Notify(why, Severity.Warning);
            return;
        }
        var item = FindItem(_copiedItem)!;
        var copy = MaterialCopy.IntoPlace(CopiedMaterial!, CopiedFrom!, place);
        // At the end: a material put in between would move the meshes that follow the order.
        item.Materials.Add(copy);
        Focus(new Target(TargetKind.Material, item.Key, item.Materials.Count - 1));
        MarkDirty();
        Notify($"Pasted \"{copy.Name}\" into {Label(place)}.", Severity.Info);
    }

    /// <summary>
    /// Pastes the copied material onto <paramref name="item"/>, after <paramref name="afterIndex"/>
    /// (or at the end). With <paramref name="keepTexturePaths"/>, every texture points at the game
    /// path the original writes, so both models share one set of texture files; otherwise the
    /// textures are written again under this model's own folder, from the same source files.
    /// The name is renamed to this model (mt_c0201h0005_… → mt_c0801h0005_…) and kept unique.
    /// </summary>
    public void PasteMaterial(PortItem item, bool keepTexturePaths, int afterIndex = -1)
    {
        if (CopiedMaterial is not { } source || CopiedFrom is not { } from) return;

        var copy = MaterialCopy.For(source, from, item.Subject, item.Materials.Select(m => m.Name), keepTexturePaths);

        int at = afterIndex >= 0 && afterIndex < item.Materials.Count ? afterIndex + 1 : item.Materials.Count;
        item.Materials.Insert(at, copy);
        ModelMaterialLinks.Remap(item.Models, ModelMaterialLinks.Inserted(at));
        Focus(new Target(TargetKind.Material, item.Key, at));
        MarkDirty();
        Notify(keepTexturePaths
            ? $"Pasted \"{copy.Name}\" onto {item.Subject.DisplayName}, sharing {from.DisplayName}'s textures."
            : $"Pasted \"{copy.Name}\" onto {item.Subject.DisplayName} with its own textures.", Severity.Info);
    }

    /// <summary>
    /// The race a new material's name follows: the one the game looks the item's materials up under,
    /// which for gear follows the gender of its models and for a feature is whichever race that
    /// feature's materials are shared under (see <see cref="GameDataService.MaterialRaceFor"/>).
    /// </summary>
    public RaceGender? NamingRace(PortItem item)
    {
        var race = item.Subject.BaseRace ?? (item.Models.Count > 0 ? item.Models[0].RaceGender : (RaceGender?)null);
        return race is { } rg ? _host.GameData.MaterialRaceFor(item.Subject, rg) : null;
    }

    /// <summary>
    /// The materials of the pack's other items a mesh part of <paramref name="item"/> can be set to,
    /// in the order the items are listed. The build writes a copy of the one picked for this item.
    /// </summary>
    public List<(PortItem Item, MaterialSetup Material)> SharableMaterials(PortItem item)
        => Items.Where(other => other != item && other.Animation == null)
                .SelectMany(other => other.Materials.Select(m => (other, m)))
                .ToList();

    /// <summary>Points textures pasted with "keep texture paths" at what their original material writes now.</summary>
    public void FollowPastedTextures()
        => MaterialCopy.FollowOriginals(Items.Where(i => i.Animation == null)
            .SelectMany(i => i.Materials.Select(m => (i.Subject, m))).ToList());

    /// <summary>The material a shared link names, if its item is still in the pack and still has it.</summary>
    public (PortItem Item, MaterialSetup Material)? FindShared(PortItem owner, uint itemKey, Guid material)
        => itemKey != owner.Key && FindItem(itemKey) is { Animation: null } other && other.Materials.Find(m => m.Id == material) is { } found
            ? (other, found)
            : null;

    public void RemoveMaterial(PortItem item, int index)
    {
        if (index < 0 || index >= item.Materials.Count) return;
        item.Materials.RemoveAt(index);
        ModelMaterialLinks.Remap(item.Models, ModelMaterialLinks.Removed(index));
        Selection = item.Materials.Count > 0
            ? new Target(TargetKind.Material, item.Key, Math.Min(index, item.Materials.Count - 1))
            : new Target(TargetKind.Item, item.Key);
        MarkDirty();
    }

    /// <summary>Moves a material one place up or down — its position is the mesh slot it fills.</summary>
    public void MoveMaterial(PortItem item, int index, int delta)
    {
        int to = index + delta;
        if (index < 0 || index >= item.Materials.Count || to < 0 || to >= item.Materials.Count) return;
        (item.Materials[index], item.Materials[to]) = (item.Materials[to], item.Materials[index]);
        ModelMaterialLinks.Remap(item.Models, ModelMaterialLinks.Swapped(index, to));
        Selection = new Target(TargetKind.Material, item.Key, to);
        MarkDirty();
    }

    public void AddTexture(PortItem item, int materialIndex, TextureType type)
    {
        if (materialIndex < 0 || materialIndex >= item.Materials.Count) return;
        var mat = item.Materials[materialIndex];
        mat.Textures.Add(new TextureSlot
        {
            Type        = type,
            Postfix     = MaterialNaming.DefaultPostfix(type),
            Compression = TextureCompression.Auto,
        });
        Focus(new Target(TargetKind.Texture, item.Key, materialIndex, mat.Textures.Count - 1));
        MarkDirty();
    }

    public void RemoveTexture(PortItem item, int materialIndex, int index)
    {
        if (materialIndex < 0 || materialIndex >= item.Materials.Count) return;
        var mat = item.Materials[materialIndex];
        if (index < 0 || index >= mat.Textures.Count) return;
        DyeableSetup.ReleaseIndex(mat, mat.Textures[index]);
        mat.Textures.RemoveAt(index);
        Selection = new Target(TargetKind.Material, item.Key, materialIndex);
        MarkDirty();
    }

    /// <summary>
    /// What a new material's slots start with: Auto compression (compressed unless the check finds it would change how
    /// the texture looks), and for hair, the base mask and base normal picked in Settings in its empty mask and normal slots.
    /// </summary>
    /// <param name="added">When given, only these slots are new and get the default compression.</param>
    private void ApplyTextureDefaults(MaterialSetup material, ICollection<TextureSlot>? added = null)
        => TextureDefaults(material, _host.Configuration.HairBaseMask, _host.Configuration.HairBaseNormal, added);

    private static void TextureDefaults(MaterialSetup material, string hairBaseMask, string hairBaseNormal, ICollection<TextureSlot>? added = null)
    {
        foreach (var slot in material.Textures)
        {
            if (added == null || added.Contains(slot))
                slot.Compression = TextureCompression.Auto;
            if (material.ShaderType != ShaderType.Hair || !string.IsNullOrWhiteSpace(slot.SourcePath) || slot.UseWhiteDummy || slot.IsShared)
                continue;
            if (slot.Type == TextureType.Mask && File.Exists(hairBaseMask) && !slot.UseMadeMask)
                slot.SourcePath = hairBaseMask;
            else if (slot.Type == TextureType.Normal && File.Exists(hairBaseNormal) && !slot.UseDiffuseNormal)
                slot.SourcePath = hairBaseNormal;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Sims 4 importer hand-off
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Points the selected material at the files the Sims 4 importer just extracted: the
    /// diffuse folder becomes a variant slot (so every colour swatch in it turns into one
    /// option of a switch group when the mod is created), and the normal and specular
    /// images fill their slots as single textures. Slots that do not exist yet are added.
    /// Returns a message for the importer window to show.
    /// </summary>
    public string ApplySimsExtraction(SimsPackageInspector.ExtractionResult extraction)
    {
        var plan = new List<(TextureType Type, string Path, bool Folder)>();
        if (extraction.DiffuseCount > 0 && Directory.Exists(extraction.DiffuseFolder))
            plan.Add((TextureType.Diffuse, extraction.DiffuseFolder, true));
        if (extraction.NormalFile != null && File.Exists(extraction.NormalFile))
            plan.Add((TextureType.Normal, extraction.NormalFile, false));
        if (extraction.SpecularFile != null && File.Exists(extraction.SpecularFile))
            plan.Add((TextureType.Specular, extraction.SpecularFile, false));
        return ApplyTextures(plan, "the extraction");
    }

    /// <summary>
    /// Points the selected material's texture slots at files (see <see cref="Services.Stash.StashApply"/>),
    /// adding slots it does not have yet. A folder goes in as a variant folder. Returns a message for
    /// the window that asked.
    /// </summary>
    public string ApplyTextures(IReadOnlyList<(TextureType Type, string Path, bool Folder)> plan, string source)
    {
        var mat = CurrentMaterial;
        if (mat == null)
            return "Select a material in the main window first.";

        var applied = Services.Stash.StashApply.Fill(mat, plan);
        if (applied.Count == 0)
            return $"Nothing to apply: {source} has no diffuse, normal, mask or specular textures.";

        MarkDirty();
        var message = $"Applied {string.Join(", ", applied)} to material \"{mat.Name}\".";
        Notify(message, Severity.Info);
        return message;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Build hand-off
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A deep copy of everything the build needs for every item in the modpack, taken on the
    /// render thread so the worker never reads lists the UI is editing.
    /// </summary>
    public BuildRequest CreateBuildRequest(string modRoot)
    {
        EnsureLoaded();
        SyncVariantGroups();
        // A file that came back since loading has its old per-slot links converted before they are built.
        if (ConvertPendingLinks(Items.SelectMany(item => item.Models)))
            MarkDirty();

        var items = new List<ItemBuildRequest>();
        foreach (var source in Items)
            if (ItemRequest(source) is { } request)
                items.Add(request);

        var displayName = string.IsNullOrWhiteSpace(ModName) ? DefaultModName() : ModName.Trim();
        var draft = Draft;
        return new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = SanitizeFolderName(displayName),
            DisplayName     = displayName,
            PluginDirectory = _host.PluginDirectory,
            CacheDirectory  = _host.TextureCacheDirectory,
            ConvertTexture  = _host.PenumbraTextures.Available ? _host.PenumbraTextures.Convert : null,
            CheckTexture    = _host.PenumbraTextures.Available ? _host.PenumbraTextures.ConvertChecked : null,
            Meta = new ModMetaInfo
            {
                Identifier  = draft.GetOrCreateModId(),
                Author      = draft.ModAuthor,
                Description = ModDescription,
                Version     = draft.ModVersion,
                Website     = draft.ModWebsite,
            },
            Items  = items,
            Groups = Groups.Select(g => g.Clone()).ToList(),
            HairSkeletons = _host.HairSkeletons,
        };
    }

    /// <summary>
    /// What the build needs for one item, deep-copied on the render thread with the game data it reads.
    /// Live saving compiles the same request (see <see cref="Services.Live.LiveCompiler"/>).
    /// </summary>
    public ItemBuildRequest? ItemRequest(PortItem source)
    {
        var gameData = _host.GameData;
        var subject   = source.Subject;
        if (source.Animation is { } animation)
        {
            return new ItemBuildRequest
            {
                Option             = PlaceOf(source),
                Subject            = subject,
                Models             = new List<RaceModelEntry>(),
                Materials          = new List<MaterialSetup>(),
                ModelMaterialSlots = new List<ModelMaterialSlot>(),
                NativeRaces        = new HashSet<RaceGender>(),
                AnimationFiles     = AnimationPlan(animation),
            };
        }
        FollowPastedTextures();
        var models    = source.Models.Select(x => x.Clone()).ToList();
        var materials = source.Materials.Select(x => x.Clone()).ToList();

        // Where each file goes, worked out here: the build only reads the place each one says.
        for (int i = 0; i < models.Count; i++)
            models[i].Option = PlaceOf(source, source.Models[i]);
        for (int m = 0; m < materials.Count; m++)
        {
            materials[m].Option = PlaceOf(source, source.Materials[m]);
            for (int t = 0; t < materials[m].Textures.Count; t++)
                materials[m].Textures[t].Option = PlaceOf(source, source.Materials[m], source.Materials[m].Textures[t]);
        }

        // Mesh parts set to another item's material get a copy of it written for this item, in
        // this item's folder and going where the item goes, that points at the original's textures.
        var sharedCopies = MaterialCopy.AddShared(subject, materials, models,
            (key, id) => FindShared(source, key, id) is { } found ? (found.Item.Subject, found.Material) : null,
            PlaceOf(source),
            (key, material, texture) => FindItem(key) is { } owner ? PlaceOf(owner, material, texture) : PackPlace.Default);
        var copiedFrom = sharedCopies.ToDictionary(c => c.Copy, c => (c.From, c.Source.Name));

        // A copy of a material made dyeable takes the original's source, so its colour table matches the original's index.
        var sharedDyeables = new Dictionary<int, Services.DyeableBuildSource>();
        foreach (var copy in sharedCopies)
        {
            var owner = Items.FirstOrDefault(i => i.Materials.Exists(m => ReferenceEquals(m, copy.Source)));
            if (owner != null && Services.DyeableSetup.SourceFor(owner, owner.Materials.FindIndex(m => ReferenceEquals(m, copy.Source)),
                    race => gameData.MaterialRaceFor(owner.Subject, race)) is { } shared)
                sharedDyeables[materials.FindIndex(m => ReferenceEquals(m, copy.Copy))] = shared;
        }
        // So does one pasted with Keep texture paths, which points at the original's diffuse: the original writes none.
        Services.DyeableSetup.TakePasted(Items, materials, sharedDyeables, owner => race => gameData.MaterialRaceFor(owner.Subject, race));

        // Which races each material is written for, and so which names exist: gear follows the
        // gender of its models, hair every configured race (see GameDataService.MaterialRaces).
        var materialRaces = gameData.MaterialRaces(subject, models);

        // Vanilla materials to clone, only for materials whose shader has no bundled preset —
        // looked up here, on the render thread, per material and per race copy.
        var templates = new Dictionary<string, (string GamePath, MtrlInfo Material)?>(StringComparer.OrdinalIgnoreCase);
        foreach (var mat in materials)
        {
            if (MaterialPresetLibrary.FindPresetPath(mat.ShaderType, mat.Textures.Select(t => t.Type).ToHashSet()) != null)
                continue;

            // A shared copy clones what its original clones: the vanilla material of the original's item.
            var (lookIn, lookFor) = copiedFrom.TryGetValue(mat, out var origin) ? origin : (subject, mat.Name);
            foreach (var race in materialRaces)
            {
                var tkey = BuildRequest.TemplateKey(mat.Name, race);
                if (!templates.ContainsKey(tkey))
                    templates[tkey] = gameData.FindVanillaMaterial(lookIn, lookFor, race);
            }
        }

        // Gear's variants are read even without materials of its own: a part toggle group starts
        // from them. The build only writes them as overrides when it writes materials.
        List<ModImcOverride>? imc = null;
        if (subject is GearSubject gear)
            imc = gameData.GetImcOverridesForcingV1(gear.Item.Slot, gear.Item.ModelId);
        else if (subject is WeaponSubject weapon && materials.Count > 0)
            imc = gameData.GetWeaponImcOverridesForcingV1(weapon.Model);
        else if (subject is CreatureSubject creature && materials.Count > 0)
            imc = gameData.GetCreatureImcOverridesForcingV1(creature.Model);

        // The effect set up for a gear item: its number, its file, and the item's rows with the number in
        // them. A build's worker reads no game data, so a game effect's bytes are read here; an open mod's
        // writer reads them itself.
        ItemEffectBuild? effect = null;
        if (source.Meta.Effect is { } setup && subject is GearSubject effectGear && EffectNumber(source) is { } number)
            (effect, imc) = SetupEffectPlan.Build(setup, number, effectGear.Item.Slot, materials.Count > 0, imc,
                ForMod ? null : gameData.VanillaFiles.TryReadBytes);

        // Metadata the user set on this item, as manipulations. Both are overrides of what
        // the game ships, so only what differs is carried into the build. The Show-all a new
        // item starts with goes in only once the item replaces files: an effect alone leaves the
        // game's model, and what it hides, as it is.
        ModEqpOverride? eqp = null;
        if (subject is GearSubject eqpGear && source.Meta.EqpEntry != null
            && source.Meta.EqpToBuild(gameData.VanillaEqp(eqpGear.Item.ModelId), source.ReplacesFiles) is { } entry)
            eqp = new ModEqpOverride { Slot = eqpGear.Item.Slot, SetId = eqpGear.Item.ModelId, Entry = entry };

        // Every race of a hair port carries its skeleton entry, whether or not it differs from
        // the game's: the mod then says outright which skeleton its hair loads on that race,
        // rather than depending on an entry the game may not have.
        List<ModEstOverride>? est = null;
        if (subject is FeatureSubject { Kind: SubjectKind.Hair } hair)
        {
            foreach (var race in models.Select(m => m.RaceGender).Distinct())
            {
                if (EffectiveHairSkeleton(source, race) is not { } skeleton)
                    continue;
                (est ??= new List<ModEstOverride>()).Add(new ModEstOverride
                {
                    RaceGender = race,
                    SetId      = hair.Id,
                    SkeletonId = skeleton,
                });
            }
        }

        // The part tags of the item's model files, for its part toggle group, as a build reads them.
        var partAttributes = new HashSet<string>(StringComparer.Ordinal);
        if (subject is GearSubject)
            foreach (var model in models.Where(m => !m.UseDummy))
                foreach (var path in model.UseVariants ? model.VariantPaths : [model.SourcePath])
                    if (!string.IsNullOrWhiteSpace(path))
                        partAttributes.UnionWith(_host.ModelFiles.Read(path).Attributes);

        // A race set to "dummy" builds its model from the game's own, so the vanilla model is
        // read here, on the render thread.
        var dummyBases = new Dictionary<string, VanillaModelInfo>();
        var dummyBasePaths = new Dictionary<string, string>();
        foreach (var model in models.Where(m => m.UseDummy))
        {
            var basePath = DummyBase(source, model.RaceGender).GamePath;
            var vanilla = gameData.GetVanillaModel(basePath, out _);
            if (vanilla == null)
                continue;
            dummyBases[model.RaceGender.RaceCode] = vanilla;
            dummyBasePaths[model.RaceGender.RaceCode] = basePath;
        }

        // Which race each model's materials resolve to, so the models this build writes point at
        // the .mtrl the game will actually ask them for.
        var materialRaceByModel = new Dictionary<string, RaceGender>();
        foreach (var race in models.Select(m => m.RaceGender).Distinct())
            materialRaceByModel[race.RaceCode] = gameData.MaterialRaceFor(subject, race);

        // What the game already grants each race for this item, so the build only adds what is
        // missing: every configured race, plus the base races its materials are named after.
        // Races whose own vanilla model is switched off fall back to another race's, so they are
        // looked up too: their entry loses the slot's bits.
        var nativeRaces = gameData.GetNativeRaces(subject);
        var modelsOff = VanillaModels.Off(source, nativeRaces);
        var vanillaEqdp = new Dictionary<string, ushort>();
        if (subject is GearSubject eqdpGear)
        {
            bool accessory = SlotInfo.IsAccessory(eqdpGear.Item.Slot);
            var races = models.Select(m => m.RaceGender)
                .Concat(materialRaces.OfType<RaceGender>())
                .Concat(modelsOff)
                .Distinct();
            foreach (var race in races)
                vanillaEqdp[race.RaceCode] = gameData.VanillaEqdp(race, accessory, eqdpGear.Item.ModelId);
        }

        return new ItemBuildRequest
        {
            Option             = PlaceOf(source),
            Subject            = subject,
            Models             = models,
            Materials          = materials,
            ModelMaterialSlots = Enumerable.Range(0, materials.Count).Select(i => new ModelMaterialSlot { MaterialIndex = i }).ToList(),
            NativeRaces        = nativeRaces,
            VanillaModelsOff   = modelsOff,
            MaterialRaces      = materialRaces,
            MaterialRaceByModel = materialRaceByModel,
            SharedDyeables     = sharedDyeables,
            VanillaEqdp        = vanillaEqdp,
            VanillaTemplates   = templates,
            ImcOverrides       = imc,
            Effect             = effect,
            EqpOverride        = eqp,
            EstOverrides       = est,
            PartAttributes     = partAttributes,
            DummyBases         = dummyBases,
            DummyBasePaths     = dummyBasePaths,
        };
    }

    /// <summary>Where an animation item's files go for every race it is written for (see <see cref="Services.Animation.AnimationPathPlanner"/>).</summary>
    public IReadOnlyList<Services.Animation.AnimationFilePlan> AnimationPlan(AnimationSetup animation)
        => Services.Animation.AnimationPathPlanner.Plan(animation, AllRaceCodes, _host.GameData.PapResolver());

    /// <summary>Every playable race's code, in the order the race lists show them.</summary>
    public static IReadOnlyList<string> AllRaceCodes { get; } = RaceInfo.AllRaces.Select(r => r.RaceCode).ToList();

    // ─────────────────────────────────────────────────────────────────────────
    // Persistence
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Records that the document changed.</summary>
    public void MarkDirty()
    {
        FollowPastedTextures();
        Revision++;
        _dirty = true;
        _sinceDirty.Restart();
    }

    /// <summary>Called once per frame: writes pending edits once they have settled.</summary>
    public void FlushIfDue()
    {
        if (_dirty && _sinceDirty.Elapsed >= SaveDelay)
            Flush();
    }

    /// <summary>Writes pending edits now — before a build, on window close and plugin unload.</summary>
    public void Flush()
    {
        if (!_dirty) return;
        _dirty = false;
        if (!_store.Keeps) return;
        _store.Save(Items, ModName, ModDescription);   // an open mod's store saves into the mod (see ModStore.Save)
    }

    /// <summary>After a clean build: the modpack's next build makes a mod with an id of its own.</summary>
    public void ForgetModId() => Draft.ForgetModId();

    /// <summary>Auto-generated mod name used until the user overrides it, based on what's in the modpack.</summary>
    public string DefaultModName() => Items.Count switch
    {
        0 => "XIV Instant Edit - Mod",
        1 => SubjectModName(Items[0].Subject),
        _ => $"XIV Instant Edit - Modpack ({Items.Count} items)",
    };

    private static string SubjectModName(PortSubject subject) => subject switch
    {
        GearSubject gear       => $"XIV Instant Edit - {SanitizeFolderName(gear.Item.Name)}",
        WeaponSubject weapon   => $"XIV Instant Edit - {SanitizeFolderName(weapon.DisplayName)}",
        CreatureSubject creature => $"XIV Instant Edit - {SanitizeFolderName(creature.DisplayName)}",
        FeatureSubject feature => $"XIV Instant Edit - {FeatureNaming.KindLabel(feature.Kind)} {feature.Id} ({SanitizeFolderName(feature.Race.DisplayName)})",
        _                      => "XIV Instant Edit - Mod",
    };

    /// <summary>
    /// Makes a name usable as a folder or file name on Windows: path-invalid characters become '_',
    /// trailing dots and spaces go (Windows drops them, so the folder would not be the name asked
    /// for), and a device name (CON, NUL, COM1 and the like) gets a '_' in front.
    /// </summary>
    public static string SanitizeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var text = new string(InstantEdit.Services.PathRules.PlainDashes(name).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        if (text.Length == 0)
            return "Mod";
        var stem = text.Split('.')[0].TrimEnd(' ');
        if (ReservedNames.Contains(stem))
            text = "_" + text;
        return text;
    }

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };
}
