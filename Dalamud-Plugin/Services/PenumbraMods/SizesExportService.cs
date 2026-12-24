using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.History;
using static InstantEdit.Services.PenumbraMods.AttributeGroupService;
using static InstantEdit.Services.PenumbraMods.FrameworkThread;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModMetadata;
using static InstantEdit.Services.PenumbraMods.ModOptionGroups;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// Saves an export at several sizes into one Single group of the source mod, one option per size.
/// </summary>
internal sealed class SizesExportService
{
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly SemaphoreSlim _exportGate;
    private readonly ModelBackupStore _backups;
    private readonly SourceMods _sources;
    private readonly ModActivation _activation;
    private readonly ModelFileWriter _writer;
    private readonly AttributeGroupService _attributes;
    private readonly EstEntryService _est;
    private readonly RaceExportService _race;
    private readonly HistoryLog? _history;

    public SizesExportService(IFramework framework, IPluginLog log, SemaphoreSlim exportGate, ModelBackupStore backups, SourceMods sources,
        ModActivation activation, ModelFileWriter writer, AttributeGroupService attributes, EstEntryService est,
        RaceExportService race, HistoryLog? history = null)
    {
        _history = history;
        _framework = framework;
        _log = log;
        _exportGate = exportGate;
        _backups = backups;
        _sources = sources;
        _activation = activation;
        _writer = writer;
        _attributes = attributes;
        _est = est;
        _race = race;
    }

    /// <summary>
    /// Where a size export writes: the group update, the group's name, each size's option file, and the
    /// files of those that the group already maps (<paramref name="Replaced"/>), which the export writes over.
    /// </summary>
    internal sealed record SizeGroupPlan(VariantGroupWrite Group, string GroupName, IReadOnlyList<GroupOptionFile> Files,
        IReadOnlySet<string> Replaced);

    /// <summary>A size's option name: as a group name, and with something left to name its file after.</summary>
    internal static bool IsSafeSizeName(string? value)
        => IsSafeVariantGroupName(value) && value == value!.Trim() && SizeFileStem(value).Length > 0;

    /// <summary>A size's part of its model's file name: its name, characters a file name can't have replaced.</summary>
    internal static string SizeFileStem(string sizeName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(PathRules.PlainDashes(sizeName).Select(c => invalid.Contains(c) || char.IsControl(c) ? '-' : c).ToArray());
        return cleaned.Trim().TrimEnd('.').Trim();
    }

    /// <summary>
    /// Plan a size export into a Single group, one option per size named after it. A new group gets no
    /// None option and has the option named <paramref name="defaultSize"/> on by default; an existing one
    /// keeps its default option. The sizes' options are listed in the order given, where the first of them
    /// was (see ModOptionGroups.OrderSizeOptions), with a separator between sizes of different
    /// <paramref name="sections"/> (bodies). A size the group already has keeps the file it maps the model to,
    /// so exporting again replaces it, unless the mod maps that file elsewhere too; the others get a new file
    /// next to the imported model, named after the model and the size, that the mod doesn't use or hold.
    /// </summary>
    internal static string? PlanSizeGroup(
        string modFolder,
        string sourceGamePath,
        string modelFile,
        IReadOnlyList<string> sizeNames,
        string groupName,
        string? targetId,
        string defaultSize,
        JsonObject? sourceOption,
        out SizeGroupPlan? plan,
        IReadOnlyList<string?>? sections = null)
    {
        plan = null;
        try
        {
            sections ??= new string?[sizeNames.Count];
            if (!IsSafeGamePath(sourceGamePath) || sizeNames.Count == 0 || sizeNames.Any(name => !IsSafeSizeName(name)) ||
                sections.Count != sizeNames.Count ||
                sizeNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != sizeNames.Count ||
                !sizeNames.Contains(defaultSize, StringComparer.OrdinalIgnoreCase))
                return "invalid_penumbra_variant";
            var meta = LoadV4ModMetadata(modFolder);
            var lookupError = FindOptionGroup(meta["Groups"] as JsonArray ?? [], sourceGamePath, groupName, targetId,
                out var existingGroup, out var existingIndex, out _);
            if (lookupError is not null)
                return lookupError;
            var root = Path.GetFullPath(modFolder);
            var directory = Path.GetDirectoryName(Path.GetFullPath(modelFile));
            if (directory is null || !IsPathWithin(directory, root))
                return "The imported model is outside its mod.";

            var files = new string?[sizeNames.Count];
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // A size keeps its option's file only when no other option or group maps that file too.
            if (existingGroup?["Options"] is JsonArray options)
                for (var index = 0; index < sizeNames.Count; index++)
                    if (FindOption(options, sizeNames[index]) is { } option && option["Files"] is JsonObject mappings &&
                        TryNormalizeRelativeModPath(
                            JsonString(mappings.FirstOrDefault(pair => SameGamePath(pair.Key, sourceGamePath)).Value),
                            out var mapped) &&
                        !IsMappedOutsideOption(meta, root, Path.Combine(root, mapped), option) &&
                        taken.Add(mapped))
                        files[index] = mapped;
            var replaced = files.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

            var used = MappedModFiles(meta);
            var stem = Path.GetFileNameWithoutExtension(sourceGamePath.Replace('\\', '/').Split('/')[^1]);
            for (var index = 0; index < sizeNames.Count; index++)
            {
                var name = $"{stem} {SizeFileStem(sizeNames[index])}";
                for (var count = 1; count <= 100 && files[index] is null; count++)
                {
                    var candidate = Path.Combine(directory, (count == 1 ? name : $"{name} {count}") + ".mdl");
                    var relative = Path.GetRelativePath(root, candidate).Replace('\\', '/');
                    // An unmapped file already there (an author's alternative or a leftover) is never taken either.
                    if (IsSafeRelativeModPath(relative) && !used.Contains(relative) && !File.Exists(candidate) &&
                        taken.Add(relative))
                        files[index] = relative;
                }
                if (files[index] is null)
                    return $"No free file name for the size {sizeNames[index]}.";
            }

            var optionFiles = sizeNames.Select((name, index) => new GroupOptionFile(name, files[index]!)).ToArray();
            var groupError = PrepareOptionGroup(modFolder, sourceGamePath, optionFiles, groupName, defaultSize, false,
                out var prepared, sourceOption, targetId, sections);
            if (groupError is not null)
                return groupError;
            // An existing group keeps the default option its author chose (BuildOptionGroup); only a new group starts on the shown size.
            plan = new SizeGroupPlan(prepared!,
                existingGroup is null ? groupName : JsonString(existingGroup["Name"]) ?? groupName, optionFiles, replaced);
            return null;
        }
        catch (Exception e)
        {
            return $"penumbra_group_write_failed: {e.Message}";
        }
    }

    /// <summary>
    /// Write an export at several sizes into a Single group of the original Penumbra mod, one option per
    /// size (see PlanSizeGroup): one meta.json write, one reload and one redraw for all of them.
    /// Sizes scaled for the race of the model's own path (<paramref name="racialScalingRace"/>) turn on
    /// that race's EQDP model flag when it's off.
    /// </summary>
    public async Task<ExportResult> ApplySizesExportAsync(
        string sourceModDirectory,
        string sourceFilePath,
        string? sourceModRootPath,
        string? targetRelativePath,
        string sourceGamePath,
        IReadOnlyList<SizeExportFile> sizes,
        string defaultSize,
        string variantTarget,
        string? variantGroupName,
        string? variantTargetId,
        SourceOptionLocator? sourceOption = null,
        string sourceOptionStatus = "unknown",
        Guid? sourceModStableId = null,
        bool createAttributeGroups = false,
        IReadOnlyList<string>? attributeTags = null,
        IReadOnlyDictionary<string, int>? attributeMasks = null,
        string? resolvedGamePath = null,
        JsonArray? sourceManipulations = null,
        IReadOnlyList<EstEntryRequest>? estEntries = null,
        int? racialScalingRace = null)
    {
        resolvedGamePath ??= sourceGamePath;
        if (!IsSafeLocalModelPath(sourceFilePath))
            return new ExportResult(false, ResultCode.DestinationUnsafe, "The original Penumbra model path is invalid.");
        if (sizes.Count == 0)
            return new ExportResult(false, ResultCode.InvalidSizes, "No sizes to export.");
        foreach (var size in sizes)
        {
            var validationError = ValidateExportRequest(sourceModDirectory, sourceGamePath, size.ExportedFile);
            if (validationError is not null)
                return new ExportResult(false, ResultCode.InvalidExportFile, validationError);
        }
        if (variantTarget is not ("new_group" or "group"))
            return new ExportResult(false, ResultCode.InvalidVariantTarget, "Sizes must go into an option group.");
        if (variantTarget == "new_group" && !IsSafeVariantGroupName(variantGroupName))
            return new ExportResult(false, ResultCode.InvalidVariantGroup, "Penumbra variant setup requires an option group name.");
        if (variantTarget == "group" && string.IsNullOrWhiteSpace(variantTargetId))
            return new ExportResult(false, ResultCode.StaleVariantTarget, "The selected Penumbra group is invalid.");

        await _exportGate.WaitAsync().ConfigureAwait(false);
        string? committedTarget = null;
        try
        {
            var resolved = await _sources.ResolveSourceModTargetAsync(
                sourceModDirectory,
                sourceFilePath,
                sourceModRootPath,
                targetRelativePath,
                sourceModStableId).ConfigureAwait(false);
            if (resolved.Target is null)
                return new ExportResult(
                    false,
                    resolved.Code,
                    resolved.Error ?? "The original Penumbra mod is no longer available.");
            if (createAttributeGroups && attributeTags is { Count: > 0 })
            {
                var attributeError = ValidateAttributeGroups(
                    resolved.Target.Folder, resolvedGamePath, attributeTags, attributeMasks);
                if (attributeError is not null)
                    return new ExportResult(false, AttributeGroupErrorCode(attributeError),
                        AttributeGroupErrorMessage(attributeError));
            }

            if (sourceOptionStatus == "ambiguous")
                return new ExportResult(false, ResultCode.AmbiguousSourceOption,
                    "Several Penumbra options provide the imported model. Re-import it from the intended option, then export again.");
            JsonObject? sourceOptionTemplate = null;
            if (sourceOptionStatus != "default")
            {
                var source = ResolveSourceOption(resolved.Target.Folder, sourceGamePath,
                    resolved.Target.RelativePath, sourceOption);
                if (source.Error is not null)
                    return new ExportResult(false, ResultCode.SourceOptionUnavailable, source.Error);
                sourceOptionTemplate = source.Option;
            }
            var planError = PlanSizeGroup(
                resolved.Target.Folder, sourceGamePath, resolved.Target.FilePath,
                sizes.Select(size => size.Name).ToArray(), variantGroupName ?? "",
                variantTarget == "group" ? variantTargetId : null, defaultSize, sourceOptionTemplate, out var plan,
                sizes.Select(size => size.Section).ToArray());
            if (planError is not null)
                return new ExportResult(false,
                    variantTarget == "group" ? ResultCode.StaleVariantTarget : ResultCode.InvalidVariantGroup, planError);

            var targets = plan!.Files.Select(file => (file.RelativePath, Path: Path.Combine(
                resolved.Target.Folder, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)))).ToArray();
            // New files first: the files the group already maps are live, so they're only written over once
            // every new one is in place.
            var order = Enumerable.Range(0, sizes.Count)
                .OrderBy(index => plan.Replaced.Contains(targets[index].RelativePath)).ToArray();
            // The backup keeps the model's EST entries too, so restoring it undoes this export's EST change.
            // Read before the first write, so EST records that can't be read leave every size unwritten.
            var estStates = targets.Select(target => File.Exists(target.Path)
                ? _est.CaptureEstState(resolved.Target.Folder, resolved.Target.Directory, target.RelativePath)
                : null).ToArray();
            // The files this export makes are deleted again when the group can't take them: they'd keep their names from the next try.
            var isNew = targets.Select(target => !File.Exists(target.Path)).ToArray();
            // One entry for every size that replaced a file, also when a later size fails: those files did change.
            var changed = new List<HistoryFile>();
            void AddHistory() => ModelFileWriter.AddToHistory(_history, HistorySource.SizesExport, "Sizes export", changed,
                resolved.Target.Folder, sourceGamePath, sourceModStableId,
                e => _log.Warning(e, "A sizes export couldn't be added to the save history."));
            for (var step = 0; step < order.Length; step++)
            {
                var index = order[step];
                var (relative, targetFile) = targets[index];
                var writeError = _writer.WriteModelToOriginalLocation(
                    resolved.Target.Folder, targetFile, sizes[index].ExportedFile,
                    resolved.Target.Directory, relative, estStates[index], changed: changed);
                if (writeError is null)
                    continue;
                AddHistory();
                ModelFileWriter.DeleteCreated(order.Take(step).Where(done => isNew[done]).Select(done => targets[done].Path));
                var replacedSizes = order.Take(step).Where(done => plan.Replaced.Contains(targets[done].RelativePath))
                    .Select(done => sizes[done].Name).ToArray();
                return new ExportResult(false, ResultCode.WriteFailed, step == 0
                    ? writeError
                    : replacedSizes.Length == 0
                        ? $"{writeError} No size was exported."
                        : $"{writeError} Models for {string.Join(", ", replacedSizes)} were already replaced; the group wasn't changed.");
            }
            var names = ModelBackupStore.NamesOf(sourceModDirectory, resolved.Target.Directory, resolved.Target.Folder);
            foreach (var (relative, _) in targets)
                _backups.Share(names, relative);
            var defaultIndex = Math.Max(0, sizes.ToList().FindIndex(size =>
                string.Equals(size.Name, defaultSize, StringComparison.OrdinalIgnoreCase)));
            committedTarget = targets[defaultIndex].Path;
            AddHistory();

            var warnings = new List<string>();
            var groupError = CommitVariantGroup(plan.Group);
            if (groupError is not null)
            {
                var deleted = ModelFileWriter.DeleteCreated(targets.Where((_, index) => isNew[index]).Select(target => target.Path));
                if (deleted && isNew.All(made => made))
                {
                    committedTarget = null;
                    return new ExportResult(false, ResultCode.WriteFailed, $"Penumbra size group setup failed: {groupError}");
                }
                // The sizes that replaced a model of the group are in: the rest goes on for them.
                targets = targets.Where(target => File.Exists(target.Path)).ToArray();
                if (!File.Exists(committedTarget) && targets.Length > 0)
                    committedTarget = targets[0].Path;
                warnings.Add($"Penumbra size group setup failed: {groupError}");
            }

            // Without tags, this only takes the model's share out of the item's groups.
            IReadOnlyList<(string Group, string Option)> turnOn = [];
            if (createAttributeGroups && attributeTags is not null)
                turnOn = _attributes.WriteExportGroups(
                    resolved.Target.Folder, resolvedGamePath, attributeTags, attributeMasks,
                    sourceManipulations, warnings);

            foreach (var (relative, _) in targets)
                foreach (var warning in _est.TryUpdateEstEntries(
                             resolved.Target.Folder, resolved.Target.Directory, relative, estEntries))
                    if (!warnings.Contains(warning))
                        warnings.Add(warning);
            foreach (var (relative, _) in targets)
                foreach (var warning in _race.TryEnsureRaceModelEqdp(
                             resolved.Target.Folder, sourceGamePath, relative, racialScalingRace, sourceOptionTemplate))
                    if (!warnings.Contains(warning))
                        warnings.Add(warning);

            var reloadError = await _framework.RunOnFrameworkThread(
                () => _activation.ReloadModOnFramework(resolved.Target.Directory, turnOn)).ConfigureAwait(false);
            if (reloadError is not null)
                warnings.Add(reloadError.Message);
            else
            {
                var redrawWarning = await _framework.RunOnFrameworkThread(
                    _activation.RedrawPlayerOwnedEntitiesOnFramework).ConfigureAwait(false);
                if (redrawWarning is not null)
                    warnings.Add(redrawWarning);
            }

            var code = warnings.Count == 0 ? ResultCode.SizesExported : ResultCode.SizesExportedWithWarnings;
            var message = warnings.Count == 0
                ? $"Exported {sizes.Count} sizes to {plan.GroupName} and reloaded {resolved.Target.Directory}."
                : $"Exported {targets.Length} sizes to {plan.GroupName} with {warnings.Count} warning(s).";
            return new ExportResult(true, code, message, warnings, committedTarget, plan.GroupName);
        }
        catch (Exception e)
        {
            _log.Error(e, "Failed to export sizes to the original Penumbra mod.");
            if (committedTarget is not null)
                return new ExportResult(
                    true,
                    ResultCode.SizesExportedWithWarnings,
                    $"Exported {sizes.Count} sizes, but follow-up steps failed.",
                    [$"Follow-up steps failed: {e.Message}"],
                    committedTarget);
            return new ExportResult(false, ResultCode.WriteFailed, $"Export failed before any sizes were written: {e.Message}");
        }
        finally
        {
            _exportGate.Release();
        }
    }
}
