using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using InstantEdit.Models;
using InstantEdit.Services.Physics;
using InstantEdit.Services.Skeletons;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModMetadata;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// Where a hair skeleton's inputs come from: game files, the skeleton writer, the <c>j_kao</c> of a
/// template, and the hair skeleton IDs the library's other mods use. <paramref name="BodyRest"/> gives a
/// race's body bones at rest in model space, from the game's base skeleton, or null when it can't be read.
/// </summary>
internal sealed record HairSkeletonSources(
    Func<string, byte[]?> GameFile,
    Func<string, bool> GameFileExists,
    Func<byte[], ImmutableArray<SkeletonBone>, byte[]> Write,
    Func<byte[], SkeletonBone> TemplateKao,
    Func<IReadOnlySet<int>> TakenIds,
    Random Random,
    Func<int, IReadOnlyDictionary<string, PhysicsFrame>?>? BodyRest = null);

/// <summary>Your character's body, measured for the hair physics of your gender-race.</summary>
internal sealed record HairPlayerBody(int GenderRace, PhysicsBody Body, PhysicsSkeleton Skeleton, PhysicsBodyShape? Shape = null);

/// <summary>One race's skeleton and physics files at their game paths; the mod holds them under <see cref="HairSkeletonFiles.ContentPath"/>.</summary>
internal sealed record HairSkeletonFile(int GenderRace, string GamePath, byte[] Bytes, string PhysicsPath, byte[] Physics);

/// <summary>
/// The skeleton files of a hair model (mod-relative, <c>/</c> separators) for every race it is used for.
/// <paramref name="PreviousIds"/> are the IDs the plan moves away from: the recorded one when another mod
/// uses it, and those of an earlier move that didn't finish.
/// <paramref name="ChainKinds"/> maps each physics chain's first bone to its kind, for the record.
/// <paramref name="PhysicsKept"/>: some race keeps the physics file the mod had (<see cref="HairSkeletonRequest.KeepPhysics"/>).
/// <paramref name="NodeRadii"/> are the sizes of the chains' nodes, for the record (<see cref="ManagedHairSkeleton.NodeRadii"/>).
/// </summary>
internal sealed record HairSkeletonPlan(
    string Model, int SkeletonId, IReadOnlyList<HairSkeletonFile> Files, IReadOnlyList<string> Notes,
    IReadOnlyList<int>? PreviousIds = null, IReadOnlyDictionary<string, string>? ChainKinds = null, bool PhysicsKept = false,
    IReadOnlyDictionary<string, float[]>? NodeRadii = null);

/// <summary>
/// A mod's custom hair skeleton for one model file: one <c>.sklb</c> and one <c>.phyb</c> per race the
/// model is used as hair for, mapped in the options that use it for that race, with the hair EST entries
/// naming it. Every skeleton ID belongs to one (mod, model), so its keys and files are this plugin's to
/// change; keys of other skeleton IDs are never touched.
/// </summary>
internal static partial class HairSkeletonFiles
{
    // Player gender-race codes: 101 (c0101) to 1801 (c1801).
    private static readonly int[] PlayerRaces = Enumerable.Range(1, 18).Select(code => code * 100 + 1).ToArray();

    [GeneratedRegex(@"^chara/human/c([0-9]{4})/skeleton/hair/h([0-9]{4})/(skl_c\1h\2\.sklb|phy_c\1h\2\.phyb)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SkeletonKey();

    private static string RaceLabel(int genderRace) => $"c{genderRace:D4}";

    /// <summary>
    /// The mod-relative file a skeleton or physics game path is written to: the game path with a short hash
    /// of the bytes before the extension (<c>phy_c0801h4321.1a2b3c4d.phyb</c>). The game keeps every skeleton
    /// and physics file it loaded by path, also through a redraw, so a file rewritten under its old name
    /// keeps drawing the old copy; a name for each content never does.
    /// </summary>
    internal static string ContentPath(string gamePath, byte[] bytes)
    {
        var extension = Path.GetExtension(gamePath);
        return $"{gamePath[..^extension.Length]}.{Convert.ToHexStringLower(SHA256.HashData(bytes).AsSpan(0, 4))}{extension}";
    }

    /// <summary>The file the mod maps at <paramref name="gamePath"/> in any container, else the game path itself.</summary>
    private static string MappedFile(JsonObject meta, string gamePath) => MappedFileOrNull(meta, gamePath) ?? gamePath;

    /// <summary>The file the mod maps at <paramref name="gamePath"/> in any container, or null when none maps it.</summary>
    private static string? MappedFileOrNull(JsonObject meta, string gamePath)
        => EstEntryService.EstContainers(meta)
            .SelectMany(container => container.Data["Files"] as JsonObject ?? new JsonObject())
            .Where(pair => string.Equals(PathRules.NormalizeGamePath(pair.Key), gamePath, StringComparison.OrdinalIgnoreCase))
            .Select(pair => JsonString(pair.Value))
            .FirstOrDefault(value => !string.IsNullOrEmpty(value));

    /// <summary>
    /// The warning for a model no option maps yet (a variant saved without Penumbra setup), which gets
    /// no hair skeleton; null when <see cref="Prepare"/> should run.
    /// </summary>
    public static string? UnmappedNote(JsonObject meta, string modelRelativePath)
        => EstEntryService.MapsModel(meta, modelRelativePath)
            ? null
            : $"No Penumbra option uses {Path.GetFileName(PathRules.NormalizeGamePath(modelRelativePath))} yet, so no hair skeleton was built.";

    /// <summary>
    /// Build the skeleton and physics files for every race the model is used as hair for, under the ID the
    /// store holds for the model, or a new free one when there is none or another mod now uses it. Throws
    /// <see cref="InvalidDataException"/> when the model is used as no hair, or not for the rig's race.
    /// <paramref name="player"/>'s body shapes the physics of its own race only.
    /// </summary>
    public static HairSkeletonPlan Prepare(
        HairSkeletonRequest rig,
        string modFolder,
        string modDirectory,
        string modelRelativePath,
        HairSkeletonSources sources,
        HairSkeletonStore store,
        HairPlayerBody? player = null)
    {
        var model = PathRules.NormalizeGamePath(modelRelativePath);
        var modelName = Path.GetFileName(model);
        var meta = LoadV4ModMetadata(modFolder);
        var races = Races(meta, model);
        if (races.Count == 0)
            throw new InvalidDataException($"No Penumbra option uses {modelName} as a hair model, so it can't get a hair skeleton.");
        if (EstEntryService.EstRaceCode(rig.Race) is not { } rigRace || !races.Contains(rigRace))
            throw new InvalidDataException(
                $"The hair rig is built for {rig.Race}, but {modelName} is used for {string.Join(", ", races.Select(RaceLabel))}.");

        var table = EstTable.Parse(sources.GameFile(EstTable.GamePath(EstSlot.Hair))
            ?? throw new InvalidDataException("The game's hair EST table could not be read."));
        // The library scan leaves this mod out, so a recorded ID it names is another mod's too. A new ID
        // also avoids the IDs this mod's own options use.
        var record = Record(store.Load(), EstEntryService.EstModKey(modFolder, modDirectory), model, modFolder);
        var recorded = record?.SkeletonId;
        // Without a record the mod's physics isn't known to be this plugin's, and a new ID would leave it unused.
        if (rig.KeepPhysics == true && record is null)
            throw new InvalidDataException(NoPhysicsYet);
        var taken = sources.TakenIds();
        var notes = new List<string>();
        // A move an earlier export didn't finish still takes back its old IDs; the first one's physics is the one tuned.
        var previousIds = new List<int>(record?.MovingFrom ?? []);
        var tuningId = record?.MovingFrom is [var first, ..] ? first : recorded;
        int id;
        if (recorded is { } kept && !taken.Contains(kept))
            id = kept;
        else
        {
            id = HairSkeletonIds.Pick(HairSkeletonIds.Vanilla(table).Union(taken).Union(HairSkeletonIds.InModFile(meta)).ToHashSet(),
                sources.Random);
            if (recorded is { } clashed)
            {
                previousIds.Add(clashed);
                notes.Add($"Hair skeleton h{clashed:D4} is also used by another mod, so this export moved it to h{id:D4}.");
            }
        }
        previousIds = previousIds.Where(previous => previous != id).Distinct().ToList();

        var files = new List<HairSkeletonFile>();
        var physicsKept = false;
        // The physics builder's notes, each with the races it was made for.
        var raceNotes = new OrderedDictionary<string, List<string>>(StringComparer.Ordinal);
        var radii = new Dictionary<string, float[]>(StringComparer.Ordinal);
        foreach (var race in races)
        {
            var label = RaceLabel(race);
            if (HairSkeletonIds.TemplateId(table, (ushort)race, sources.GameFileExists) is not { } templateId)
            {
                notes.Add($"No vanilla hair skeleton was found for {label}, so its current skeleton was kept.");
                continue;
            }
            var templatePath = ModelSkeletonPaths.PartialPath(label, EstSlot.Hair, templateId);
            var template = sources.GameFile(templatePath)
                ?? throw new InvalidDataException($"The game's hair skeleton {templatePath} could not be read.");
            var bones = HairSkeletonLayout.Bones(rig, sources.TemplateKao(template));
            var physicsPath = HairPhysicsBuilder.PhysicsPath(race, id);
            // Only the recorded ID's physics is the user's to keep, also when the ID moves; a first ID starts from the presets.
            var previous = rig.KeepPhysics == true ? KeptPhysicsFile(meta, modFolder, record!, race)
                : tuningId is { } own ? ReadPhysicsFile(modFolder, MappedFile(meta, HairPhysicsBuilder.PhysicsPath(race, own))) : default;
            var physics = rig.KeepPhysics == true && KeptPhysics(rig, label, previous, raceNotes) is { } ownPhysics
                ? ownPhysics
                : Physics(rig, bones, race, sources, previous, record, player?.GenderRace == race ? player : null, notes, raceNotes, radii);
            if (ReferenceEquals(physics, previous.Bytes))
            {
                // A kept file still has the sizes recorded for it.
                physicsKept = true;
                foreach (var (key, nodes) in record?.NodeRadii ?? new Dictionary<string, float[]>())
                    if (key.StartsWith(label + "/", StringComparison.Ordinal))
                        radii[key] = nodes;
            }
            files.Add(new HairSkeletonFile(race, ModelSkeletonPaths.PartialPath(label, EstSlot.Hair, id),
                sources.Write(template, bones), physicsPath, physics));
        }
        // An empty plan would only take back the model's EST entries.
        if (files.Count == 0)
            throw new InvalidDataException("None of the races using this model have a vanilla hair skeleton.");
        // A note the same for several races is said once, naming them all.
        notes.AddRange(raceNotes.Select(pair => $"{string.Join(", ", pair.Value)}: {pair.Key}"));
        var kinds = (rig.Chains ?? []).ToDictionary(chain => chain.Bones![0], chain => chain.Kind!, StringComparer.Ordinal);
        return new HairSkeletonPlan(model, id, files, notes, previousIds.Count > 0 ? previousIds : null, kinds, physicsKept, radii);
    }

    /// <summary>
    /// The physics file the mod maps for the race under the record's IDs, an unfinished move's old ones first;
    /// no bytes when it maps none (the race gets the presets), and <c>Unreadable</c> when a mapped file can't be
    /// read for any reason (missing, locked, outside the mod), so the export stops instead of replacing it.
    /// </summary>
    private static (byte[]? Bytes, bool Unreadable) KeptPhysicsFile(JsonObject meta, string modFolder, ManagedHairSkeleton record, int race)
    {
        var mapped = (record.MovingFrom ?? []).Append(record.SkeletonId)
            .Select(id => MappedFileOrNull(meta, HairPhysicsBuilder.PhysicsPath(race, id)))
            .FirstOrDefault(file => file is not null);
        if (mapped is null)
            return default;
        var read = ReadPhysicsFile(modFolder, mapped);
        return read.Bytes is null ? (null, true) : read;
    }

    /// <summary>
    /// The race's physics file as the mod has it, for a rig that keeps its physics; null when the mod has none
    /// yet, so the race gets the presets. A file that exists but can't be read stops the export rather than be
    /// replaced. Rig chain bones the kept file simulates nowhere go to <paramref name="raceNotes"/>.
    /// </summary>
    private static byte[]? KeptPhysics(HairSkeletonRequest rig, string label, (byte[]? Bytes, bool Unreadable) previous,
        OrderedDictionary<string, List<string>> raceNotes)
    {
        if (previous.Unreadable)
            throw new InvalidDataException($"The hair physics for {label} can't be read, so it can't be kept.");
        if (previous.Bytes is not { } bytes)
            return null;
        // A file this plugin can't parse may still load in game, so it is kept as it is, without a note.
        if (ParsePhysics(bytes) is { } kept)
        {
            var simulated = kept.Simulators.SelectMany(simulator => simulator.Chains).SelectMany(chain => chain.Nodes)
                .Select(node => node.Bone.Text).ToHashSet(StringComparer.Ordinal);
            var missing = (rig.Chains ?? []).SelectMany(chain => chain.Bones!).Where(bone => !simulated.Contains(bone)).ToList();
            if (missing.Count > 0)
            {
                var note = $"The kept physics file is missing {string.Join(", ", missing)}.";
                if (!raceNotes.TryGetValue(note, out var labels))
                    raceNotes.Add(note, labels = []);
                labels.Add(label);
            }
        }
        return bytes;
    }

    /// <summary>The refusal of a kept skeleton (<see cref="HairSkeletonRequest.KeepSkeleton"/>) for a hair the mod has none for.</summary>
    public const string NoSkeletonYet = "This hair has no custom skeleton in the mod yet. Tick Builds a custom hair skeleton.";

    /// <summary>The refusal of a kept skeleton for an export into a new variant option, which maps no skeleton yet.</summary>
    public const string NewOptionNeedsSkeleton = "A new option needs its own hair skeleton. Tick Builds a custom hair skeleton.";

    /// <summary>The refusal of a kept skeleton while the record still names the IDs of a move an export didn't finish.</summary>
    public const string UnfinishedMove = "The last export of this hair didn't finish. Tick Builds a custom hair skeleton.";

    /// <summary>The refusal of kept physics (<see cref="HairSkeletonRequest.KeepPhysics"/>) for a hair without a record.</summary>
    public const string NoPhysicsYet = "This hair has no physics from Instant Edit in the mod yet. Tick Builds custom physics.";

    /// <summary>
    /// Why the mod's hair skeleton can't carry the rig's weighted bones, or null when it can: every option that
    /// uses the model as hair, for every race, maps the recorded ID's skeleton, and each of those files has every
    /// one of <see cref="HairSkeletonRequest.WeightedBones"/>. <paramref name="boneNames"/> reads a skeleton
    /// file's bones, null when it can't. Only reads; races are checked in ascending order and the first problem is said.
    /// </summary>
    internal static string? KeptSkeletonIssue(HairSkeletonRequest rig, string modFolder, string modDirectory,
        string modelRelativePath, HairSkeletonStore store, Func<byte[], IReadOnlyCollection<string>?> boneNames)
    {
        const string Tick = "Tick Builds a custom hair skeleton.";
        var model = PathRules.NormalizeGamePath(modelRelativePath);
        var meta = LoadV4ModMetadata(modFolder);
        if (Record(store.Load(), EstEntryService.EstModKey(modFolder, modDirectory), model, modFolder) is not { } record)
            return NoSkeletonYet;
        // An unfinished move may have taken back the EST entries already, so only a rebuild repairs it.
        if (record.MovingFrom is { Count: > 0 })
            return UnfinishedMove;
        var containers = EstEntryService.EstContainers(meta).ToDictionary(container => container.Key, StringComparer.Ordinal);
        // A file mapped in several options is read once.
        var names = new Dictionary<string, IReadOnlyCollection<string>?>(StringComparer.OrdinalIgnoreCase);
        foreach (var use in EstEntryService.HairUses(meta, model).OrderBy(use => use.GenderRace))
        {
            var label = RaceLabel(use.GenderRace);
            var gamePath = ModelSkeletonPaths.PartialPath(label, EstSlot.Hair, record.SkeletonId);
            var relative = (containers.GetValueOrDefault(use.Container)?.Data["Files"] as JsonObject ?? new JsonObject())
                .Where(pair => string.Equals(PathRules.NormalizeGamePath(pair.Key), gamePath, StringComparison.OrdinalIgnoreCase))
                .Select(pair => JsonString(pair.Value))
                .FirstOrDefault(value => !string.IsNullOrEmpty(value));
            if (relative is null || ReadModFile(modFolder, relative) is not { } bytes)
                return $"{label} has no custom hair skeleton yet. {Tick}";
            if (!names.TryGetValue(relative, out var bones))
                names[relative] = bones = boneNames(bytes);
            if (bones is null)
                return $"The hair skeleton for {label} can't be read. {Tick}";
            var missing = rig.WeightedBones!.Where(bone => !bones.Contains(bone)).ToList();
            if (missing.Count > 0)
                return $"The hair skeleton for {label} is missing {string.Join(", ", missing)}. {Tick}";
        }
        return null;
    }

    /// <summary>The gender-race codes the model is used as hair for, in order.</summary>
    private static List<int> Races(JsonObject meta, string model)
        => EstEntryService.HairUses(meta, model).Select(use => use.GenderRace).Distinct().Order().ToList();

    /// <summary>The gender-race codes the mod uses the model as hair for, in order.</summary>
    public static IReadOnlyList<int> Races(string modFolder, string modelRelativePath)
        => Races(LoadV4ModMetadata(modFolder), PathRules.NormalizeGamePath(modelRelativePath));

    /// <summary>
    /// A race's hair physics: shapes from its h0182 physics, and the settings of chains the mod's file
    /// (<paramref name="previous"/>, written as <paramref name="record"/> says) already has. The body is
    /// <paramref name="player"/>'s when it is this race's, else the race's base skeleton at rest. The
    /// builder's notes go to <paramref name="raceNotes"/> with the race, its nodes' sizes to <paramref name="radii"/>.
    /// </summary>
    private static byte[] Physics(HairSkeletonRequest rig, ImmutableArray<SkeletonBone> bones, int race,
        HairSkeletonSources sources, (byte[]? Bytes, bool Unreadable) previous, ManagedHairSkeleton? record, HairPlayerBody? player,
        List<string> notes, OrderedDictionary<string, List<string>> raceNotes, Dictionary<string, float[]> radii)
    {
        var label = RaceLabel(race);
        var built = new List<string>();
        PhybFile? donor = null, tuned = null;
        HairBody? body = null;
        // Without chains the file turns physics off, so neither file is read.
        if (rig.Chains is { Count: > 0 })
        {
            donor = ParsePhysics(sources.GameFile(HairPhysicsPresets.DonorPath(race)));
            if (donor is null)
                notes.Add($"The game's hair physics h0182 for {label} could not be read, so that race's hair will have no collision.");
            tuned = ParsePhysics(previous.Bytes);
            if (previous.Unreadable || (previous.Bytes is not null && tuned is null))
                notes.Add($"The mod's hair physics for {label} could not be read, so every chain uses its preset.");
            if (player is not null)
            {
                body = HairBodyFit.Measured(player.GenderRace, player.Body, player.Skeleton, player.Shape, built);
                body = body with { Yoke = HairBodyFit.Yoke(player.Body, body.Rest, built) };
            }
            else if (sources.BodyRest is { } bodyRest)
            {
                if (bodyRest(race) is { } rest)
                    body = new HairBody(rest, [], []);
                else
                    notes.Add($"The game's body skeleton for {label} could not be read, so its back hair is not anchored to the back.");
            }
        }
        var recorded = record?.NodeRadii?.Where(pair => pair.Key.StartsWith(label + "/", StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key[(label.Length + 1)..], pair => pair.Value, StringComparer.Ordinal);
        var sizes = new Dictionary<string, float[]>(StringComparer.Ordinal);
        var file = HairPhysicsBuilder.Build(rig, bones, donor, tuned, record?.PhysicsVersion, built, record?.ChainKinds, body, recorded, sizes);
        foreach (var (bone, nodes) in sizes)
            radii[$"{label}/{bone}"] = nodes;
        foreach (var note in built)
        {
            if (!raceNotes.TryGetValue(note, out var labels))
                raceNotes.Add(note, labels = []);
            labels.Add(label);
        }
        return file.ToBytes();
    }

    /// <summary>
    /// A mod physics file's bytes, or null when it is missing, outside the mod or behind a reparse point;
    /// <c>Unreadable</c> when it exists but can't be read, so the export says it starts from the presets.
    /// </summary>
    private static (byte[]? Bytes, bool Unreadable) ReadPhysicsFile(string modFolder, string relativePath)
    {
        string path;
        try { path = Destination(modFolder, relativePath); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { return (null, false); }
        try { return (File.Exists(path) ? File.ReadAllBytes(path) : null, false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, true); }
    }

    /// <summary>A physics file, or null when there are no bytes or they don't parse.</summary>
    private static PhybFile? ParsePhysics(byte[]? bytes)
    {
        if (bytes is null)
            return null;
        try { return PhybFile.Parse(bytes); }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>
    /// Record the ID, write the plan's files into the mod, map each one in the options that use the
    /// model for its race (and nowhere else), delete the ID's files no option maps any more, and set
    /// the hair EST entries. A plan that moves off previous IDs first takes back those IDs' keys, files
    /// and EST entries; the record names those IDs until they are gone, so a failed move is finished by the
    /// next export. Returns the plan's notes, then the EST warnings.
    /// </summary>
    public static List<string> Apply(
        HairSkeletonPlan plan,
        string modFolder,
        string modDirectory,
        string modelRelativePath,
        HairSkeletonStore store,
        EstEntryStore estStore)
    {
        var model = PathRules.NormalizeGamePath(modelRelativePath);
        if (!string.Equals(plan.Model, model, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The hair skeleton plan was made for another model.", nameof(plan));
        // Each race's game paths with the files that hold them; every destination is checked before the first write.
        var built = plan.Files.ToDictionary(file => file.GenderRace, IReadOnlyDictionary<string, string> (file) =>
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [file.GamePath] = ContentPath(file.GamePath, file.Bytes),
                [file.PhysicsPath] = ContentPath(file.PhysicsPath, file.Physics),
            });
        var targets = plan.Files
            .SelectMany(file => new[]
            {
                (file.Bytes, Path: Destination(modFolder, built[file.GenderRace][file.GamePath])),
                (Bytes: file.Physics, Path: Destination(modFolder, built[file.GenderRace][file.PhysicsPath])),
            })
            .ToList();
        // Record the ID before the first write, so a step that fails later never orphans its keys and files.
        // Until the move is done, the record also names the previous IDs, and keeps the chain kinds of their physics.
        var modKey = EstEntryService.EstModKey(modFolder, modDirectory);
        var folder = FolderName(modFolder);
        var previousIds = (plan.PreviousIds ?? []).Where(moved => moved != plan.SkeletonId).Distinct().ToList();
        var stored = store.Load();
        // Both record files are read before the first write, so one that can't be read changes nothing.
        var estRecords = estStore.Load().ToList();
        var records = stored.Where(record => !Owns(record, modKey, model, modFolder)).ToList();
        // A record from before the folder was kept, whose ID this export leaves because another folder uses it:
        // when that is the one other folder with the mod's identifier, this is its copy, and the record is that folder's.
        string? original = null;
        var legacy = Record(stored, modKey, model, modFolder);
        if (legacy is { Folder: null or "" } && previousIds.Contains(legacy.SkeletonId) && (original = CopiedFrom(modFolder, modKey)) != null)
            records.Add(legacy with { Folder = original });
        records.Add(new ManagedHairSkeleton(modKey, model, plan.SkeletonId, previousIds.Count > 0 ? previousIds : null,
            legacy?.ChainKinds, folder, legacy?.PhysicsVersion, legacy?.NodeRadii));
        store.Save(records);
        foreach (var (bytes, path) in targets)
            WriteAtomic(path, bytes);

        var estCount = estRecords.Count;
        // The EST entries the original's skeleton ID got from before folders were kept are the original's too, so this copy
        // neither releases nor overwrites them.
        var estStamped = false;
        for (var i = 0; original != null && i < estRecords.Count; i++)
            if (estRecords[i] is { Folder: null or "" } est && est.Mod == modKey && est.Entry == legacy!.SkeletonId)
            {
                estRecords[i] = est with { Folder = original };
                estStamped = true;
            }
        JsonObject meta;
        // meta.json is read and written as one step under the gate Studio's writers take too.
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            meta = LoadV4ModMetadata(modFolder);
            var metaChanged = false;
            // The previous IDs belong to another mod now, or to a move that is being finished: none of their keys or EST entries stay.
            foreach (var previous in previousIds)
            {
                metaChanged |= Remap(meta, model, previous, NoFiles);
                metaChanged |= EstEntryService.ReleaseEstEntries(meta, modFolder, modKey, model, previous, [], estRecords);
            }
            metaChanged |= Remap(meta, model, plan.SkeletonId, built);
            // Races and options that dropped the model keep no EST entry naming the skeleton.
            metaChanged |= EstEntryService.ReleaseEstEntries(meta, modFolder, modKey, model, plan.SkeletonId, built.Keys, estRecords);
            // meta.json goes first, so a failed write never leaves an option mapping a deleted file.
            if (metaChanged)
            {
                TouchV4ModMetadata(meta);
                WriteJsonAtomic(Path.Combine(modFolder, "meta.json"), meta);
            }
        }
        if (estRecords.Count != estCount || estStamped)
            estStore.Save(estRecords);
        foreach (var old in previousIds)
            DeleteUnmapped(meta, modFolder, old);
        // The previous IDs are gone and the new physics written: the record names only the new ID, with its chain kinds.
        // Kept physics is still the file the record described, so its kinds and version stay.
        store.Save(store.Load().Where(record => !Owns(record, modKey, model, modFolder))
            .Append(new ManagedHairSkeleton(modKey, model, plan.SkeletonId,
                ChainKinds: plan.PhysicsKept ? legacy?.ChainKinds : plan.ChainKinds, Folder: folder,
                PhysicsVersion: plan.PhysicsKept ? legacy?.PhysicsVersion : HairPhysicsPresets.Version,
                NodeRadii: plan.NodeRadii)));
        DeleteUnmapped(meta, modFolder, plan.SkeletonId);

        var requests = plan.Files
            .Select(file => new EstEntryRequest { Slot = "Hair", Entry = plan.SkeletonId, Race = RaceLabel(file.GenderRace) })
            .ToList();
        var warnings = EstEntryService.UpdateEstEntries(modFolder, modDirectory, model, requests, estStore);
        return [.. plan.Notes, .. warnings];
    }

    /// <summary>
    /// Take back the model's hair skeleton: unmap and delete its files, take back its EST entries, and
    /// drop its record; the same for the old IDs of a move that didn't finish. Without a record nothing
    /// changes. Returns the EST warnings.
    /// </summary>
    public static List<string> Remove(
        string modFolder,
        string modDirectory,
        string modelRelativePath,
        HairSkeletonStore store,
        EstEntryStore estStore)
    {
        var model = PathRules.NormalizeGamePath(modelRelativePath);
        var modKey = EstEntryService.EstModKey(modFolder, modDirectory);
        var records = store.Load().ToList();
        if (Record(records, modKey, model, modFolder) is not { } record)
            return [];

        var ids = (record.MovingFrom ?? []).Prepend(record.SkeletonId).Distinct().ToList();
        var estRecords = estStore.Load().ToList();
        var estCount = estRecords.Count;
        JsonObject meta;
        // meta.json is read and written as one step under the gate Studio's writers take too.
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            meta = LoadV4ModMetadata(modFolder);
            var metaChanged = false;
            foreach (var id in ids)
            {
                metaChanged |= Remap(meta, model, id, NoFiles);
                metaChanged |= EstEntryService.ReleaseEstEntries(meta, modFolder, modKey, model, id, [], estRecords);
            }
            if (metaChanged)
            {
                TouchV4ModMetadata(meta);
                WriteJsonAtomic(Path.Combine(modFolder, "meta.json"), meta);
            }
        }
        if (estRecords.Count != estCount)
            estStore.Save(estRecords);
        foreach (var id in ids)
            DeleteUnmapped(meta, modFolder, id);

        var warnings = EstEntryService.UpdateEstEntries(modFolder, modDirectory, model, [], estStore);
        records.Remove(record);
        store.Save(records);
        return warnings;
    }

    private const string StateSchema = "instant-edit.hair-skeleton-state";

    /// <summary>What the record says of the physics files a hair skeleton state carries (<see cref="ManagedHairSkeleton"/>).</summary>
    private sealed record StatePhysics(
        IReadOnlyDictionary<string, string>? ChainKinds, int? PhysicsVersion, IReadOnlyDictionary<string, float[]>? NodeRadii);

    /// <summary>The skeleton ID of a hair skeleton or physics file key, or null for any other key.</summary>
    private static int? SkeletonKeyId(string key)
        => SkeletonKey().Match(PathRules.NormalizeGamePath(key)) is { Success: true } match
            ? int.Parse(match.Groups[2].Value)
            : null;

    /// <summary>
    /// The keys of the model's recorded skeleton ID in every option that uses the model, with the files
    /// they map and the ID, as a model backup carries them; no keys without a record, and null when the
    /// model is used as no hair. Keys of other IDs (a modder's own, another model's) are never part of it.
    /// A file mapped in several options carries its bytes once. What the record says of the physics goes with them
    /// (<see cref="StatePhysics"/>), so restoring doesn't take the sizes of a later export for these files'.
    /// </summary>
    public static JsonObject? CaptureState(string modFolder, string modDirectory, string modelRelativePath, HairSkeletonStore store)
    {
        var model = PathRules.NormalizeGamePath(modelRelativePath);
        var meta = LoadV4ModMetadata(modFolder);
        var users = UsingContainers(meta, model);
        if (users.Count == 0)
            return null;
        var record = Record(store.Load(), EstEntryService.EstModKey(modFolder, modDirectory), model, modFolder);
        var skeletonId = record?.SkeletonId;
        var entries = new JsonArray();
        var captured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var container in EstEntryService.EstContainers(meta).Where(container => users.Contains(container.Key)))
        {
            if (skeletonId is null || container.Data["Files"] is not JsonObject files)
                continue;
            foreach (var (key, value) in files)
            {
                if (SkeletonKeyId(key) != skeletonId || JsonString(value) is not { } relative)
                    continue;
                var data = captured.Add(PathRules.NormalizeGamePath(relative)) ? ReadModFile(modFolder, relative) : null;
                entries.Add(new JsonObject
                {
                    ["container"] = container.Key,
                    ["gamePath"] = key,
                    ["relativePath"] = relative,
                    ["data"] = data is null ? null : Convert.ToBase64String(data),
                });
            }
        }
        return new JsonObject
        {
            ["schema"] = StateSchema,
            ["version"] = 1,
            ["skeletonId"] = skeletonId,
            ["physics"] = record is null ? null
                : JsonSerializer.SerializeToNode(new StatePhysics(record.ChainKinds, record.PhysicsVersion, record.NodeRadii)),
            ["entries"] = entries,
        };
    }

    /// <summary>
    /// Put back the hair skeleton a model backup carries: in the options that use the model now, the
    /// keys of the recorded ID and of the state's ID make way for the state's keys; the state's files are
    /// written, the record follows the state's ID, and the previous ID's files no option maps any more
    /// are deleted. The old IDs of a move that didn't finish lose their keys in every option and their
    /// files (the backup's EST state puts back the EST entries). Keys of other IDs are never touched. An
    /// unreadable state changes nothing. Returns the warnings.
    /// </summary>
    public static List<string> RestoreState(
        string modFolder,
        string modDirectory,
        string modelRelativePath,
        JsonObject state,
        HairSkeletonStore store)
    {
        // meta.json is read and written as one step under the gate Studio's writers take too; the skeleton
        // files written in between are small.
        lock (Studio.Services.Project.ModFiles.Gate)
            return RestoreStateLocked(modFolder, modDirectory, modelRelativePath, state, store);
    }

    private static List<string> RestoreStateLocked(
        string modFolder,
        string modDirectory,
        string modelRelativePath,
        JsonObject state,
        HairSkeletonStore store)
    {
        if (ReadState(modFolder, state) is not { } read)
            return ["The backup's hair skeleton is unreadable, so it was not restored."];
        var (skeletonId, entries) = read;
        var model = PathRules.NormalizeGamePath(modelRelativePath);
        var meta = LoadV4ModMetadata(modFolder);
        var targets = UsingContainers(meta, model);
        var containers = EstEntryService.EstContainers(meta).Where(container => targets.Contains(container.Key))
            .ToDictionary(container => container.Key, StringComparer.Ordinal);
        var warnings = new List<string>();
        var kept = entries.Where(entry => targets.Contains(entry.Container)).ToList();
        if (kept.Count < entries.Count)
            warnings.Add("Some Penumbra options no longer use this model, so the backup's hair skeleton wasn't restored there.");
        var modKey = EstEntryService.EstModKey(modFolder, modDirectory);
        var records = store.Load().ToList();
        var record = Record(records, modKey, model, modFolder);
        var previous = record?.SkeletonId;
        var moving = (record?.MovingFrom ?? []).Where(id => id != skeletonId).ToList();
        int?[] ours = [previous, skeletonId, .. moving.Select(id => (int?)id)];

        // The files go first, so meta.json never maps one that isn't written yet.
        var data = entries.Where(entry => entry.Data is not null)
            .DistinctBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(entry => entry.Path, entry => entry.Data!, StringComparer.OrdinalIgnoreCase);
        foreach (var path in kept.Select(entry => entry.Path).Distinct(StringComparer.OrdinalIgnoreCase))
            if (data.TryGetValue(path, out var bytes))
                WriteAtomic(path, bytes);

        var metaChanged = false;
        foreach (var (key, target) in containers)
        {
            var container = target.Data;
            var wanted = kept.Where(entry => entry.Container == key).Select(entry => (entry.GamePath, entry.RelativePath))
                .ToHashSet();
            var files = container["Files"] as JsonObject;
            var current = (files ?? new JsonObject())
                .Where(pair => SkeletonKeyId(pair.Key) is { } id && ours.Contains(id))
                .Select(pair => (GamePath: pair.Key, RelativePath: JsonString(pair.Value))).ToList();
            if (current.Count == wanted.Count && current.All(pair => pair.RelativePath is not null &&
                                                                     wanted.Contains((pair.GamePath, pair.RelativePath))))
                continue;
            if (files is null)
                container["Files"] = files = new JsonObject();
            foreach (var (gamePath, _) in current)
                files.Remove(gamePath);
            foreach (var (gamePath, relative) in wanted)
                files[gamePath] = relative;
            metaChanged = true;
        }
        // An unfinished move's old IDs keep no key in any option, also one that no longer uses the model.
        foreach (var id in moving)
            metaChanged |= Remap(meta, model, id, NoFiles);
        if (metaChanged)
        {
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(modFolder, "meta.json"), meta);
        }
        // The record follows meta.json before any delete, so a file that can't be deleted never leaves it stale.
        if (previous is not null || skeletonId is not null)
        {
            // A backup from before states carried their physics' record had no sizes recorded either: its nodes have the presets'.
            var physics = ReadStatePhysics(state) ??
                          (previous == skeletonId ? new StatePhysics(record?.ChainKinds, record?.PhysicsVersion, null) : null);
            records.RemoveAll(item => Owns(item, modKey, model, modFolder));
            if (skeletonId is { } id)
                records.Add(new ManagedHairSkeleton(modKey, model, id, ChainKinds: physics?.ChainKinds, Folder: FolderName(modFolder),
                    PhysicsVersion: physics?.PhysicsVersion, NodeRadii: physics?.NodeRadii));
            store.Save(records);
        }
        foreach (var id in previous is { } recorded ? moving.Prepend(recorded).Distinct() : moving)
            DeleteUnmapped(meta, modFolder, id);
        return warnings;
    }

    /// <summary>One key of a hair skeleton state, with the full path of its file and the bytes it carries.</summary>
    private sealed record StateEntry(string Container, string GamePath, string RelativePath, string Path, byte[]? Data);

    /// <summary>What a hair skeleton state's record said of its physics, or null when it has none or it can't be read.</summary>
    private static StatePhysics? ReadStatePhysics(JsonObject state)
    {
        try { return state["physics"]?.Deserialize<StatePhysics>(); }
        catch (JsonException) { return null; }
    }

    /// <summary>A hair skeleton state's ID and keys, or null when anything in it is unreadable or unsafe.</summary>
    private static (int? SkeletonId, List<StateEntry> Entries)? ReadState(string modFolder, JsonObject state)
    {
        if (!string.Equals(JsonString(state["schema"]), StateSchema, StringComparison.Ordinal) ||
            JsonInt(state["version"]) != 1 || state["entries"] is not JsonArray items)
            return null;
        int? skeletonId = null;
        if (state["skeletonId"] is { } idNode)
        {
            if (idNode is not JsonValue idValue || !idValue.TryGetValue<int>(out var id) || id is < 1000 or > 9999)
                return null;
            skeletonId = id;
        }
        var entries = new List<StateEntry>();
        foreach (var node in items)
        {
            // Every key is one of the state's own ID, and its file is only ever written with the key's type:
            // a .sklb for a skl_ key, a .phyb for a phy_ key.
            if (node is not JsonObject item || JsonString(item["container"]) is not { Length: > 0 } container ||
                JsonString(item["gamePath"]) is not { } gamePath || SkeletonKeyId(gamePath) is not { } keyId ||
                keyId != skeletonId || JsonString(item["relativePath"]) is not { Length: > 0 } relative ||
                !string.Equals(Path.GetExtension(PathRules.NormalizeGamePath(relative)),
                    Path.GetExtension(PathRules.NormalizeGamePath(gamePath)), StringComparison.OrdinalIgnoreCase))
                return null;
            byte[]? data = null;
            if (item["data"] is { } dataNode)
            {
                if (JsonString(dataNode) is not { } text)
                    return null;
                try { data = Convert.FromBase64String(text); }
                catch (FormatException) { return null; }
            }
            string path;
            try { path = Destination(modFolder, relative); }
            catch (InvalidDataException) { return null; }
            entries.Add(new StateEntry(container, gamePath, relative, path, data));
        }
        return (skeletonId, entries);
    }

    /// <summary>The keys of the containers whose files map the model as hair.</summary>
    private static HashSet<string> UsingContainers(JsonObject meta, string model)
        => EstEntryService.HairUses(meta, model).Select(use => use.Container).ToHashSet(StringComparer.Ordinal);

    /// <summary>A mod file's bytes, or null when it is missing, unreadable, outside the mod or behind a reparse point.</summary>
    private static byte[]? ReadModFile(string modFolder, string relativePath)
    {
        try
        {
            var path = Destination(modFolder, relativePath);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The record is this mod folder's for the model: same EST key and model, and the folder's by <see cref="EstEntryService.OwnsFolder"/>.</summary>
    private static bool Owns(ManagedHairSkeleton record, string modKey, string model, string modFolder)
        => string.Equals(record.Mod, modKey, StringComparison.Ordinal) &&
           string.Equals(record.Model, model, StringComparison.OrdinalIgnoreCase) &&
           EstEntryService.OwnsFolder(record.Folder, modFolder);

    private static string FolderName(string modFolder) => EstEntryService.FolderName(modFolder);

    /// <summary>The one other folder beside this one with the same mod identifier, or null when there is none or several.</summary>
    private static string? CopiedFrom(string modFolder, string modKey)
    {
        var library = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(modFolder)));
        // A key from the folder name is never another folder's.
        if (library is null || !modKey.StartsWith("id:", StringComparison.Ordinal))
            return null;
        string[] folders;
        try { folders = Directory.EnumerateDirectories(library).Select(Path.GetFileName).OfType<string>().ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        var copies = folders
            .Where(name => !string.Equals(name, FolderName(modFolder), StringComparison.OrdinalIgnoreCase) &&
                           EstEntryService.EstModKey(Path.Combine(library, name), name) == modKey)
            .Take(2)
            .ToList();
        return copies.Count == 1 ? copies[0] : null;
    }

    private static ManagedHairSkeleton? Record(IEnumerable<ManagedHairSkeleton> records, string modKey, string model, string modFolder)
        => records.LastOrDefault(record => Owns(record, modKey, model, modFolder));

    private static readonly IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> NoFiles =
        new Dictionary<int, IReadOnlyDictionary<string, string>>();

    /// <summary>
    /// Give every container exactly the keys of skeleton <paramref name="id"/> for the races it uses the
    /// model for that <paramref name="built"/> has files for (gender-race to game paths and the mod-relative
    /// files mapped there). True when a key changed.
    /// </summary>
    private static bool Remap(JsonObject meta, string model, int id, IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> built)
    {
        var uses = EstEntryService.HairUses(meta, model);
        var changed = false;
        foreach (var container in EstEntryService.EstContainers(meta))
        {
            if (container.Data["Files"] is not JsonObject files)
                continue;
            var races = uses.Where(use => use.Container == container.Key && built.ContainsKey(use.GenderRace))
                .Select(use => use.GenderRace).ToHashSet();
            foreach (var (key, value) in files.ToList())
            {
                if (SkeletonKey().Match(PathRules.NormalizeGamePath(key)) is not { Success: true } match ||
                    int.Parse(match.Groups[2].Value) != id)
                    continue;
                var race = int.Parse(match.Groups[1].Value);
                // Keep a key only in the exact form Apply writes; anything else is rewritten below.
                if (races.Contains(race) && built[race].TryGetValue(key, out var file) &&
                    string.Equals(JsonString(value), ModRelative(file), StringComparison.Ordinal))
                    continue;
                files.Remove(key);
                changed = true;
            }
            foreach (var (gamePath, file) in races.SelectMany(race => built[race]))
            {
                if (files.ContainsKey(gamePath))
                    continue;
                files[gamePath] = ModRelative(file);
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>Penumbra writes mod-relative paths with backslashes.</summary>
    private static string ModRelative(string gamePath) => gamePath.Replace('/', '\\');

    /// <summary>
    /// Delete the skeleton and physics files of skeleton <paramref name="id"/>, at any player race's paths and
    /// under any <see cref="ContentPath"/> name, that no container maps.
    /// </summary>
    private static void DeleteUnmapped(JsonObject meta, string modFolder, int id)
    {
        // Not EstContainers: an option or a group without an Id maps files too.
        var mapped = DataContainers(meta)
            .SelectMany(container => container["Files"] as JsonObject ?? new JsonObject())
            .Select(pair => PathRules.NormalizeGamePath(JsonString(pair.Value)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var root = Path.GetFullPath(modFolder);
        foreach (var race in PlayerRaces)
        {
            var gamePaths = new[] { ModelSkeletonPaths.PartialPath(RaceLabel(race), EstSlot.Hair, id), HairPhysicsBuilder.PhysicsPath(race, id) };
            var relativeFolder = Path.GetDirectoryName(gamePaths[0].Replace('/', Path.DirectorySeparatorChar))!;
            var folder = Path.GetFullPath(Path.Combine(root, relativeFolder));
            if (!Directory.Exists(folder) || !IsPathWithin(folder, root) || HasReparsePointInPath(root, folder))
                continue;
            var names = gamePaths.Select(Path.GetFileName).OfType<string>().ToArray();
            string[] found;
            try { found = Directory.EnumerateFiles(folder).Select(Path.GetFileName).OfType<string>().Where(name => Ours(name, names)).ToArray(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            var deleted = false;
            foreach (var name in found)
            {
                var path = Path.Combine(folder, name);
                if (mapped.Contains(PathRules.NormalizeGamePath(Path.Combine(relativeFolder, name))) ||
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    continue;
                File.Delete(path);
                deleted = true;
            }
            if (deleted)
                RemoveEmptyFolders(root, folder);
        }
    }

    /// <summary>A file named one of <paramref name="names"/> (skl_c0801h4321.sklb), plainly or as <see cref="ContentPath"/> names it.</summary>
    private static bool Ours(string file, string[] names)
        => names.Any(name =>
        {
            var extension = Path.GetExtension(name);
            var stem = name[..^extension.Length];
            if (string.Equals(file, name, StringComparison.OrdinalIgnoreCase))
                return true;
            return file.Length == name.Length + 9 && file.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase) &&
                   file.EndsWith(extension, StringComparison.OrdinalIgnoreCase) &&
                   file.AsSpan(stem.Length + 1, 8).IndexOfAnyExcept("0123456789abcdef") < 0;
        });

    /// <summary>Remove <paramref name="folder"/> and its parents while they are empty, up to the mod folder.</summary>
    private static void RemoveEmptyFolders(string root, string folder)
    {
        var current = folder;
        while (IsPathWithin(current, root) && !string.Equals(Path.TrimEndingDirectorySeparator(current),
                   Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(current).Any())
                    return;
                Directory.Delete(current);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return;
            }
            current = Path.GetDirectoryName(current)!;
        }
    }

    /// <summary>The full path of a mod-relative file; refuses one outside the mod folder or behind a reparse point.</summary>
    private static string Destination(string modFolder, string relativePath)
    {
        var root = Path.GetFullPath(modFolder);
        var path = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsPathWithin(path, root) || HasReparsePointInPath(root, Path.GetDirectoryName(path)!) ||
            (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
            throw new InvalidDataException("The hair skeleton's destination in the mod is unsafe.");
        return path;
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".instant-edit-{Guid.NewGuid():N}.tmp");
        try
        {
            DurableFile.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}
