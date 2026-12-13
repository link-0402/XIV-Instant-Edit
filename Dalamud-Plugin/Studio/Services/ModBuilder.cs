using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Materials.Presets;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services;

/// <summary>
/// One running (or finished) build. The worker only ever writes <see cref="Progress"/>
/// (an immutable snapshot swapped atomically) and the task result; the render thread
/// only reads them. Nothing else is shared, so there is no field for the two threads
/// to race on.
/// </summary>
internal sealed class BuildJob
{
    private readonly CancellationTokenSource _cts = new();
    private volatile BuildProgress _progress = new(0, 0, "Starting");

    public BuildJob(BuildRequest request)
    {
        Request = request;
        Task = System.Threading.Tasks.Task.Run(() => new ModBuilder(this).Run(_cts.Token));
    }

    public BuildRequest       Request  { get; }
    public Task<BuildReport>  Task     { get; }
    public BuildProgress      Progress => _progress;
    public bool               IsDone   => Task.IsCompleted;

    public void Cancel() => _cts.Cancel();

    internal void Report(BuildProgress progress) => _progress = progress;
}

/// <summary>
/// Converts every configured local texture to .tex, writes one .mtrl per mesh slot, copies
/// the race models, and writes one meta.json into a mod folder under Penumbra's mod
/// directory for every item in the pack. Each file goes into the place it says — the default files,
/// at its game path, or an option of one of the pack's groups, under that option's folder — and the
/// files of a slot of variants each into the option of its group made for their name.
///
/// Runs on a worker thread against a <see cref="BuildRequest"/> snapshot. Registering the
/// finished mod with Penumbra happens afterwards on the render thread.
/// </summary>
internal sealed class ModBuilder
{
    private readonly BuildJob _job;
    private readonly BuildRequest _req;
    private readonly TextureCache _textures;

    /// <summary>Each material's bundled preset, read once, for how Auto checks its textures (null: it has none).</summary>
    private readonly Dictionary<MaterialSetup, MtrlInfo?> _presetTemplates = new();

    private int _done;
    private int _total;

    /// <summary>This run's cancellation, so the steps that wait on something else can be cut short.</summary>
    private CancellationToken _ct;

    public ModBuilder(BuildJob job)
    {
        _job = job;
        _req = job.Request;
        _textures = new TextureCache(_req.CacheDirectory);
        _paths = new BuildPaths(_req.Groups);
    }

    public BuildReport Run(CancellationToken ct)
    {
        _ct = ct;
        var modPath = Path.Combine(_req.ModRoot, _req.ModName);
        var itemsSummary = _req.Items.Count switch
        {
            0 => "(no items)",
            1 => _req.Items[0].Subject.DisplayName,
            _ => $"{_req.Items.Count} items ({string.Join(", ", _req.Items.Select(i => i.Subject.DisplayName))})",
        };
        var report = new BuildReport { ModName = _req.ModName, ModPath = modPath, ItemsSummary = itemsSummary };
        var clock  = Stopwatch.StartNew();

        // A build only makes new mods: a folder that is already there (a mod, or one made since the
        // build was asked for) is never written into. So the folder is always this run's own, and
        // removing it again on cancellation or failure leaves nothing behind.
        if (BuildTarget.Problem(modPath) is { } problem)
        {
            report.FatalError = problem;
            _job.Report(new BuildProgress(1, 1, "Done"));
            return report;
        }

        try
        {
            _total = EstimateSteps();
            Directory.CreateDirectory(modPath);

            // Shared across every item, not reset per item: a game path collision between two
            // different items should be unreachable in practice (paths derive from each item's
            // own model/slot id), but this is the safety net if it ever happens.
            var writtenMaterials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in _req.Items)
            {
                ct.ThrowIfCancellationRequested();
                report.CurrentSubjectKey = item.Subject.Key;
                report.CurrentItemName   = item.Subject.DisplayName;

                RunItem(item, modPath, report, writtenMaterials, ct);
                RunEffect(item, modPath, report);

                // An item's metadata goes where the item goes.
                var carrier = Carrier(item.Option);
                carrier.Imc.AddRange(item.ImcRows);
                if (item.EqpOverride != null)
                    carrier.Eqp.Add(item.EqpOverride);
                if (item.EstOverrides != null)
                    carrier.Est.AddRange(item.EstOverrides);

                // A place with metadata of its own for the item writes its rows there, over the item's. One the build has no
                // part for writes nothing, rather than landing in the default files.
                foreach (var placed in item.MetaInPlaces.Where(p => Known(p.Place) == p.Place && Known(p.Place) != Known(item.Option)))
                {
                    var own = Carrier(placed.Place);
                    if (placed.Eqp != null)
                        own.Eqp.Add(placed.Eqp);
                    own.Est.AddRange(placed.Est);
                }
            }

            // ── Meta ─────────────────────────────────────────────────────────
            // One meta.json for the whole pack, covering every item's files/groups/overrides.
            ct.ThrowIfCancellationRequested();
            report.CurrentSubjectKey = 0;
            report.CurrentItemName   = string.Empty;
            Step("meta.json");

            var defaults = Carrier(PackPlace.Default);
            var groups = GroupsOut(report);
            groups.AddRange(PartToggleGroupsOut(groups, report));
            report.CurrentSubjectKey = 0;
            report.CurrentItemName   = string.Empty;
            // Named as the user typed it; only the folder needs a name Windows can store.
            ModMetaWriter.Write(modPath, string.IsNullOrWhiteSpace(_req.DisplayName) ? _req.ModName : _req.DisplayName, defaults, groups, _req.Meta);
            int written = groups.Count(g => g.Options.Count > 0);
            report.Add(BuildOutcome.Ok, BuildCategory.Meta, "meta.json", "meta.json",
                $"{defaults.Files.Count} default file(s), {written} group(s) with {groups.Sum(g => g.Options.Count)} option(s)");
            AddHairSkeletons(modPath, report, ct);

            report.VariantGroups = written;
            report.EqdpOverrides = _carriers.Values.Sum(c => c.Eqdp.Count);
            report.ImcOverrides  = _carriers.Values.Sum(c => c.Imc.Count);
            report.EqpOverrides  = _carriers.Values.Sum(c => c.Eqp.Count);
            report.EstOverrides  = _carriers.Values.Sum(c => c.Est.Count);
        }
        catch (OperationCanceledException)
        {
            report.Cancelled = true;
        }
        catch (Exception ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Mod build for {0} stopped", itemsSummary);
            report.FatalError = ex.Message;
        }

        if ((report.Cancelled || report.FatalError != null) && DeleteLeftovers(modPath) is { } leftover)
            report.Add(BuildOutcome.Failed, BuildCategory.Meta, "Unfinished mod folder", null,
                $"could not be removed ({leftover}). Delete {modPath} before building again.");

        _textures.Prune();
        report.Duration = clock.Elapsed;
        _job.Report(new BuildProgress(_total, _total, report.Cancelled ? "Cancelled" : "Done"));

        StudioServices.Log.Information("[Studio] Mod build for {0}: {1} ok, {2} skipped, {3} failed, {4} variant groups, {5} eqdp, {6} imc. Path: {7}",
            itemsSummary, report.Ok, report.Skipped, report.Failed, report.VariantGroups, report.EqdpOverrides, report.ImcOverrides, modPath);
        return report;
    }

    /// <summary>
    /// Removes a mod folder this run created but did not finish, so a cancelled or failed build leaves
    /// nothing behind. Read-only files (copied from read-only sources) are made writable first, and a
    /// file briefly held by something else gets a few more tries. Returns why it is still there, or null.
    /// </summary>
    internal static string? DeleteLeftovers(string modPath)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (!Directory.Exists(modPath))
                    return null;
                foreach (var file in Directory.EnumerateFiles(modPath, "*", SearchOption.AllDirectories))
                {
                    var attributes = File.GetAttributes(file);
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
                Directory.Delete(modPath, recursive: true);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 4)
                    return ex.Message;
                Thread.Sleep(100 * (attempt + 1));
            }
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Where files go
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>What each part of the mod carries, by place ("" for the default files).</summary>
    private readonly Dictionary<string, ModCarrier> _carriers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The folder of each option and the names of the variant files (see <see cref="BuildPaths"/>).</summary>
    private readonly BuildPaths _paths;

    /// <summary>A place the build knows, or the default files.</summary>
    private string Known(string? place) => _paths.Known(place);

    private ModCarrier Carrier(string? place)
    {
        place = Known(place);
        if (!_carriers.TryGetValue(place, out var carrier))
            _carriers[place] = carrier = new ModCarrier();
        return carrier;
    }

    /// <summary>Where a file of a place is written in the mod folder: a default file at its game path, an option's under the option's folder.</summary>
    private string RelFor(string? place, string gamePath) => _paths.RelFor(place, gamePath);

    /// <summary>"Default files", or "Group › Option", for the report.</summary>
    private string PlaceLabel(string place)
        => _req.Groups.SelectMany(g => g.Options.Select(o => (g, o))).Where(x => PackPlace.Of(x.g.Id, x.o.Id) == place)
               .Select(x => $"{x.g.Name} › {x.o.Name}").FirstOrDefault() ?? "Default files";

    /// <summary>Records a file the build wrote into a place.</summary>
    private void Place(string? place, string gamePath, string rel)
        => Carrier(place).Files.Add(new KeyValuePair<string, string>(gamePath, rel));

    /// <summary>
    /// The mod's groups as written: every option, with what was put into it. A group nothing goes
    /// into at all (one an item that left the pack filled, say) is left out.
    /// </summary>
    private List<ModGroupOut> GroupsOut(BuildReport report)
    {
        var result = new List<ModGroupOut>();
        foreach (var group in _req.Groups)
        {
            if (group.Options.All(o => !_carriers.TryGetValue(PackPlace.Of(group.Id, o.Id), out var c) || c.IsEmpty))
            {
                report.Add(BuildOutcome.Skipped, BuildCategory.Meta, group.Name, null, "all options are empty — left out of the mod");
                continue;
            }
            var output = new ModGroupOut { Id = group.Id, Name = group.Name, Description = group.Description, Multi = group.Multi };
            foreach (var option in group.Options)
            {
                var place = PackPlace.Of(group.Id, option.Id);
                output.Options.Add(new ModOptionOut
                {
                    Id          = option.Id,
                    Name        = option.Name,
                    Description = option.Description,
                    Contents    = _carriers.TryGetValue(place, out var contents) ? contents : new ModCarrier(),
                });
            }
            result.Add(output);
        }
        return result;
    }

    /// <summary>The attributes of every gear model the build writes, by slot and set: the items that wrote them, and their names.</summary>
    private readonly Dictionary<(EquipSlot Slot, ushort SetId), (List<ItemBuildRequest> Items, HashSet<string> Attributes)> _partAttributes = new();

    /// <summary>Notes the attributes of a gear item's model files, for its part toggle group. A file that can't be read adds none.</summary>
    private void NotePartAttributes(ItemBuildRequest item, IEnumerable<string?> sources)
    {
        if (item.Subject is not GearSubject gear)
            return;
        var key = (gear.Item.Slot, gear.Item.ModelId);
        if (!_partAttributes.TryGetValue(key, out var noted))
            _partAttributes[key] = noted = (new List<ItemBuildRequest>(), new HashSet<string>(StringComparer.Ordinal));
        if (!noted.Items.Contains(item))
            noted.Items.Add(item);
        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                continue;
            try
            {
                noted.Attributes.UnionWith(ModelLayoutReader.ReadFile(source).Attributes);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                StudioServices.Log.Debug(ex, "[Studio] Could not read the attributes of {0}", source);
            }
        }
    }

    /// <summary>
    /// One IMC group per gear model whose parts carry the slot's variant tags, set above every other
    /// group so its mask wins (see <see cref="PartToggleGroups"/>). Two items of one model share it.
    /// </summary>
    private List<ModGroupOut> PartToggleGroupsOut(IReadOnlyList<ModGroupOut> groups, BuildReport report)
    {
        var result = new List<ModGroupOut>();
        var names = new HashSet<string>(groups.Select(g => g.Name), StringComparer.OrdinalIgnoreCase);
        int priority = groups.Select(g => g.Priority).DefaultIfEmpty(0).Max() + 1;
        foreach (var ((slot, setId), (items, attributes)) in _partAttributes)
        {
            var first = items[0];
            report.CurrentSubjectKey = first.Subject.Key;
            report.CurrentItemName   = first.Subject.DisplayName;
            var target = new Target(TargetKind.Item, first.Subject.Key);
            var plan = PartToggleGroups.ForModel(slot, setId, items, attributes, names, priority, i => Known(i.Option).Length != 0);
            if (plan.LeftOut)
                continue;   // the user's choice: nothing to report

            foreach (var tag in plan.OtherSlotTags)
                report.Add(BuildOutcome.Skipped, BuildCategory.Meta, $"Part toggle {tag}", null,
                    $"a {SlotInfo.DisplayLabelMap[slot].ToLowerInvariant()} model only toggles {SlotInfo.VariantAttributePrefix(slot)} tags, so it won't hide. Rename it to {PartToggleGroups.Renamed(slot, tag)}", target);
            if (plan.Problem != null)
                report.Add(BuildOutcome.Skipped, BuildCategory.Meta, "Part toggles", null, $"no toggle group: {plan.Problem}", target);
            if (plan.Group is not { } group)
                continue;

            result.Add(group);
            report.Add(BuildOutcome.Ok, BuildCategory.Meta, group.Name, null,
                $"IMC toggle group · parts {string.Join(", ", group.Options.Select(o => o.Name))}", target);
        }
        return result;
    }

    /// <summary>The group a slot of variants fills, and the option each of its files goes into.</summary>
    private (PackGroup? Group, Func<string, string?> PlaceOf) VariantPlaces(Guid? groupId, IReadOnlyList<string> files)
    {
        var group = groupId is { } id ? _req.Groups.FirstOrDefault(g => g.Id == id) : null;
        var keys = PortSession.VariantKeys(files);
        return (group, file => group != null && keys.TryGetValue(file, out var key) && PortSession.OptionFor(group, key) is { } option
            ? PackPlace.Of(group.Id, option.Id) : null);
    }

    /// <summary>
    /// One item's contribution to the pack: its race models, its materials' textures, and
    /// one .mtrl per mesh slot (per race, for hair) — each into the place it says. Appends to
    /// the carriers the whole pack shares, so everything ends up in one meta.json.
    /// </summary>
    private void RunItem(ItemBuildRequest item, string modPath, BuildReport report, HashSet<string> writtenMaterials, CancellationToken ct)
    {
        var subject = item.Subject;
        if (subject is AnimationSubject)
        {
            RunAnimationItem(item, modPath, report, ct);
            return;
        }

        // What this item has to claim in the Eqdp tables, merged per race and per place: the model
        // bit for every race a model is written for, and the material bit for the base race its
        // materials are named after. Emitted once, at the end, against what the game already grants.
        var eqdpClaims = new Dictionary<string, Dictionary<RaceGender, ushort>>(StringComparer.OrdinalIgnoreCase);
        void Claim(string? place, RaceGender race, ushort bits)
        {
            place = Known(place);
            if (!eqdpClaims.TryGetValue(place, out var claims))
                eqdpClaims[place] = claims = new Dictionary<RaceGender, ushort>();
            claims[race] = (ushort)(claims.GetValueOrDefault(race) | bits);
        }

        // ── Models ───────────────────────────────────────────────────────
        var nativeRaces = item.NativeRaces;
        for (int i = 0; i < item.Models.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var model = item.Models[i];
            var gamePath = subject.ModelGamePath(model.RaceGender);
            var modelTarget = new Target(TargetKind.Model, subject.Key, i);
            var place = model.Option;
            bool modelOk;

            if (model.UseDummy)
            {
                Step($"{model.RaceGender.DisplayName} dummy model");
                var rel = RelFor(place, gamePath);
                modelOk = ProcessDummyModel(item, model, gamePath, rel, modPath, report, modelTarget);
                if (modelOk) Place(place, gamePath, rel);
            }
            else if (model.UseVariants)
            {
                // Some option of the group is always picked (for a single-select group), so the
                // race's claim goes where the item goes.
                place = item.Option;
                modelOk = ProcessModelVariants(item, model, gamePath, modPath, report, modelTarget, ct);
            }
            else
            {
                Step($"{model.RaceGender.DisplayName} model");
                var rel = RelFor(place, gamePath);
                modelOk = ProcessModel(item, model, gamePath, rel, modPath, report, modelTarget);
                if (modelOk)
                {
                    Place(place, gamePath, rel);
                    NoteHairModel(item, model, model.SourcePath, rel, gamePath, modelTarget);
                }
            }

            if (!modelOk)
                continue;

            if (subject is GearSubject gear && !nativeRaces.Contains(model.RaceGender))
                Claim(place, model.RaceGender, EqdpInfo.Model(gear.Item.Slot));
            if (subject is GearSubject && !model.UseDummy)
                NotePartAttributes(item, model.UseVariants ? model.VariantPaths : new[] { model.SourcePath });
        }

        // ── Pass 1: textures, once per Material ──────────────────────────
        // Independent of how many mesh slots end up pointing at that Material.
        var replacementsByMaterial = new Dictionary<MaterialSetup, Dictionary<TextureType, string>>();
        var dyeables = new Dictionary<MaterialSetup, DyeableMade>();
        for (int m = 0; m < item.Materials.Count; m++)
        {
            var mat = item.Materials[m];
            var replacements = new Dictionary<TextureType, string>();

            // Made dyeable: the diffuse is analysed once, and makes the index, the mask's shading and the colour table.
            var dyeableDiffuse = DyeableSetup.DiffuseOf(mat);
            DyeableMade? dyeable = null;
            if (DyeableSetup.SourceFor(item, m) is { } dyeableSource)
            {
                var result = DyeableBuild.Analyze(dyeableSource, out var dyeableError);
                dyeables[mat] = dyeable = new DyeableMade(dyeableSource, result, dyeableError);
            }

            for (int t = 0; t < mat.Textures.Count; t++)
            {
                ct.ThrowIfCancellationRequested();
                var tex = mat.Textures[t];
                var textureName = MaterialNaming.ComposeTextureName(mat.Name, tex.Postfix);
                var gamePath = subject.TextureGamePath(textureName);
                var source = new Target(TargetKind.Texture, subject.Key, m, t);

                if (DyeableSetup.DropsSharedDiffuse(dyeable?.Source, tex))
                {
                    Step(textureName);
                    report.Add(BuildOutcome.Ok, BuildCategory.Texture, textureName, tex.SharedGamePath, "not written (made dyeable)", source);
                    continue;
                }
                if (tex.IsShared)
                {
                    // Another material writes this texture; this one only points at it.
                    Step(textureName);
                    report.Add(BuildOutcome.Ok, BuildCategory.Texture, textureName, tex.SharedGamePath,
                        "shared — written by the material it was copied from", source);
                    replacements[tex.Type] = tex.SharedGamePath;
                    continue;
                }

                if (ReferenceEquals(tex, dyeableDiffuse))
                {
                    Step(textureName);
                    report.Add(BuildOutcome.Ok, BuildCategory.Texture, textureName, gamePath, "not written (made dyeable)", source);
                    continue;
                }

                var used = WriteSlot(tex, textureName, gamePath, RelFor(tex.Option, gamePath), source);
                if (used != null) replacements[tex.Type] = used;

                // An option changing this texture gets its own file at the slot's game path, written the way the slot is from
                // the change's file. The material stays one and points at the path either way. A change in a place the build
                // has no part for, or where the slot itself goes, writes nothing; nor does one of a slot made from the dyeable
                // diffuse, which ignores files, or of a slot of variants, whose files are its group's options' (the check warns about both).
                bool madeFromDyeable = DyeableSetup.MakesIndex(dyeable?.Source, tex) || DyeableSetup.ShadesMask(dyeable?.Source, tex);
                bool variants = tex.UseVariants && !tex.UseWhiteDummy && !madeFromDyeable;
                foreach (var change in tex.Changes.Where(c => !madeFromDyeable && !variants && Known(c.Place) == c.Place && Known(c.Place) != Known(tex.Option)))
                {
                    ct.ThrowIfCancellationRequested();
                    WriteSlot(tex.WithChange(change), $"{textureName} ({PlaceLabel(change.Place)})", gamePath, RelFor(change.Place, gamePath), source);
                }
            }

            replacementsByMaterial[mat] = replacements;

            // One slot's file, written as its settings say; returns the game path the material points at, or null when it failed.
            string? WriteSlot(TextureSlot tex, string textureName, string gamePath, string rel, Target source)
            {
                // A normal of a material made dyeable takes the diffuse's alpha in its blue, unless the diffuse is fully opaque.
                string? opacity = null, opacityError = string.Empty;
                if (dyeableDiffuse != null && DyeableSetup.TakesOpacity(mat, tex))
                    opacity = DyeableBuild.OpacityNormal(tex, dyeableDiffuse.SourcePath, _req.CacheDirectory, OpacityScale(mat), out opacityError);

                // Made from the dyeable diffuse, even on a slot of variants.
                bool madeDyeable = DyeableSetup.MakesIndex(dyeable?.Source, tex) || DyeableSetup.ShadesMask(dyeable?.Source, tex);
                if (madeDyeable)
                {
                    Step(textureName);
                    return ProcessDyeableTexture(mat, tex, dyeable!, textureName, gamePath, rel, modPath, report, source);
                }
                if (opacity != null || opacityError.Length > 0)
                {
                    Step(textureName);
                    return ProcessOpacityNormal(mat, tex, opacity, opacityError, dyeableDiffuse!.SourcePath, textureName, gamePath, rel, modPath, report, source);
                }
                if (tex.UseWhiteDummy)
                {
                    Step(textureName);
                    return ProcessDummyTexture(tex, textureName, gamePath, rel, modPath, report, source);
                }
                if (tex.UseVariants)
                    return ProcessVariantFolder(mat, tex, textureName, gamePath, modPath, report, source, ct) ? gamePath : null;
                Step(textureName);
                return ProcessSingleTexture(mat, tex, textureName, gamePath, rel, modPath, report, source);
            }
        }

        // ── Pass 2: one .mtrl per mesh slot (and per race, for hair) ─────
        // Each slot uses its own effective name (its override, or the assigned
        // Material's name) — a Material assigned to several slots gets one
        // differently-named .mtrl per slot, all from the same textures. Gear writes
        // one race-shared copy; a hair port writes a copy into each race's folder,
        // named for that race.
        var materialRaces = item.MaterialRaces;
        for (int s = 0; s < item.ModelMaterialSlots.Count && item.Materials.Count > 0; s++)
        {
            var slot = item.ModelMaterialSlots[s];
            var mat = item.Materials[Math.Clamp(slot.MaterialIndex, 0, item.Materials.Count - 1)];
            var effectiveName = string.IsNullOrWhiteSpace(slot.NameOverride) ? mat.Name : slot.NameOverride;

            foreach (var race in materialRaces)
            {
                ct.ThrowIfCancellationRequested();
                var raceName = subject.MaterialNameFor(effectiveName, race);
                var matGamePath = subject.MaterialGamePath(raceName, race);
                Step($"{raceName}.mtrl");

                // This item's models use the file whoever writes it — a shared material on a second
                // item of the same set is written once — so the race's claim is made either way.
                if (subject is GearSubject materialGear && race is { } materialRace)
                    Claim(mat.Option, materialRace, EqdpInfo.Material(materialGear.Item.Slot));

                // Two copies resolving to the same file (a name that pins its own race) are
                // written once — shared across every item in the pack, not just this one.
                if (!writtenMaterials.Add($"{Known(mat.Option)}|{matGamePath}"))
                {
                    report.Add(BuildOutcome.Skipped, BuildCategory.Material, $"{raceName}.mtrl", matGamePath,
                        "already written by another material or item", new Target(TargetKind.Material, subject.Key, s));
                    continue;
                }

                item.VanillaTemplates.TryGetValue(BuildRequest.TemplateKey(effectiveName, race), out var template);
                var label = race != null && materialRaces.Count > 1 ? $"{raceName}.mtrl ({race.Value.DisplayName})" : $"{raceName}.mtrl";
                var rel = RelFor(mat.Option, matGamePath);
                if (ProcessMaterial(mat, subject.DisplayName, matGamePath, rel, label, template, replacementsByMaterial[mat], dyeables.GetValueOrDefault(mat),
                        modPath, report, new Target(TargetKind.Material, subject.Key, s)))
                    Place(mat.Option, matGamePath, rel);
            }
        }

        // ── Eqdp ─────────────────────────────────────────────────────────
        // A race whose vanilla model is switched off needs an entry even when it claims nothing.
        foreach (var race in item.VanillaModelsOff)
            Claim(PackPlace.Default, race, 0);
        AddEqdpOverrides(item, eqdpClaims, report);
    }

    /// <summary>The hair models this build wrote, each with the file it was made from, for their custom skeletons once meta.json maps them.</summary>
    private readonly List<(ItemBuildRequest Item, RaceGender Race, string Source, string Rel, string GamePath, Target Target)> _hairModels = new();

    private void NoteHairModel(ItemBuildRequest item, RaceModelEntry model, string source, string rel, string gamePath, Target target)
    {
        if (item.Subject.Kind == SubjectKind.Hair && _req.HairSkeletons != null)
            _hairModels.Add((item, model.RaceGender, source, rel, gamePath, target));
    }

    /// <summary>
    /// Gives each hair model saved from Blender with a hair rig (see <see cref="Stash.BlenderExports"/>) its custom
    /// skeleton once meta.json maps the models: the skeleton and physics files, their keys, and the hair EST entry
    /// in place of the item's. A rig made on another race is used for this race too, as an export for several
    /// races does. A skeleton that isn't written leaves the race on the item's skeleton, and says why.
    /// </summary>
    private void AddHairSkeletons(string modPath, BuildReport report, CancellationToken ct)
    {
        if (_req.HairSkeletons is not { } build)
            return;
        var rigged = _hairModels.Select(m => (Model: m, Export: Stash.BlenderExports.ExportOf(m.Source)))
                                .Where(m => m.Export is { HairSkeleton: not null } or { BadHairSkeleton: true })
                                .ToList();
        _total += rigged.Count;
        foreach (var (model, export) in rigged)
        {
            ct.ThrowIfCancellationRequested();
            report.CurrentSubjectKey = model.Item.Subject.Key;
            report.CurrentItemName   = model.Item.Subject.DisplayName;
            var label = $"{model.Race.DisplayName} hair skeleton";
            Step(label);
            if (export!.HairSkeleton is not { } rig)
            {
                report.Add(BuildOutcome.Failed, BuildCategory.Meta, label, model.GamePath,
                    "couldn't read the stashed hair rig; save the hair to the stash again", model.Target);
                continue;
            }

            var race = $"c{model.Race.RaceCode}";
            var forRace = rig.Race == race ? rig : new InstantEdit.Services.Skeletons.HairSkeletonRequest { Race = race, Bones = rig.Bones, Chains = rig.Chains };
            int? id;
            IReadOnlyList<string> notes;
            try
            {
                (id, notes) = build(forRace, modPath, _req.ModName, model.Rel);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                (id, notes) = (null, new[] { ex.Message });
            }
            var detail = id is { } built ? $"h{built:D4} from the Blender rig" : "not written";
            if (rig.Race != race)
                detail += $" (made on {rig.Race})";
            if (notes.Count > 0)
                detail += $" · {string.Join(" ", notes)}";
            report.Add(id != null ? BuildOutcome.Ok : BuildOutcome.Failed, BuildCategory.Meta, label, model.GamePath, detail, model.Target);
        }
        report.CurrentSubjectKey = 0;
        report.CurrentItemName   = string.Empty;
    }

    /// <summary>Turns this item's claims into Eqdp manipulations (see <see cref="Live.ItemEqdp"/>), each into its place.</summary>
    private void AddEqdpOverrides(ItemBuildRequest item, Dictionary<string, Dictionary<RaceGender, ushort>> claims, BuildReport report)
    {
        if (item.Subject is not GearSubject gear)
            return;

        var slot = gear.Item.Slot;
        foreach (var (place, eqdp) in Live.ItemEqdp.Overrides(item, claims))
        {
            Carrier(place).Eqdp.Add(eqdp);
            var race = eqdp.RaceGender;
            bool off = item.VanillaModelsOff.Contains(race);
            var where = place.Length == 0 ? string.Empty : $" · {_req.Groups.SelectMany(g => g.Options.Select(o => (g, o))).Where(x => PackPlace.Of(x.g.Id, x.o.Id) == place).Select(x => $"{x.g.Name} › {x.o.Name}").FirstOrDefault()}";
            ushort added = (ushort)(eqdp.Entry & ~Live.ItemEqdp.Vanilla(item, race));
            var detail = off && place.Length == 0
                ? added != 0
                    ? $"vanilla model switched off · {EqdpInfo.Describe(slot, added)} of its own for this item"
                    : "vanilla model switched off, so it uses another race's"
                : $"{EqdpInfo.Describe(slot, added)} of its own for this item";
            report.Add(BuildOutcome.Ok, BuildCategory.Meta, $"EQDP · {race.DisplayName}{where}", null, detail,
                new Target(TargetKind.Item, gear.Key));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Progress
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>An animation item's files, copied as they are to every path planned for them, into the item's place.</summary>
    private void RunAnimationItem(ItemBuildRequest item, string modPath, BuildReport report, CancellationToken ct)
    {
        var written = Animation.AnimationFileWriter.Write(item.AnimationFiles ?? Array.Empty<Animation.AnimationFilePlan>(), modPath,
            gamePath => RelFor(item.Option, gamePath), report, new Target(TargetKind.Item, item.Subject.Key), Step, ct);
        foreach (var (gamePath, rel) in written)
            Place(item.Option, gamePath, rel);
    }

    /// <summary>
    /// The effect set up for a gear item: its file under the set's effect number, and the other files a
    /// library effect needs, where the item goes. The item's IMC rows name the number (see
    /// <see cref="ItemBuildRequest.ImcRows"/>); an effect with a problem writes nothing.
    /// </summary>
    private void RunEffect(ItemBuildRequest item, string modPath, BuildReport report)
    {
        if (item.Effect is not { } effect)
            return;
        var target = new Target(TargetKind.Effect, item.Subject.Key);
        var label  = effect.Label.Length > 0 ? effect.Label : "Effect";
        Step(label);
        if (effect.Problem is { } problem)
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Effect, label, effect.GamePath.Length > 0 ? effect.GamePath : null, problem, target);
            return;
        }

        var files = new List<(string GamePath, string Source, byte[]? Content, string Label)>
        {
            (effect.GamePath, effect.SourcePath, effect.Content, label),
        };
        files.AddRange(effect.Files.Select(file => (Services.Project.PathNormalizer.GamePath(file.Key), file.Value, (byte[]?)null, Path.GetFileName(file.Key))));
        foreach (var (gamePath, source, content, name) in files)
        {
            if (!Services.Project.PathNormalizer.IsSafeRel(gamePath))
            {
                report.Add(BuildOutcome.Failed, BuildCategory.Effect, name, gamePath, "invalid game path: would write outside the mod folder", target);
                continue;
            }
            if (BuildPaths.Missing(source, content))
            {
                report.Add(BuildOutcome.Failed, BuildCategory.Effect, name, gamePath,
                    string.IsNullOrWhiteSpace(source) ? "no file set" : $"file not found ({source})", target);
                continue;
            }
            // Two items using one library effect copy its other files once.
            if (gamePath != effect.GamePath && Carrier(item.Option).Files.Exists(f => string.Equals(f.Key, gamePath, StringComparison.OrdinalIgnoreCase)))
                continue;

            var rel = RelFor(item.Option, gamePath);
            var local = LocalPath(modPath, rel);
            if (content != null)
                File.WriteAllBytes(local, content);
            else
                File.Copy(source, local, true);
            Place(item.Option, gamePath, rel);
            var from = content != null ? $"the game's {Path.GetFileName(effect.GameSource)}" : Path.GetFileName(source);
            report.Add(BuildOutcome.Ok, BuildCategory.Effect, name, gamePath,
                gamePath == effect.GamePath ? $"from {from}, as effect {effect.Number} of the set" : $"from {from}", target);
        }
    }

    private void Step(string current)
    {
        _job.Report(new BuildProgress(_done, _total, current));
        _done++;
    }

    /// <summary>Counts the files the build will attempt, so the progress bar has a real denominator.</summary>
    private int EstimateSteps()
    {
        int steps = 1; // meta.json
        foreach (var item in _req.Items)
        {
            steps += item.AnimationFiles?.Count ?? 0;
            steps += item.Effect != null ? 1 : 0;
            steps += item.ModelMaterialSlots.Count * item.MaterialRaces.Count;
            foreach (var model in item.Models)
                steps += model.UseVariants && !model.UseDummy ? Math.Max(1, model.VariantPaths.Count) : 1;
            foreach (var mat in item.Materials)
                foreach (var tex in mat.Textures)
                {
                    steps += tex.UseVariants && !tex.UseWhiteDummy && !tex.IsShared ? Math.Max(1, TextureSources.VariantImages(tex).Count) : 1;
                    // Each option's own file of it, where the build writes one: not for a slot of variants or one the dyeable diffuse makes.
                    bool writesChanges = !tex.IsShared && !(tex.UseVariants && !tex.UseWhiteDummy)
                                         && !DyeableSetup.MakesIndex(mat, tex) && !DyeableSetup.ShadesMask(mat, tex);
                    steps += writesChanges ? tex.Changes.Count : 0;
                }
        }
        return steps;
    }

    private static string LocalPath(string modPath, string gamePath)
    {
        var localPath = Path.Combine(modPath, gamePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        return localPath;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Steps
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Copies a race's local .mdl source file into the mod at its game path. Returns true on success.</summary>
    private static bool ProcessModel(ItemBuildRequest item, RaceModelEntry model, string gamePath, string rel, string modPath,
        BuildReport report, Target source)
    {
        var label = $"{model.RaceGender.DisplayName} model";
        if (string.IsNullOrWhiteSpace(model.SourcePath))
        {
            report.Add(BuildOutcome.Skipped, BuildCategory.Model, label, gamePath, "no local file set", source);
            return false;
        }

        if (BuildPaths.Missing(model.SourcePath))
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Model, label, gamePath, $"file not found ({model.SourcePath})", source);
            return false;
        }

        var (failed, detail) = WriteModel(model.SourcePath, LocalPath(modPath, rel), item, model, model.MaterialLinks);
        if (model.IsVanillaDummy)
            detail = detail == null ? "empty dummy — still needs modelling" : $"empty dummy — still needs modelling; {detail}";

        report.Add(failed ? BuildOutcome.Failed : BuildOutcome.Ok, BuildCategory.Model, label, gamePath, detail, source);
        return true;
    }

    /// <summary>
    /// Writes one .mdl into the mod with each of its mesh parts switched to the material the user
    /// assigned it. A model made anywhere else still references the material names it was exported
    /// with, so without this the .mtrl files the build writes would sit in the mod unused.
    ///
    /// The file on disk is never touched: it is copied through unchanged when nothing needs
    /// switching, and also when it cannot be read — which is reported as a failure, since the
    /// assignment the user made is then missing from the mod.
    /// </summary>
    private static (bool Failed, string? Detail) WriteModel(string sourcePath, string targetPath,
        ItemBuildRequest item, RaceModelEntry model, IReadOnlyList<int>? links)
    {
        var written = ModelMaterialLinks.WrittenNames(item.Subject, item.Materials, MaterialRaceOf(item, model));

        byte[] data;
        try
        {
            data = File.ReadAllBytes(sourcePath);
        }
        catch (Exception ex)
        {
            File.Copy(sourcePath, targetPath, true);
            return ModelFiles.Assigns(links, written)
                ? (true, $"copied unchanged — could not read its materials ({ex.Message})")
                : (false, null);
        }

        var made = ModelFiles.Make(data, links, written, ModelFiles.HairNames(item.Materials, written.Count));
        if (ReferenceEquals(made.Bytes, data))
            File.Copy(sourcePath, targetPath, true);
        else
            File.WriteAllBytes(targetPath, made.Bytes);
        return (made.Failed, made.Detail);
    }

    /// <summary>
    /// Copies each of a race's picked .mdl variant files into the mod, each into the option of the
    /// slot's group made for its name, the model counterpart of <see cref="ProcessVariantFolder"/>.
    /// Returns true when at least one variant was added.
    /// </summary>
    private bool ProcessModelVariants(ItemBuildRequest item, RaceModelEntry model, string gamePath, string modPath,
        BuildReport report, Target source, CancellationToken ct)
    {
        var label = $"{model.RaceGender.DisplayName} model";
        var (group, placeOf) = VariantPlaces(model.VariantGroup, model.VariantPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList());
        if (group == null)
        {
            Step(label);
            report.Add(BuildOutcome.Failed, BuildCategory.Variant, label, gamePath, "option group no longer exists; pick another", source);
            return false;
        }

        // Carry each file's own index: its material assignment is stored against it, and blank
        // entries would shift the rest.
        var files = model.VariantPaths
            .Select((path, index) => (Path: path, Index: index))
            .Where(v => !string.IsNullOrWhiteSpace(v.Path))
            .ToList();
        if (files.Count == 0)
        {
            Step(label);
            report.Add(BuildOutcome.Skipped, BuildCategory.Model, label, gamePath, "no variant files set", source);
            return false;
        }

        int added = 0;

        foreach (var (filePath, variantIndex) in files)
        {
            ct.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(filePath);
            Step($"{label} ← {fileName}");

            if (BuildPaths.Missing(filePath))
            {
                report.Add(BuildOutcome.Failed, BuildCategory.Variant, $"{label} / {fileName}", gamePath, "file not found", source);
                continue;
            }
            if (placeOf(filePath) is not { } place)
            {
                report.Add(BuildOutcome.Skipped, BuildCategory.Variant, $"{label} / {fileName}", gamePath, $"{group.Name} has no option for it", source);
                continue;
            }

            var stem = MaterialNaming.SanitizeFileName(Path.GetFileNameWithoutExtension(filePath));
            var variantRelPath = _paths.VariantFiles.Claim("modelvariants", $"{model.RaceGender.RaceCode}_{stem}", ".mdl");
            var variantPath = Path.Combine(modPath, variantRelPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(variantPath)!);

            // Each variant carries its own material assignment: they start alike and can differ.
            var (failed, detail) = WriteModel(filePath, variantPath, item, model, model.VariantLinks(variantIndex));

            Place(place, gamePath, variantRelPath);
            if (!failed)
                NoteHairModel(item, model, filePath, variantRelPath, gamePath, source);
            added++;
            report.Add(failed ? BuildOutcome.Failed : BuildOutcome.Ok, BuildCategory.Variant, $"{label} / {fileName}", gamePath,
                detail == null ? $"→ {variantRelPath} · {group.Name}" : $"→ {variantRelPath} · {group.Name} · {detail}", source);
        }

        if (added == 0)
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Variant, label, gamePath, "no variants could be copied", source);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Builds one .mtrl for a mesh slot: starts from a bundled shader preset matching the
    /// Material's ShaderType (falling back to cloning a vanilla material when no preset is
    /// bundled for that shader — see <see cref="MaterialPresetLibrary"/>), then rewires it to
    /// the textures that were successfully converted for this Material, matched by
    /// <see cref="TextureType"/>. Written at <paramref name="gamePath"/> rather than under the
    /// Material's own name, since one Material can back several differently-named slots (and,
    /// for hair, one copy per race).
    /// </summary>
    private bool ProcessMaterial(MaterialSetup mat, string itemDisplayName, string gamePath, string rel, string label,
        (string GamePath, MtrlInfo Material)? vanillaTemplate, Dictionary<TextureType, string> replacements, DyeableMade? dyeable,
        string modPath, BuildReport report, Target source)
    {
        if (replacements.Count == 0)
        {
            if (mat.Textures.Count > 0)
                report.Add(BuildOutcome.Skipped, BuildCategory.Material, label, gamePath, "no textures converted", source);
            return false;
        }
        if (dyeable is { Result: null })
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Material, label, gamePath, dyeable.Error, source);
            return false;
        }

        MtrlInfo template;
        string sourceDescription;

        var presetPath = MaterialPresetLibrary.FindPresetPath(mat);
        if (presetPath != null)
        {
            var fullPresetPath = Path.Combine(_req.PluginDirectory, presetPath);
            if (!File.Exists(fullPresetPath))
            {
                report.Add(BuildOutcome.Failed, BuildCategory.Material, label, gamePath, $"bundled preset missing ({fullPresetPath})", source);
                return false;
            }

            template = MtrlReader.Read(File.ReadAllBytes(fullPresetPath));
            sourceDescription = $"preset ({ShaderInfo.DisplayName(mat.ShaderType)})";
        }
        else
        {
            var found = vanillaTemplate;
            if (found == null)
            {
                report.Add(BuildOutcome.Failed, BuildCategory.Material, label, gamePath,
                    $"no bundled preset for {ShaderInfo.DisplayName(mat.ShaderType)}, and no vanilla material found to clone for {itemDisplayName}", source);
                return false;
            }

            template = found.Value.Material;
            sourceDescription = $"cloned from {found.Value.GamePath}";
        }

        if (PresetChecks.ApplyTranslucent(ref template, mat.Translucent))
            sourceDescription += ", translucent";
        if (PresetChecks.ApplyBackfaces(ref template, mat.ShowBackfaces))
            sourceDescription += ", backfaces shown";

        if (!MaterialPatcher.TryBuildPatchedMaterial(template, replacements, presetPath != null, out var mtrlData, out var plan, out var error))
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Material, label, gamePath, error, source);
            return false;
        }
        if (dyeable?.Result is { } result)
            mtrlData = DyeableBuild.Material(mtrlData, result, dyeable.Source.KeepShading);

        File.WriteAllBytes(LocalPath(modPath, rel), mtrlData);

        var changes = plan.Describe();
        var note = changes.Length > 0 ? $"{sourceDescription}; {changes}" : sourceDescription;
        if (dyeable?.Result is { } made)
            note = $"{note}; {DyeableBuild.Describe(made, dyeable.Source.DiffusePath)}";
        report.Add(BuildOutcome.Ok, BuildCategory.Material, label, gamePath, note, source);
        return true;
    }

    /// <summary>What a material made dyeable is made from, and its diffuse's analysis (null with why when it failed).</summary>
    private sealed record DyeableMade(DyeableBuildSource Source, DyeableResult? Result, string Error);

    /// <summary>
    /// The index or shaded mask of a material made dyeable, from its diffuse's analysis, written as made: neither goes
    /// through Auto. Returns the game path the material points at, or null when it failed.
    /// </summary>
    private string? ProcessDyeableTexture(MaterialSetup mat, TextureSlot tex, DyeableMade dyeable, string textureName, string gamePath, string rel,
        string modPath, BuildReport report, Target source)
    {
        var error = dyeable.Error;
        var texData = dyeable.Result is not { } result ? null
            : tex.Type == TextureType.Index ? DyeableBuild.IndexTex(result)
            : DyeableBuild.MaskOf(tex, result, _req.CacheDirectory, mat.ShaderType, out error);
        if (texData == null)
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Texture, textureName, gamePath, error, source);
            return null;
        }
        return WriteTexture(texData, tex.Option, textureName, gamePath, rel, modPath, DyeableBuild.Note(tex, dyeable.Source.DiffusePath), report, source);
    }

    /// <summary>
    /// A normal of a material made dyeable, converted from <paramref name="opacity"/> (see <see cref="DyeableBuild.OpacityNormal"/>),
    /// or failed with <paramref name="error"/> when that could not be made. Returns the game path the material points at.
    /// </summary>
    private string? ProcessOpacityNormal(MaterialSetup mat, TextureSlot tex, string? opacity, string error, string diffusePath, string textureName,
        string gamePath, string rel, string modPath, BuildReport report, Target source)
    {
        if (opacity == null || !ConvertTexture(opacity, tex.Compression, UsesFor(mat, tex), textureName, out var texData, out error, out var detail))
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Texture, textureName, gamePath, error, source);
            return null;
        }
        return WriteTexture(texData, tex.Option, textureName, gamePath, rel, modPath, $"{DyeableBuild.Note(tex, diffusePath)}: {detail}", report, source);
    }

    /// <summary>
    /// Generates this race's model instead of copying one in: its vanilla skeleton with one empty
    /// mesh part per material, each pointing at that material, so the port loads in game and can be
    /// modelled over later. Returns true on success.
    /// </summary>
    private bool ProcessDummyModel(ItemBuildRequest item, RaceModelEntry model, string gamePath, string rel, string modPath,
        BuildReport report, Target source)
    {
        var label = $"{model.RaceGender.DisplayName} model";
        if (item.Materials.Count == 0)
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Model, label, gamePath,
                "a generated model needs at least one material — each becomes an empty mesh part", source);
            return false;
        }

        if (!item.DummyBases.TryGetValue(model.RaceGender.RaceCode, out var vanilla))
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Model, label, gamePath,
                "no vanilla model found to copy the skeleton from", source);
            return false;
        }

        var materialNames = item.Materials
            .Select(m => $"{MaterialNaming.SanitizeFileName(item.Subject.MaterialNameFor(m.Name, MaterialRaceOf(item, model)))}.mtrl")
            .ToList();

        try
        {
            File.WriteAllBytes(LocalPath(modPath, rel), DummyModelBuilder.Build(vanilla, materialNames));
        }
        catch (Exception ex)
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Model, label, gamePath, $"{ex.GetType().Name}: {ex.Message}", source);
            return false;
        }

        report.Add(BuildOutcome.Ok, BuildCategory.Model, label, gamePath,
            $"generated: vanilla skeleton with {materialNames.Count} empty mesh part(s)", source);
        return true;
    }

    /// <summary>
    /// The race a model's materials are looked up under: not always its own, since the game shares
    /// materials per gender (gear) and per race group (features). Resolved before the build started.
    /// </summary>
    private static RaceGender MaterialRaceOf(ItemBuildRequest item, RaceModelEntry model)
        => item.MaterialRaceByModel.TryGetValue(model.RaceGender.RaceCode, out var race) ? race : model.RaceGender;

    /// <summary>
    /// Converts a single source image and writes it at its game path (see <see cref="WriteTexture"/>). Returns
    /// the game path the material points at, null when it failed.
    /// </summary>
    private string? ProcessSingleTexture(MaterialSetup mat, TextureSlot tex, string textureName, string gamePath, string rel, string modPath,
        BuildReport report, Target source)
    {
        bool madeMask = BuildPaths.MadeMask(tex);   // its maps are checked as it is made
        if (!madeMask && string.IsNullOrWhiteSpace(tex.SourcePath))
        {
            report.Add(BuildOutcome.Skipped, BuildCategory.Texture, textureName, gamePath, "no local file set", source);
            return null;
        }

        if (BuildPaths.Missing(tex))
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Texture, textureName, gamePath, $"file not found ({tex.SourcePath})", source);
            return null;
        }

        if (AlphaNormal.SourceOf(tex, _req.CacheDirectory, out var alphaError, out var note, mat.ShaderType, OpacityScale(mat)) is not { } sourcePath)
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Texture, textureName, gamePath, alphaError, source);
            return null;
        }

        if (!ConvertTexture(sourcePath, tex.Compression, UsesFor(mat, tex), textureName, out var texData, out var error, out var detail))
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Texture, textureName, gamePath, error, source);
            return null;
        }
        if (tex.UseAlphaOverlay)
            detail = GameNormal.ReadsBlueAsOpacity(mat.ShaderType) && tex.Type == TextureType.Normal
                ? $"{Path.GetFileName(tex.SourcePath)} with opacity from {Path.GetFileName(tex.AlphaSourcePath)} in its blue channel{(note.Length > 0 ? $" ({note})" : string.Empty)}: {detail}"
                : $"{Path.GetFileName(tex.SourcePath)} with alpha from {Path.GetFileName(tex.AlphaSourcePath)}: {detail}";
        else if (tex.UseDiffuseNormal)
            detail = $"{MadeNormalNote(tex, mat.ShaderType)}: {detail}";
        else if (note.Length > 0)
            detail = $"{note}: {detail}";

        return WriteTexture(texData, tex.Option, textureName, gamePath, rel, modPath, detail, report, source);
    }

    /// <summary>What a normal made from a diffuse was made of: a hair's base normal with its alpha, else the diffuse (and a hair's alpha map).</summary>
    internal static string MadeNormalNote(TextureSlot tex, ShaderType shader)
    {
        bool hair = shader == ShaderType.Hair;
        var alpha = hair && !string.IsNullOrWhiteSpace(tex.AlphaSourcePath) ? Path.GetFileName(tex.AlphaSourcePath) : null;
        if (hair && !string.IsNullOrWhiteSpace(tex.NormalSourcePath))
            return $"{Path.GetFileName(tex.NormalSourcePath)} with the alpha of {alpha ?? Path.GetFileName(tex.SourcePath)}";
        return $"normal made from {Path.GetFileName(tex.SourcePath)}{(alpha == null ? string.Empty : $" with the alpha of {alpha}")}";
    }

    /// <summary>
    /// The textures written so far, by their bytes: the file of the first, its place, game path and name. A
    /// texture the same as one of them is not written again: its own game path is pointed at that file.
    /// </summary>
    private readonly Dictionary<string, (string Place, string GamePath, string Rel, string Name)> _writtenTextures = new(StringComparer.Ordinal);

    /// <summary>
    /// Writes a texture at its game path and puts it in its place, or, when the pack already has the same bytes
    /// written where this one would be loaded too (the default files, or the same option), points this game path
    /// at that file instead. The material keeps its own game path either way, so one slot's file can be replaced
    /// later without changing the other. Returns the game path the material points at.
    /// </summary>
    private string WriteTexture(byte[] texData, string? option, string textureName, string gamePath, string rel, string modPath,
        string detail, BuildReport report, Target source)
    {
        var place = Known(option);
        var key = Convert.ToHexString(SHA256.HashData(texData));
        if (_writtenTextures.TryGetValue(key, out var earlier) && (earlier.Place.Length == 0 || earlier.Place == place)
            && !PathNormalizer.SameGamePath(earlier.GamePath, gamePath))
        {
            Place(place, gamePath, earlier.Rel);
            report.Add(BuildOutcome.Ok, BuildCategory.Texture, textureName, gamePath, $"same as {earlier.Name} — shares its file", source);
            return gamePath;
        }

        File.WriteAllBytes(LocalPath(modPath, rel), texData);
        Place(place, gamePath, rel);
        report.Add(BuildOutcome.Ok, BuildCategory.Texture, textureName, gamePath, detail, source);
        // The default files' copy serves every later one; an option's only that option's.
        if (!_writtenTextures.TryGetValue(key, out earlier) || earlier.Place.Length > 0 && place.Length == 0)
            _writtenTextures[key] = (place, gamePath, rel, textureName);
        return gamePath;
    }

    /// <summary>The template a material is made from, when it is a bundled preset; read once per material.</summary>
    private MtrlInfo? PresetTemplate(MaterialSetup mat)
    {
        if (!_presetTemplates.TryGetValue(mat, out var template))
        {
            var presetPath = MaterialPresetLibrary.FindPresetPath(mat);
            var full = presetPath != null ? Path.Combine(_req.PluginDirectory, presetPath) : null;
            try
            {
                template = full != null && File.Exists(full) ? MtrlReader.Read(File.ReadAllBytes(full)) : null;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or ArgumentException)
            {
                template = null;
            }
            _presetTemplates[mat] = template;
        }
        return template;
    }

    /// <summary>
    /// What an opacity in the normal's blue is multiplied by: a Translucent material divides it by its
    /// alpha cutoff, so it is written times the cutoff to show as it is; anything else takes it as it is.
    /// </summary>
    private float OpacityScale(MaterialSetup mat)
        => PresetChecks.OpacityScale(mat.Translucent, mat.Translucent ? PresetTemplate(mat) : null);

    /// <summary>
    /// How a material reads a slot's texture, for Auto's check: from its bundled preset when it has
    /// one. One cloned from the game's material is only found per mesh slot later, so it is checked
    /// as its shader reads textures, with any opacity channel taken as a cut-out.
    /// </summary>
    private IReadOnlyList<TextureUse> UsesFor(MaterialSetup mat, TextureSlot tex)
    {
        if (tex.Compression != TextureCompression.Auto)
            return Array.Empty<TextureUse>();
        return AutoCompression.UsesFor(tex.Type, mat.ShaderType, PresetTemplate(mat), mat.Translucent);
    }

    /// <summary>Converts one image as <see cref="ConvertTexture(string, TextureCompression, string, out byte[], out string, out bool)"/> does, or picks its format first for Auto; <paramref name="detail"/> is its report line.</summary>
    private bool ConvertTexture(string sourcePath, TextureCompression compression, IReadOnlyList<TextureUse> uses, string label,
        out byte[] texData, out string error, out string detail)
    {
        if (TextureSources.SizeProblem(ImageFileCache.ReadHeader(sourcePath)) is { Length: > 0 } size)
        {
            texData = Array.Empty<byte>();
            error   = size;
            detail  = string.Empty;
            return false;
        }
        if (compression == TextureCompression.Auto && !TextureSources.IsTex(sourcePath))
            return AutoTexture(sourcePath, uses, label, out texData, out error, out detail);

        bool ok = ConvertTexture(sourcePath, compression, label, out texData, out error, out bool cached);
        detail = ok ? Describe(Path.GetFileName(sourcePath), compression, cached) : string.Empty;
        return ok;
    }

    /// <summary>
    /// Auto: Penumbra encodes the image and the check Optimize textures uses decides whether the
    /// compressed texture is written, or the uncompressed one (see <see cref="AutoCompression"/>).
    /// Cached like any conversion, under how the texture is read as well. Without Penumbra, or when it
    /// can't convert the image, the texture is written uncompressed, which loses nothing.
    /// </summary>
    private bool AutoTexture(string sourcePath, IReadOnlyList<TextureUse> uses, string label, out byte[] texData, out string error, out string detail)
    {
        var name = Path.GetFileName(sourcePath);
        string Uncompressed(string why, out byte[] plain, out string failure)
        {
            if (!ConvertTexture(sourcePath, TextureCompression.None, label, out plain, out failure, out bool reused))
                return string.Empty;
            return $"{name}, uncompressed (Auto: {why}){(reused ? " (unchanged, reused)" : string.Empty)}";
        }

        if (_req.CheckTexture is not { } convert)
        {
            detail = Uncompressed("Penumbra isn't available to check compression", out texData, out error);
            return detail.Length > 0;
        }

        var key = TextureCache.KeyFor(sourcePath, TextureCompression.Auto, AutoCompression.KeyOf(uses));
        if (_textures.Get(key) is { } hit)
        {
            texData = hit;
            error   = string.Empty;
            detail  = AutoCompression.Describe(name, AutoCompression.FormatOf(hit), AutoCompression.KeptReason(hit), " (unchanged, reused)");
            return true;
        }

        string? decoded = null;
        try
        {
            var input = sourcePath;
            if (TextureSources.NeedsDecoding(sourcePath))
            {
                decoded = TextureSources.DecodeToPng(sourcePath, out error);
                if (decoded == null)
                {
                    texData = Array.Empty<byte>();
                    detail  = string.Empty;
                    return false;
                }
                input = decoded;
            }

            _job.Report(new BuildProgress(_done - 1, _total, $"{label} — compressing and checking"));
            var result = AutoCompression.Encode(input, uses, convert, _ct);
            texData = result.Tex;
            error   = string.Empty;
            detail  = AutoCompression.Describe(name, result.Format, result.Kept, string.Empty);
            _textures.Store(key, texData);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            StudioServices.Log.Information("[Studio] Penumbra did not encode {0} for Auto ({1}); writing it uncompressed", sourcePath, ex.Message);
            detail = Uncompressed($"Penumbra couldn't encode it: {ex.Message}", out texData, out error);
            return detail.Length > 0;
        }
        finally
        {
            if (decoded != null)
            {
                try { File.Delete(decoded); } catch (Exception) { /* harmless */ }
            }
        }
    }

    /// <summary>
    /// Converts one image, reusing the result of a previous build where the file and the settings
    /// are unchanged. Compressing is the slowest thing a build does \u2014 BC7 on a 4096\u00d74096 image runs
    /// the better part of a minute across every core \u2014 so the progress line carries a percentage
    /// while it works, and the cache means only new or edited images pay for it again.
    ///
    /// A .tex (or .atex) is already in the game's format and is taken as it is. A TGA is decoded to a
    /// PNG first, since neither converter reads TGA itself.
    /// </summary>
    private bool ConvertTexture(string sourcePath, TextureCompression compression, string label,
        out byte[] texData, out string error, out bool cached)
    {
        cached = false;
        if (TextureSources.IsTex(sourcePath))
        {
            texData = Array.Empty<byte>();
            if (!Resources.TexHeader.TryRead(sourcePath, out _))
            {
                error = "not a valid .tex file";
                return false;
            }
            texData = File.ReadAllBytes(sourcePath);
            error   = string.Empty;
            return true;
        }

        // Penumbra and this plugin's own encoder do not produce the same bytes, so which one made an
        // entry is part of what identifies it.
        bool native = _req.ConvertTexture != null && compression != TextureCompression.None;
        var key = TextureCache.KeyFor(sourcePath, compression, native ? "penumbra" : "managed");
        if (_textures.Get(key) is { } hit)
        {
            texData = hit;
            error   = string.Empty;
            cached  = true;
            return true;
        }

        string? decoded = null;
        try
        {
            var input = sourcePath;
            if (TextureSources.NeedsDecoding(sourcePath))
            {
                decoded = TextureSources.DecodeToPng(sourcePath, out error);
                if (decoded == null)
                {
                    texData = Array.Empty<byte>();
                    return false;
                }
                input = decoded;
            }

            if (native)
            {
                _job.Report(new BuildProgress(_done - 1, _total, $"{label} \u2014 compressing"));
                var scratch = Path.Combine(Path.GetTempPath(), $"instant-edit-{Guid.NewGuid():N}.tex");
                try
                {
                    var failure = _req.ConvertTexture!(input, compression, scratch, _ct);
                    if (failure == null)
                    {
                        texData = File.ReadAllBytes(scratch);
                        error   = string.Empty;
                        _textures.Store(key, texData);
                        return true;
                    }

                    // Not fatal: the encoder bundled here can do the same job, only slower.
                    StudioServices.Log.Information("[Studio] Penumbra did not convert {0} ({1}); compressing it here instead", sourcePath, failure);
                }
                finally
                {
                    try { File.Delete(scratch); } catch (Exception) { /* a temp file that outlives us is harmless */ }
                }
            }

            var progress = new Progress<float>(fraction =>
                _job.Report(new BuildProgress(_done - 1, _total, $"{label} \u2014 compressing {fraction:P0}")));

            if (!TextureConverter.Convert(input, compression, out texData, out error, compression == TextureCompression.None ? null : progress))
                return false;

            _textures.Store(key, texData);
            return true;
        }
        finally
        {
            if (decoded != null)
            {
                try { File.Delete(decoded); } catch (Exception) { /* harmless */ }
            }
        }
    }

    /// <summary>The report line for a converted texture: where it came from, how it was written.</summary>
    private static string Describe(string sourceName, TextureCompression compression, bool cached)
    {
        if (TextureSources.IsTex(sourceName))
            return $"{sourceName}, copied unchanged";

        var format = compression switch
        {
            TextureCompression.Bc7 => ", BC7",
            TextureCompression.Bc3 => ", BC3",
            TextureCompression.Bc5 => ", BC5",
            _                      => string.Empty,
        };
        return $"{sourceName}{format}{(cached ? " (unchanged, reused)" : string.Empty)}";
    }

    /// <summary>
    /// Fills a texture slot's placeholder: a generated square of one colour — see
    /// <see cref="DummyTextureLibrary"/>. Returns true on success.
    /// </summary>
    private string? ProcessDummyTexture(TextureSlot tex, string textureName, string gamePath, string rel, string modPath,
        BuildReport report, Target source)
    {
        var option = DummyTextureLibrary.Resolve(tex.Type, tex.DummyPreset);
        var compression = TextureCompressionInfo.ForPlaceholder(tex.Compression);
        var dummyKey = BuildPaths.PlaceholderKey(tex);
        var texData = _textures.Get(dummyKey);
        string error = string.Empty;
        if (texData == null && TextureConverter.CreateDummy(option, compression, out texData, out error))
            _textures.Store(dummyKey, texData);

        if (texData == null)
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Texture, textureName, gamePath, error, source);
            return null;
        }

        return WriteTexture(texData, tex.Option, textureName, gamePath, rel, modPath,
            $"{option.Label.ToLowerInvariant()} {DummyTextureLibrary.Size}x{DummyTextureLibrary.Size} dummy", report, source);
    }

    /// <summary>
    /// Converts every image in the slot's folder into a variant of the texture, each into the option
    /// of the slot's group made for its name. Returns true when at least one variant was added.
    /// </summary>
    private bool ProcessVariantFolder(MaterialSetup mat, TextureSlot tex, string textureName, string gamePath,
        string modPath, BuildReport report, Target source, CancellationToken ct)
    {
        var images = TextureSources.VariantImages(tex);
        var (group, placeOf) = VariantPlaces(tex.VariantGroup, images);
        if (group == null)
        {
            Step(textureName);
            report.Add(BuildOutcome.Failed, BuildCategory.Variant, textureName, gamePath, "option group no longer exists; pick another", source);
            return false;
        }
        if (images.Count == 0)
        {
            Step(textureName);
            report.Add(BuildOutcome.Failed, BuildCategory.Variant, textureName, gamePath,
                tex.VariantPaths.Count == 0 && !Directory.Exists(tex.SourcePath) ? "no variant files set" : "no variant image files found", source);
            return false;
        }

        int added = 0;

        foreach (var imagePath in images)
        {
            ct.ThrowIfCancellationRequested();
            var imageName = Path.GetFileName(imagePath);
            Step($"{textureName} ← {imageName}");

            if (placeOf(imagePath) is not { } place)
            {
                report.Add(BuildOutcome.Skipped, BuildCategory.Variant, $"{textureName} / {imageName}", gamePath, $"{group.Name} has no option for it", source);
                continue;
            }
            if (!ConvertTexture(imagePath, tex.Compression, UsesFor(mat, tex), $"{textureName} \u2190 {imageName}", out var texData, out var error, out _))
            {
                report.Add(BuildOutcome.Failed, BuildCategory.Variant, $"{textureName} / {imageName}", gamePath, error, source);
                continue;
            }

            var stem = MaterialNaming.SanitizeFileName(Path.GetFileNameWithoutExtension(imagePath));
            var variantRelPath = _paths.VariantFiles.Claim("variants", $"{MaterialNaming.SanitizeFileName(textureName)}_{stem}", ".tex");
            var variantPath = Path.Combine(modPath, variantRelPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(variantPath)!);
            File.WriteAllBytes(variantPath, texData);

            Place(place, gamePath, variantRelPath);
            added++;
            report.Add(BuildOutcome.Ok, BuildCategory.Variant, $"{textureName} / {imageName}", gamePath,
                $"→ {variantRelPath} · {group.Name}", source);
        }

        if (added == 0)
        {
            report.Add(BuildOutcome.Failed, BuildCategory.Variant, textureName, gamePath, "no variants could be converted", source);
            return false;
        }
        return true;
    }
}
