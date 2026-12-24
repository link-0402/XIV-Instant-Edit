using System.Text.Json.Nodes;
using InstantEdit.Services.Materials;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Services.ModelParts;

/// <summary> A model file of the item in the mod: the game path it stands for and its path in the mod. </summary>
internal sealed record ItemModelFile(string GamePath, string RelPath);

/// <summary> Another model file of the item, as read for the window. </summary>
/// <param name="Open">Reads it; null when it can't be edited here. Not held, as a body mod has tens of sizes.</param>
/// <param name="Tags">Its toggle tags; null when it couldn't be read.</param>
internal sealed record ItemModel(ItemModelFile File, Func<ModelPartsFile?> Open, IReadOnlyCollection<string>? Tags);

/// <summary> A model file as a save writes it. </summary>
/// <param name="Before">The toggle tags it had.</param>
/// <param name="After">The toggle tags it has now.</param>
internal sealed record ModelPartsChange(ItemModelFile File, byte[] Bytes, IReadOnlyCollection<string> Before, IReadOnlyCollection<string> After);

/// <summary> What a save writes. </summary>
/// <param name="Changes">The edited model first, then the item's other files that get the same edit.</param>
/// <param name="Others">The item's files that stay as they are, with their toggle tags; null for one that couldn't be read.</param>
internal sealed record ModelPartsSave(IReadOnlyList<ModelPartsChange> Changes, IReadOnlyList<(ItemModelFile File, IReadOnlyCollection<string>? Tags)> Others,
    PartToggleState State, IReadOnlyList<ModelToggle> Toggles)
{
    public ItemModelFile Edited => Changes[0].File;
}

/// <summary> Where a variant goes. </summary>
/// <param name="GroupId">An option group of the mod; null for a new one.</param>
internal sealed record VariantPlace(string? GroupId, string GroupName, string OptionName);

/// <summary> An option group a variant can join. </summary>
internal sealed record VariantGroup(string Id, string Name, IReadOnlyList<string> Options);

/// <summary> The variant's option, and the files it and its siblings use. </summary>
internal sealed record WrittenVariant(string Group, string OptionName, OptionRef Option, ItemModelFile File, int Options);

/// <summary>
/// Writes edited model parts into a mod: over its files, as an option beside them, or as a mod of their own. Every file it touches is in
/// the backup, new ones too, so an undo takes them away. When something fails the mod is put back as it was. Off the framework thread.
/// </summary>
internal static class ModelPartsMod
{
    /// <summary> How many of the item's other files the same edit fits. </summary>
    /// <param name="writes">The edit, as <see cref="ModelPartsDraft.Writes"/> has it.</param>
    public static int Matches(ModelPartsFile file, IReadOnlyList<ModelPartWrite> writes, IReadOnlyList<ItemModel> others, CancellationToken token)
        => others.AsParallel().WithDegreeOfParallelism(Math.Clamp(Environment.ProcessorCount / 2, 1, 4)).WithCancellation(token)
            .Count(other => Fit(file, writes, other) is not null);

    /// <summary> The same edit for another file of the item; null when it doesn't fit, would leave nothing of it or leaves no room for the toggles. </summary>
    private static (ModelPartsFile Model, IReadOnlyList<ModelPartWrite> Parts, byte[] Bytes)? Fit(ModelPartsFile file, IReadOnlyList<ModelPartWrite> writes, ItemModel other)
    {
        if (other.Open() is not { } model || ModelPieces.Same(file, writes, model) is not { } parts)
            return null;
        try { return (model, parts, model.Write(parts)); }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or NotSupportedException) { return null; }
    }

    /// <summary> What saving the window's edit writes. </summary>
    /// <param name="all">Whether the item's other files get the same edit where it fits.</param>
    public static ModelPartsSave Plan(ItemModelFile file, ModelPartsDraft draft, PartToggleState state, IReadOnlyList<ItemModel> others, bool all)
    {
        var writes = draft.Writes();
        var changes = new List<ModelPartsChange> { Change(file, draft.File, writes, draft.File.Write(writes)) };
        var left = new List<(ItemModelFile, IReadOnlyCollection<string>?)>();
        foreach (var other in others)
            if (all && Fit(draft.File, writes, other) is { } fit)
                changes.Add(Change(other.File, fit.Model, fit.Parts, fit.Bytes));
            else
                left.Add((other.File, other.Tags));
        return new ModelPartsSave(changes, left, state, draft.SavedToggles);

        ModelPartsChange Change(ItemModelFile target, ModelPartsFile model, IReadOnlyList<ModelPartWrite> parts, byte[] bytes)
            => new(target, bytes, draft.TogglesOf(model), [.. parts.SelectMany(part => part.Attributes).Where(draft.IsToggle).Distinct(StringComparer.Ordinal)]);
    }

    /// <summary> Every model file the mod has for the item, of any size and (for gear) any race, one entry per file. </summary>
    public static IReadOnlyList<ItemModelFile> ItemFiles(PenumbraModMeta meta, string gamePath)
        => [.. Mappings(meta, gamePath).DistinctBy(item => PathNormalizer.RelKey(item.File.RelPath)).Select(item => item.File)];

    /// <summary> How many other items (another set, or the other ring) the mod gives one of the item's files to. </summary>
    public static int OtherItems(PenumbraModMeta meta, string gamePath)
    {
        var item = ItemOf(gamePath);
        var files = Mappings(meta, gamePath).Select(mapping => PathNormalizer.RelKey(mapping.File.RelPath)).ToHashSet(StringComparer.Ordinal);
        return meta.AllFiles().Where(file => !file.IsAbsolute && files.Contains(PathNormalizer.RelKey(file.RelPath))).Select(file => ItemOf(file.GamePath))
            .Where(other => other != item).Distinct(StringComparer.Ordinal).Count();
    }

    private static List<(OptionRef Option, ItemModelFile File)> Mappings(PenumbraModMeta meta, string gamePath)
    {
        var item = ItemOf(gamePath);
        return [.. meta.AllFiles().Where(file => !file.IsAbsolute && PathNormalizer.IsSafeRel(file.RelPath) && ItemOf(file.GamePath) == item)
            .Select(file => (file.Option, new ItemModelFile(PathNormalizer.GamePath(file.GamePath), file.RelPath)))];
    }

    /// <summary> What a model's files of all races share: an item's set and slot. Hair and other models are one race's only. </summary>
    private static string ItemOf(string gamePath)
        => AttributeGroupService.ParseAttributeModelIdentity(gamePath) is { ObjectType: not "Character" } identity
            ? $"{identity.ObjectType}/{identity.Id}/{identity.AtrSlot}"
            : PathNormalizer.GamePath(gamePath);

    /// <summary> The option the model is used from: the only one with that file, else the one that is picked, else the first. </summary>
    /// <param name="picked">The picked options' names by group.</param>
    public static OptionRef OptionOf(PenumbraModMeta meta, ItemModelFile file, IReadOnlyDictionary<string, List<string>>? picked)
    {
        var options = Mappings(meta, file.GamePath).Where(item => PathNormalizer.SameGamePath(item.File.GamePath, file.GamePath) && PathNormalizer.SameRel(item.File.RelPath, file.RelPath))
            .Select(item => item.Option).ToList();
        if (options.Count == 0)
            throw new InvalidOperationException("The mod no longer uses this model. Refresh the list and try again.");
        return options.Where(option => !option.IsDefault && picked?.GetValueOrDefault(meta.FindGroupView(option.Group)?.Name ?? "")?.Contains(meta.OptionName(option)) == true)
            .Append(options[0]).First();
    }

    /// <summary> The groups a variant can join: single-choice ones whose options win over every other file for the model. </summary>
    public static IReadOnlyList<VariantGroup> Groups(PenumbraModMeta meta, string gamePath)
    {
        var users = meta.FileCarriers().Where(option => !option.IsDefault && meta.TryGetFile(option, gamePath, out _)).Select(option => option.Group)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(meta.FindGroupView).OfType<ModGroupView>().ToList();
        return [.. meta.Groups.Where(group => group.Type == ModGroupType.Single && users.All(user => user.Id == group.Id || Rank(group).CompareTo(Rank(user)) > 0))
            .Select(group => new VariantGroup(group.Id, group.Name, [.. group.Options.Select(option => option.Name)]))];

        // Of equal priority the group listed later wins.
        (int, int) Rank(ModGroupView group) => (meta.GroupPriority(group.Id), group.Index);
    }

    /// <summary> Why a variant can't go there, or null. </summary>
    public static string? Problem(IReadOnlyList<VariantGroup> groups, IReadOnlyList<string> allGroupNames, VariantPlace place)
    {
        if (place.GroupId is null && place.GroupName.Trim().Length == 0 || place.OptionName.Trim().Length == 0)
            return "Enter a name";
        if (place.GroupName.Any(char.IsControl) || place.OptionName.Any(char.IsControl) || place.GroupName.Length > 100 || place.OptionName.Length > 100)
            return "Use a shorter name";
        var options = place.GroupId is { } id ? groups.FirstOrDefault(group => group.Id == id)?.Options ?? [] : [MaterialVariants.OriginalOption];
        return options.Contains(place.OptionName.Trim(), StringComparer.OrdinalIgnoreCase) ||
               place.GroupId is null && allGroupNames.Contains(place.GroupName.Trim(), StringComparer.OrdinalIgnoreCase) ? "That name is taken" : null;
    }

    /// <summary> Writes the edited models over their files, and the toggles' option groups. </summary>
    public static void SaveOver(string modFolder, BackupOperation backup, ModelPartsSave save) => Write(modFolder, backup, () =>
    {
        foreach (var change in save.Changes)
        {
            backup.Keep(change.File.RelPath);
            ModFileWrite.Replace(PathNormalizer.ToDiskPath(modFolder, change.File.RelPath), change.Bytes, flush: true);
        }
        WriteToggles(modFolder, save, [.. save.Changes.Select(change => (change.File, change.After, Own: false))], keepBefore: false);
        return true;
    });

    /// <summary>
    /// Writes the edited models as new files of a new option. The item's other files each get an option of their own, when the edit is made
    /// to them too: which size a character wears is another group's choice, which this option would hide.
    /// </summary>
    /// <param name="source">The option the edited model is used from.</param>
    public static WrittenVariant SaveVariant(string modFolder, BackupOperation backup, ModelPartsSave save, OptionRef source, VariantPlace place)
        => Write(modFolder, backup, () =>
        {
            var meta = PenumbraModMeta.Load(modFolder);
            if (Problem(Groups(meta, save.Edited.GamePath), [.. meta.Groups.Select(group => group.Name)], place) is { } problem)
                throw new InvalidOperationException($"{problem}.");
            var groupId = place.GroupId;
            if (groupId is null)
            {
                groupId = Guid.NewGuid().ToString();
                meta.UpsertGroup(MaterialVariants.NewGroup(meta, groupId, place.GroupName.Trim(), save.Edited.GamePath));
            }
            var group = meta.FindGroupView(groupId) ?? throw new InvalidOperationException("That group is no longer in the mod.");

            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            OptionRef first = default;
            var count = 0;
            foreach (var (from, name, uses) in VariantOptions(meta, save, source, place.OptionName.Trim(), group))
            {
                // An option beside the one the model is from keeps that one's other files; elsewhere those stay picked by themselves.
                var json = !from.IsDefault && string.Equals(from.Group, groupId, StringComparison.OrdinalIgnoreCase) ? meta.CopyCarrier(from) ?? new JObject() : new JObject();
                foreach (var key in json.Properties().Select(property => property.Name).Where(key => key is not ("Files" or "FileSwaps" or "Manipulations")).ToList())
                    json.Remove(key);
                json.AddFirst(new JProperty("Name", name));
                var option = meta.AddOptionObject(groupId, json) ?? throw new InvalidOperationException($"Could not add another option to {group.Name}.");
                if (count++ == 0)
                    first = option;
                foreach (var (gamePath, rel) in uses)
                {
                    var key = PathNormalizer.RelKey(rel);
                    if (!files.TryGetValue(key, out var written))
                    {
                        var referenced = meta.ReferencedRelKeys();
                        written = ModHandoffCopies.Plan(meta, option, [gamePath], candidate =>
                            referenced.Contains(PathNormalizer.RelKey(candidate)) || File.Exists(PathNormalizer.ToDiskPath(modFolder, candidate)))[0].RelPath;
                        // Kept before it is there, so an undo deletes it.
                        backup.Keep(written);
                        var full = PathNormalizer.ToDiskPath(modFolder, written);
                        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                        ModFileWrite.Replace(full, save.Changes.First(change => PathNormalizer.RelKey(change.File.RelPath) == key).Bytes, flush: true);
                        files[key] = written;
                    }
                    meta.RemoveSwap(option, gamePath);
                    meta.SetFile(option, gamePath, written);
                }
            }
            meta.Save(modFolder, backupFirst: false);
            WriteToggles(modFolder, save, [.. save.Changes.Where(change => files.ContainsKey(PathNormalizer.RelKey(change.File.RelPath)))
                .Select(change => (change.File with { RelPath = files[PathNormalizer.RelKey(change.File.RelPath)] }, change.After, Own: true))], keepBefore: true);
            return new WrittenVariant(group.Name, place.OptionName.Trim(), first, save.Edited with { RelPath = files[PathNormalizer.RelKey(save.Edited.RelPath)] }, count);
        });

    /// <summary> The options a variant needs: the edited model's first, then one per other option of the mod with edited files of its own. </summary>
    private static List<(OptionRef From, string Name, List<(string GamePath, string RelPath)> Files)> VariantOptions(PenumbraModMeta meta, ModelPartsSave save,
        OptionRef source, string name, ModGroupView group)
    {
        var changed = save.Changes.Select(change => PathNormalizer.RelKey(change.File.RelPath)).ToHashSet(StringComparer.Ordinal);
        var mappings = Mappings(meta, save.Edited.GamePath);
        var main = new Dictionary<string, string>(StringComparer.Ordinal) { [PathNormalizer.GamePath(save.Edited.GamePath)] = save.Edited.RelPath };
        foreach (var (_, file) in mappings.Where(item => item.Option == source).Concat(mappings.Where(item => item.Option.IsDefault)))
            main.TryAdd(file.GamePath, file.RelPath);
        var result = new List<(OptionRef, string, List<(string, string)>)>
        {
            (source, name, [.. main.Where(file => changed.Contains(PathNormalizer.RelKey(file.Value))).Select(file => (file.Key, file.Value))]),
        };
        var names = group.Options.Select(option => option.Name).Append(name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in mappings.Where(item => item.Option != source).GroupBy(item => item.Option))
        {
            var files = option.Select(item => (item.File.GamePath, item.File.RelPath)).Where(file => changed.Contains(PathNormalizer.RelKey(file.RelPath))).ToList();
            if (files.All(file => main.TryGetValue(file.GamePath, out var rel) && PathNormalizer.SameRel(rel, file.RelPath)) ||
                !seen.Add(string.Join('|', files.Select(file => $"{file.GamePath}>{PathNormalizer.RelKey(file.RelPath)}").Order(StringComparer.Ordinal))))
                continue;
            var label = $"{name} ({(option.Key.IsDefault ? "Default" : meta.OptionName(option.Key))})";
            var free = label;
            for (var number = 2; !names.Add(free); number++)
                free = $"{label} {number}";
            result.Add((option.Key, free, files));
        }
        return result;
    }

    /// <summary> Writes the edited model as a mod of its own into an empty folder, with the files it brings along. </summary>
    /// <param name="files">The model's materials and textures from its mod, by game path.</param>
    /// <param name="manipulations">The mod's enabled edits of the item; null for a game item.</param>
    /// <param name="sourceFolder">The model's mod, whose regular toggles the new one keeps; null for a game item.</param>
    public static void CreateMod(string folder, string name, string author, ModelPartsSave save, IReadOnlyDictionary<string, byte[]> files, JsonArray? manipulations, string? sourceFolder)
    {
        var all = new Dictionary<string, byte[]>(files, StringComparer.OrdinalIgnoreCase) { [save.Edited.GamePath] = save.Changes[0].Bytes };
        var mapped = NewModWriter.WriteFiles(folder, all);
        var meta = ModMetadata.CreateV4ModMetadata(name, author, "Made with XIV Instant Edit's Model parts window.", "", new JsonObject
        {
            ["Files"] = mapped,
            ["FileSwaps"] = new JsonObject(),
            ["Manipulations"] = AttributeGroupService.WithoutAtrToggles(manipulations, save.Edited.GamePath),
        });
        if (sourceFolder is not null)
            meta["Groups"] = AttributeGroupService.ImcGroupsOf(sourceFolder, save.Edited.GamePath);
        ModMetadata.WriteJsonAtomic(Path.Combine(folder, "meta.json"), meta);
        var file = ModJson.JsonString(mapped[PathNormalizer.GamePath(save.Edited.GamePath)])!;
        AttributeGroupService.WritePartToggles(folder, save.State, [new PartToggleFile(save.Edited.GamePath, file, save.Changes[0].After)], save.Toggles, [], newMod: true);
    }

    /// <param name="keepBefore">The files the edit was made from are still in the mod, as with a variant.</param>
    private static void WriteToggles(string modFolder, ModelPartsSave save, IReadOnlyList<(ItemModelFile File, IReadOnlyCollection<string> Tags, bool Own)> written, bool keepBefore)
    {
        var files = written.Select(item => new PartToggleFile(item.File.GamePath, item.File.RelPath, item.Tags, Changed: true, item.Own)).ToList();
        // One that can't be read may have any of the regular toggles that are on: without options for them its parts would be gone.
        files.AddRange(save.Others.Select(other => new PartToggleFile(other.File.GamePath, other.File.RelPath, other.Tags ?? save.State.LiveTags, Changed: false)));
        if (keepBefore)
            files.AddRange(save.Changes.Select(change => new PartToggleFile(change.File.GamePath, change.File.RelPath, change.Before, Changed: false)));
        // With a file that can't be read nobody knows which tags are out of use.
        var gone = save.Others.Any(other => other.Tags is null)
            ? []
            : save.Changes.SelectMany(change => change.Before).Except(files.SelectMany(file => file.Tags)).ToHashSet(StringComparer.Ordinal);
        AttributeGroupService.WritePartToggles(modFolder, save.State, files, save.Toggles, gone);
    }

    /// <summary> Runs a save with the mod's files to itself; when it fails, every file it kept is put back. </summary>
    private static T Write<T>(string modFolder, BackupOperation backup, Func<T> write)
    {
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var metaPath = Path.Combine(modFolder, PenumbraModMeta.FileName);
            var meta = File.ReadAllBytes(metaPath);
            backup.KeepMeta();
            try
            {
                var result = write();
                // An undo is refused for files that changed since: one this save left alone isn't its business.
                if (File.ReadAllBytes(metaPath).AsSpan().SequenceEqual(meta))
                    backup.Forget(PenumbraModMeta.FileName);
                return result;
            }
            catch (Exception e)
            {
                if (PutBack(modFolder, backup))
                    throw;
                // The save history can still undo what stayed.
                backup.CommitDone();
                throw new IOException("The save failed halfway. Undo it in the History tab.", e);
            }
        }
    }

    /// <summary> Puts every file a failed save kept back as it was; false when one can't be. </summary>
    private static bool PutBack(string modFolder, BackupOperation backup)
    {
        var whole = true;
        foreach (var file in backup.Entry.Files)
            try
            {
                var path = PathNormalizer.ToDiskPath(modFolder, file.RelPath);
                if (file.ShaBefore is null)
                {
                    if (File.Exists(path))
                        ModFileWrite.Delete(path);
                    continue;
                }
                var kept = File.ReadAllBytes(backup.KeptPath(file.RelPath));
                // The file that couldn't be written, and made the save fail, is still as it was.
                if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(kept))
                    ModFileWrite.Replace(path, kept, flush: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { whole = false; }
        return whole;
    }
}
