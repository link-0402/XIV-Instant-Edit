using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations;

/// <param name="copyTarget">Where a New mod or New option save's mod is (folder name, root); tests set it, the plugin asks Penumbra.</param>
internal sealed class AnimationCommitService(AnimationModService animationMods, AnimationResources resources,
    ModelBackupStore backups, AnimationJournalStore store, ModelBackupStore? legacyBackups = null, Func<string?>? author = null,
    Func<AnimationBakeRequest, Task<(string Directory, string Root)>>? copyTarget = null)
{
    /// <summary>
    /// Stages the edited files, and the files the edit adds (<paramref name="added"/>, such as
    /// imported sounds, keyed by game path) next to the edited animation they belong to. In
    /// place, an added file lands in that animation's mod and every option mapping its owner
    /// maps it too: the file <c>Owners</c> names for it (an edited copy's original), else the
    /// animation. A race copy's owner may be another file of <paramref name="outputs"/> (an expression's face): in place it then
    /// lands in that file's mod. A copy <c>Copies</c> lists is mapped only where its original is the file it was
    /// made from, and the copies made from the original's other files go beside it at the same game path.
    /// <paramref name="manipulations"/> are attach overrides the edit adds (a placed prop's), for the edited animation
    /// <c>For</c>: a new mod carries them, and in place every option mapping that animation gets them.
    /// <c>Aliases</c> are added game paths that share one of the added <c>Files</c> (alias to that file's game path, a
    /// prop material's other version folders): journaled with that file's target, never staged, mapped beside it.
    /// <paramref name="library"/> is a face library file the save writes into an expression library mod other than its own.
    /// <paramref name="libraryFiles"/> are sound and effect files the save adds to libraries the user registered, with each library's folder.
    /// <paramref name="imc"/> are IMC edits the edit adds (a bending prop's slot body), journaled with the attach overrides; those to take
    /// out (<see cref="ImcManipulation.Remove"/>) count in place only. In place, <paramref name="dropSlots"/> names the game prop slot sets
    /// whose files an earlier save added beside the animation <c>For</c>: they leave the mod (<see cref="SlotFilesToDrop"/>).
    /// <paramref name="raceLibraries"/> are more files of <paramref name="library"/>'s library, one per other race and face folder an All races save
    /// writes lips for: each in the same library, at a game path of its own. With <paramref name="shareSameRaceFiles"/> race files with the same
    /// bytes share one file, written once and mapped at each of their game paths (<see cref="SameBytesWriters"/>).
    /// <paramref name="raceOwners"/> names, for each race copy in <paramref name="outputs"/> that an in-place save renames over a file the edited
    /// option maps, the file whose option it is (game path and mod-relative file): only that option's mappings take the copy. So it does for a
    /// no-target pair (<see cref="AnimationTimelineEdit.NoTargetPair"/>) renamed over the file the edited option maps there.
    /// <paramref name="facePacks"/> are the face packs the save puts into its own mod, by game path (<see cref="StageFacePacksAsync"/>); in place
    /// they go into the mod of <paramref name="facePacksFor"/>, the file the save edits (the captured clip's when null).
    /// <paramref name="ownFiles"/> are the added files of library sounds and effects copied into the mod, journaled as
    /// <see cref="AnimationFileChange.SharedDependency"/>; in place, one whose file in the added folder is there already (another clip's
    /// copy) gets a fresh name, so each save holds and undoes its own.
    /// In place, the added files of <paramref name="besideOwnFile"/> (an expression's timeline retimed for the face the save writes) are mapped
    /// only where the edited file's own file, as this save writes it, is mapped, not wherever its game path is (the mod's options for other faces).
    /// With <paramref name="everyMapping"/> (a mod's own file edited as that file, in place) each output takes every mapping of its file
    /// (<see cref="AnimationFileChange.EveryMapping"/>).
    /// </summary>
    public async Task<AnimationEditJournal> PrepareAsync(AnimationBakeRequest request, AnimationDependencyManifest manifest,
        ImmutableDictionary<string, byte[]> outputs, CancellationToken token,
        (string For, IReadOnlyDictionary<string, byte[]> Files, IReadOnlyDictionary<string, string>? Owners,
            IReadOnlyDictionary<string, AddedCopies>? Copies, IReadOnlyDictionary<string, string>? Aliases)? added = null,
        (string For, IReadOnlyList<Timeline.AtchManipulation> Atch)? manipulations = null, LibraryFile? library = null,
        IReadOnlyList<(Timeline.TimelineLibraryFile File, string ModRoot)>? libraryFiles = null,
        IReadOnlyList<ImcManipulation>? imc = null, (string For, IReadOnlyCollection<ushort> Sets)? dropSlots = null,
        IReadOnlyList<LibraryFile>? raceLibraries = null, IReadOnlyDictionary<string, (string GamePath, string File)>? raceOwners = null,
        IReadOnlyList<(string GamePath, byte[] Bytes)>? facePacks = null, string? facePacksFor = null, IReadOnlySet<string>? ownFiles = null,
        IReadOnlySet<string>? besideOwnFile = null, bool shareSameRaceFiles = false, bool everyMapping = false)
    {
        if (everyMapping && (request is not { Destination: AnimationDestination.InPlace, Operation: AnimationOperation.EditTimeline } || added != null))
            throw new InvalidDataException("A mod's file can only be edited in place, without added files.");
        if (raceLibraries is { Count: > 0 } && library == null)
            throw new InvalidDataException("Race library files need the main library file.");
        if (request.Destination == AnimationDestination.Library && (library == null || !outputs.IsEmpty || added != null || manipulations != null ||
                libraryFiles is { Count: > 0 } || facePacks is { Count: > 0 }))
            throw new InvalidDataException("A library save can only write the library file.");
        var journal = new AnimationEditJournal { Id = request.Id, Request = RecoveryRequest(request) };
        var dir = store.DirectoryFor(request.Id);
        Directory.CreateDirectory(dir);
        if (request.Destination == AnimationDestination.NewOption && request.Option == null)
            throw new InvalidDataException("No target option was specified.");
        if (AnimationBakeRules.IsCopy(request.Destination))
        {
            (journal.ModDirectory, journal.ModRoot) = await (copyTarget ?? CopyTargetAsync)(request);
            if (request.Option is { } option)
            {
                // A New option's group and name are checked against the mod as it is now; the commit's write checks them again.
                var meta = request.Destination == AnimationDestination.NewOption ? ModMetadata.LoadV4ModMetadata(journal.ModRoot) : null;
                if (option.Existing)
                    // An existing option must still be in the mod; whether its group is single-select decides what activation picks.
                    journal.OptionSingle = (request.Destination == AnimationDestination.NewOption ? AnimationOptionMeta.FindExisting(meta, option) : null)?.Single
                        ?? throw new InvalidDataException(AnimationOptionMeta.OptionGone);
                else if ((AnimationOptionMeta.GroupProblem(meta, option.Group) ?? AnimationOptionMeta.OptionNameProblem(meta, option.Group, option.Option, []))
                    is { } problem) throw new InvalidDataException(problem);
                else
                    // A new option in a single-select group (the clip's own) is picked on its own there.
                    journal.OptionSingle = AnimationOptionMeta.IsSingleGroup(meta, option.Group);
                journal.OptionFolder = AnimationOptionMeta.OptionFolder(journal.ModRoot,
                    request.Destination == AnimationDestination.NewOption ? AddedFolder : "", option.Option);
            }
        }
        // The dependency manifest is a read/validation graph used while baking.
        // It is not a list of files to copy into the result mod: that would pull
        // in every transitively resolved PAP, TMB, effect, skeleton, and other
        // resource, including files supplied by unrelated mods. A new animation
        // mod must contain only the clips that were actually baked. In-place
        // edits already have the same shape because `outputs` contains only the
        // selected clip and optional startup clip.
        var files = AnimationBakeRules.IsCopy(request.Destination)
            ? SelectNewModFiles(manifest, outputs)
            : outputs;
        // The game and Penumbra cannot refresh an animation resource from an
        // unchanged physical path once it has been cached, so a timeline edit,
        // skeleton repair or bone exclusion applied in place must land at a fresh
        // path each time instead of overwriting the original file.
        var renamesOutput = request.Destination == AnimationDestination.InPlace &&
            request.Operation is AnimationOperation.RepairSkeleton or AnimationOperation.ExcludeBones or AnimationOperation.EditTimeline;
        foreach (var (gamePath, bytes) in files)
        {
            token.ThrowIfCancellationRequested();
            string mod, root, target, relative, before; string? renamedFrom = null;
            (string GamePath, string File)? option = null;
            if (AnimationBakeRules.IsCopy(request.Destination))
            {
                mod = journal.ModDirectory; root = journal.ModRoot;
                // An option's file gets a fresh name each save: undo takes the folder away, and the game keeps a cached file by its path.
                relative = journal.OptionFolder is { } folder ? AnimationFileRename.NextRelativePath(folder + gamePath) : "files/" + gamePath;
                target = Path.GetFullPath(Path.Combine(root, relative)); before = "";
            }
            else
            {
                var source = manifest.Resources.Single(r => r.GamePath == gamePath);
                if (!AnimationResources.CanReplace(source)) throw new IOException($"{gamePath} cannot be overwritten in Penumbra. Choose Create new mod.");
                mod = source.ModDirectory!; root = source.ModRoot!; before = source.Hash;
                if ((File.GetAttributes(source.ResolvedPath) & FileAttributes.ReadOnly) != 0) throw new IOException($"{source.ResolvedPath} is read-only.");
                if (renamesOutput)
                {
                    renamedFrom = source.RelativePath!;
                    // A copy of an All races save moves to the copies' folder, so a shared file's other path gets a file of its own.
                    // Only its option's mappings take it, as they take a no-target pair's: another option (another role) mapping the same
                    // file keeps that file.
                    if (WritesBeside(request, gamePath))
                        option = raceOwners != null && raceOwners.TryGetValue(gamePath, out var owner) ? owner
                            : throw new InvalidDataException($"{gamePath} is missing its source option file.");
                    relative = IsRaceCopy(request, gamePath) ? RaceCopyRelative(gamePath) : AnimationFileRename.NextRelativePath(renamedFrom);
                    target = Path.GetFullPath(Path.Combine(root, relative));
                    if (File.Exists(target)) throw new IOException($"{target} already exists.");
                }
                else
                {
                    relative = source.RelativePath!;
                    target = source.ResolvedPath;
                }
            }
            TextureFiles.EnsureLocalPath(target);
            if (!PathRules.IsPathWithin(target, root)) throw new IOException("The output path is outside the mod folder.");
            var staged = Path.Combine(dir, journal.Files.Count + ".staged");
            await File.WriteAllBytesAsync(staged, bytes, token);
            var after = AnimationPap.Hash(bytes);
            if (AnimationPap.Hash(await File.ReadAllBytesAsync(staged, token)) != after) throw new IOException("The temporary output file could not be verified.");
            // A no-target pair is the edit's courtesy: what its path resolves to after the rename never fails the save, only its file is checked.
            journal.Files.Add(new AnimationFileChange(gamePath, target, mod, root, relative, before, after, "", staged, renamedFrom,
                RenamedFor: option?.GamePath, RenamedForFile: option?.File, RaceCopy: IsNoTargetPair(request, gamePath), EveryMapping: everyMapping));
        }
        if (added is { } extra)
        {
            // An instant startup is added beside its loop, which itself stays as it is.
            if (!files.ContainsKey(extra.For) && !(request.Destination == AnimationDestination.InPlace && files.IsEmpty &&
                    manifest.Resources.Any(r => r.GamePath == extra.For)))
                throw new InvalidDataException("Added files must belong to an edited animation.");
            foreach (var (gamePath, bytes) in extra.Files)
            {
                token.ThrowIfCancellationRequested();
                if (!AddedGamePath(gamePath, request) || files.ContainsKey(gamePath))
                    throw new InvalidDataException($"{gamePath} can't be added to the mod.");
                var owner = extra.Owners?.GetValueOrDefault(gamePath) ?? extra.For;
                // A race copy and a no-target pair play where the edited file does now, and in place so does a file that goes only with the
                // edited file's own (besideOwnFile): that file's rename is committed first, and the mappings follow it.
                var raceCopy = WritesBeside(request, gamePath);
                if (!AnimationDependencies.SafeGamePath(owner) || (files.ContainsKey(owner) && owner != extra.For && !raceCopy) || extra.Files.ContainsKey(owner))
                    throw new InvalidDataException($"{gamePath} can't be mapped beside {owner}.");
                string mod, root;
                var relative = AddedRelative(request, gamePath, journal.OptionFolder);
                if (AnimationBakeRules.IsCopy(request.Destination))
                {
                    mod = journal.ModDirectory; root = journal.ModRoot;
                }
                else
                {
                    var source = manifest.Resources.Single(r => r.GamePath == (raceCopy ? owner : extra.For));
                    mod = source.ModDirectory!; root = source.ModRoot!;
                    // A library copy another clip of the mod holds already, in an option this clip isn't in: this save writes its own.
                    if (ownFiles?.Contains(gamePath) == true && File.Exists(Path.GetFullPath(Path.Combine(root, relative))))
                        relative = AnimationFileRename.NextRelativePath(relative);
                }
                var copies = request.Destination == AnimationDestination.InPlace ? extra.Copies?.GetValueOrDefault(gamePath) : null;
                var ownFile = raceCopy || request.Destination == AnimationDestination.InPlace && besideOwnFile?.Contains(gamePath) == true;
                var ownerFile = ownFile ? journal.Files.FirstOrDefault(file => file.AddedFor == null && file.GamePath == owner)?.RelativePath
                    ?? throw new InvalidDataException($"{gamePath} can't be mapped beside {owner}.") : copies?.From;
                await StageAddedAsync(gamePath, bytes, mod, root, relative, owner, ownerFile, raceCopy);
                // The copies made from the original's other files share its game path, each in a file of its own.
                var number = 1;
                foreach (var (from, copy) in copies?.Others ?? ImmutableDictionary<string, byte[]>.Empty)
                    await StageAddedAsync(gamePath, copy, mod, root,
                        $"{Path.ChangeExtension(relative, null)}_{++number}{Path.GetExtension(relative)}", owner, from);
            }
            // The game paths that share an added file go after it, naming its target and staged copy.
            journal.Files.AddRange(Aliased(journal.Files, extra.Aliases, request));
        }
        if (SharesTarget(journal.Files))
            throw new IOException("Multiple edited paths share one source file. Choose Create new mod to separate them.");
        if (manipulations is { } atch && (atch.Atch.Count > 0 || imc is { Count: > 0 }))
        {
            if (!files.ContainsKey(atch.For)) throw new InvalidDataException("Manipulations must belong to an edited animation.");
            // A new mod can't take the source mod's override away: it carries the game's entry over it instead.
            var removes = request.Destination == AnimationDestination.InPlace;
            var edit = new AnimationManipulationEdit
            {
                For = atch.For,
                Added = [.. atch.Atch.Where(m => !(removes && m.Remove)).Select(Studio.Services.ModMetaWriter.AtchJson),
                         .. (imc ?? []).Where(m => !m.Remove).Select(m => m.Json())],
                // An IMC edit to take out has nothing to take out of a copy, which never had it.
                Removed = [.. atch.Atch.Where(m => removes && m.Remove).Select(Studio.Services.ModMetaWriter.AtchJson),
                           .. (imc ?? []).Where(m => removes && m.Remove).Select(m => m.Json())],
            };
            if (AnimationBakeRules.IsCopy(request.Destination))
                (edit.ModDirectory, edit.ModRoot) = (journal.ModDirectory, journal.ModRoot);
            else
            {
                var source = manifest.Resources.Single(r => r.GamePath == atch.For);
                if (!AnimationResources.CanReplace(source)) throw new IOException($"{atch.For} cannot be overwritten in Penumbra. Choose Create new mod.");
                (edit.ModDirectory, edit.ModRoot) = (source.ModDirectory!, source.ModRoot!);
            }
            journal.Manipulations = edit;
        }
        if (dropSlots is { Sets.Count: > 0 } drop && request.Destination == AnimationDestination.InPlace)
        {
            var source = manifest.Resources.Single(r => r.GamePath == drop.For);
            if (!AnimationResources.CanReplace(source)) throw new IOException($"{drop.For} cannot be overwritten in Penumbra. Choose Create new mod.");
            journal.DroppedFiles = SlotFilesToDrop(source.ModRoot!, source.ModDirectory!, drop.For, drop.Sets);
        }
        await StageTwinsAsync(journal, request, dir, token);
        if (facePacks is { Count: > 0 }) await StageFacePacksAsync(journal, request, manifest, facePacks, facePacksFor, dir, token);
        if (library != null) journal.Library = await StageLibraryAsync(journal, library, dir, token);
        if (raceLibraries is { Count: > 0 }) await StageRaceLibrariesAsync(journal, library!, raceLibraries, dir, token, shareSameRaceFiles);
        if (libraryFiles is { Count: > 0 }) await StageLibraryFilesAsync(journal, libraryFiles, dir, token);
        store.Save(journal);
        return journal;

        // Stages a file the edit adds, mapped beside its owner: only where the owner is ownerFile, when there is one.
        async Task StageAddedAsync(string gamePath, byte[] bytes, string mod, string root, string relative, string owner, string? ownerFile, bool raceCopy = false)
        {
            var target = Path.GetFullPath(Path.Combine(root, relative));
            TextureFiles.EnsureLocalPath(target);
            if (!PathRules.IsPathWithin(target, root)) throw new IOException("The output path is outside the mod folder.");
            if (File.Exists(target)) throw new IOException($"{target} already exists.");
            var staged = Path.Combine(dir, journal.Files.Count + ".staged");
            await File.WriteAllBytesAsync(staged, bytes, token);
            var after = AnimationPap.Hash(bytes);
            if (AnimationPap.Hash(await File.ReadAllBytesAsync(staged, token)) != after) throw new IOException("The temporary output file could not be verified.");
            journal.Files.Add(new AnimationFileChange(gamePath, target, mod, root, relative, "", after, "", staged,
                AddedFor: owner, AddedForFile: ownerFile, RaceCopy: raceCopy, SharedDependency: ownFiles?.Contains(gamePath) == true));
        }
    }

    /// <summary>
    /// Stages each written clip's silent twin (<see cref="Timeline.SilentTwin"/>) beside it, at the clip's game path. A twin the mod
    /// already maps for the clip is renamed in place on any save, stripped from the new output; a timeline save stages a new one where
    /// the mod's Sounds and effects switch can take it (<see cref="SilentTwinMeta.Place"/>: not in a Combining group or a full one). A save
    /// that takes out the clip's last sound and effect stages none: the commit takes its twin out. A timeline save with <see cref="AnimationBakeRequest.SilentTwin"/>
    /// off stages none either, nor does a mod's file edited as that file (<see cref="AnimationFileChange.EveryMapping"/>), which only keeps the
    /// twins it has at any of its game paths. A rebake of a clip without a twin reads nothing.
    /// </summary>
    private static async Task StageTwinsAsync(AnimationEditJournal journal, AnimationBakeRequest request, string dir, CancellationToken token)
    {
        var timeline = request.Operation == AnimationOperation.EditTimeline;
        var inPlace = request.Destination == AnimationDestination.InPlace;
        var clips = journal.Files.Where(TwinClip).ToList();
        // In place: each mod's meta.json as it is now, read once; null for a mod without one, which maps nothing.
        var current = new Dictionary<string, JsonObject?>(StringComparer.OrdinalIgnoreCase);
        JsonObject? Current(string root) => current.TryGetValue(root, out var meta) ? meta
            : current[root] = File.Exists(Path.Combine(root, "meta.json")) ? ModMetadata.LoadV4ModMetadata(root) : null;
        // A copy: its mod's meta.json as the save's own write leaves it, the new mod's or the mod's with the new option.
        JsonObject? written = null;
        JsonObject Written() => written ??= request.Destination == AnimationDestination.NewOption
            ? request.Option!.Existing
                ? AnimationOptionMeta.MergeIntoOption(ModMetadata.LoadV4ModMetadata(journal.ModRoot), request.Option, MappedFiles(journal.Files), new JsonArray()).Meta
                : AnimationOptionMeta.AddOption(ModMetadata.LoadV4ModMetadata(journal.ModRoot), request.Option, MappedFiles(journal.Files), new JsonArray()).Meta
            : NewModMetadata(journal, "[]", null);
        foreach (var clip in clips)
        {
            token.ThrowIfCancellationRequested();
            var before = clip.RenamedFromRelativePath ?? clip.RelativePath;
            IReadOnlyList<string> existing = !inPlace || Current(clip.ModRoot) is not { } now ? []
                : !clip.EveryMapping ? SilentTwinMeta.Twins(now, clip.GamePath, before, SilentTwinMeta.SameFileIn(clip.ModRoot))
                : [.. ModMetadata.GamePathsOf(now, before).SelectMany(path => SilentTwinMeta.Twins(now, path, before, SilentTwinMeta.SameFileIn(clip.ModRoot)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)];
            string? fresh = null;
            if (existing.Count == 0)
            {
                if (!timeline || !request.SilentTwin || clip.EveryMapping) continue;
                fresh = AnimationFileRename.NextRelativePath(TwinFolder(journal, request, clip.GamePath) + clip.GamePath);
                var meta = !inPlace ? Written() : Current(clip.ModRoot) is not { } mod ? null
                    : clip.AddedFor == null ? mod : MappedBeside(mod, clip, journal.Files);
                var relative = inPlace ? before : clip.RelativePath;
                if (meta == null || SilentTwinMeta.Place(meta, clip.GamePath, relative, fresh,
                        sameFile: SilentTwinMeta.SameFileIn(inPlace ? clip.ModRoot : journal.ModRoot)).Edits.Count == 0) continue;
            }
            var output = await File.ReadAllBytesAsync(clip.Staged, token);
            byte[]? stripped;
            // A timeline that can't be read refuses the save only when a twin must be kept in step; otherwise the clip gets none.
            try { stripped = request.SilentTwin ? Timeline.SilentTwin.Strip(output) : null; }
            catch (InvalidDataException) when (existing.Count == 0) { continue; }
            if (stripped == null)
            {
                // The clip's last sound and effect went: the commit takes its twins out, so each one there must be free to go.
                foreach (var old in existing.Select(old => Path.GetFullPath(Path.Combine(clip.ModRoot, old))))
                    if (PathRules.IsPathWithin(old, clip.ModRoot) && File.Exists(old) && (File.GetAttributes(old) & FileAttributes.ReadOnly) != 0)
                        throw new IOException($"{old} is read-only.");
                continue;
            }
            if (fresh != null) await StageTwinAsync(clip, fresh, null, stripped);
            else foreach (var old in existing) await StageTwinAsync(clip, AnimationFileRename.NextRelativePath(old), old, stripped);
        }

        // A twin beside its clip, in the clip's mod: a new file, or the file at renamedFrom under a fresh name. A mapped twin whose
        // file is gone is staged as a new one: the commit maps the new file in its place.
        async Task StageTwinAsync(AnimationFileChange clip, string relative, string? renamedFrom, byte[] bytes)
        {
            var target = Path.GetFullPath(Path.Combine(clip.ModRoot, relative));
            TextureFiles.EnsureLocalPath(target);
            if (!PathRules.IsPathWithin(target, clip.ModRoot)) throw new IOException("The output path is outside the mod folder.");
            if (File.Exists(target)) throw new IOException($"{target} already exists.");
            var before = "";
            if (renamedFrom != null)
            {
                var old = Path.GetFullPath(Path.Combine(clip.ModRoot, renamedFrom));
                if (!PathRules.IsPathWithin(old, clip.ModRoot)) throw new IOException("The output path is outside the mod folder.");
                TextureFiles.EnsureLocalPath(old);
                if (!File.Exists(old)) renamedFrom = null;
                else
                {
                    if ((File.GetAttributes(old) & FileAttributes.ReadOnly) != 0) throw new IOException($"{old} is read-only.");
                    before = HashFile(old);
                }
            }
            var staged = Path.Combine(dir, journal.Files.Count + ".staged");
            await File.WriteAllBytesAsync(staged, bytes, token);
            var after = AnimationPap.Hash(bytes);
            if (AnimationPap.Hash(await File.ReadAllBytesAsync(staged, token)) != after) throw new IOException("The temporary output file could not be verified.");
            journal.Files.Add(new AnimationFileChange(clip.GamePath, target, clip.ModDirectory, clip.ModRoot, relative, before, after, "", staged,
                renamedFrom, RaceCopy: clip.RaceCopy, Twin: true, TwinOf: clip.RelativePath, EveryMapping: clip.EveryMapping && renamedFrom != null));
        }
    }

    /// <summary>
    /// Whether a journal entry is a clip that may have a silent twin: a PAP the save writes, not an alias, not a face pack, and not a
    /// game prop slot's weapon.pap, whose clips only move a bending prop.
    /// </summary>
    internal static bool TwinClip(AnimationFileChange file) => file.AliasOf == null && !file.FacePack &&
        file.GamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) && Timeline.GearPropSlots.OfFile(file.GamePath) == null;

    /// <summary>
    /// Stages the face packs a save puts into its own mod (<see cref="ModFacePackMeta"/>), after the twins: each under a fresh name in the
    /// faces folder, never an option's, mapped only by the commit's Expressions and lip sync group. A pack whose bytes are the file the group
    /// maps at its game path already stages nothing: the save plays that file, so undoing the save that wrote it waits for this one
    /// (<see cref="AnimationEditJournal.ReusedFiles"/>). Refused while the mod's group has no On option, which would map none of them.
    /// </summary>
    private static async Task StageFacePacksAsync(AnimationEditJournal journal, AnimationBakeRequest request, AnimationDependencyManifest manifest,
        IReadOnlyList<(string GamePath, byte[] Bytes)> packs, string? packsFor, string dir, CancellationToken token)
    {
        var (mod, root) = FacePackMod(journal, request, manifest, packsFor);
        // A new mod has no meta.json yet, so no group.
        var meta = request.Destination == AnimationDestination.NewMod ? null : ModMetadata.LoadV4ModMetadata(root);
        if (meta != null && ModFacePackMeta.OnMissing(meta))
            throw new InvalidOperationException(ModFacePackMeta.RefuseOff);
        var mapped = meta == null ? new Dictionary<string, string>() : ModFacePackMeta.PackFiles(meta);
        var seen = new List<string>();
        foreach (var (gamePath, bytes) in packs)
        {
            token.ThrowIfCancellationRequested();
            if (!ModFacePackMeta.IsPackPath(gamePath) || !AnimationDependencies.SafeGamePath(gamePath) || seen.Any(other => ModPaths.SameGamePath(other, gamePath)) ||
                journal.Files.Any(file => ModPaths.SameGamePath(file.GamePath, gamePath)))
                throw new InvalidDataException($"{gamePath} can't be added to the mod.");
            seen.Add(gamePath);
            var after = AnimationPap.Hash(bytes);
            if (mapped.FirstOrDefault(pair => ModPaths.SameGamePath(pair.Key, gamePath)).Value is { } current &&
                Path.GetFullPath(Path.Combine(root, current.Trim().TrimStart('/', '\\'))) is var file && PathRules.IsPathWithin(file, root) &&
                File.Exists(file) && HashFile(file) == after)
            {
                if (!journal.ReusedFiles.Contains(gamePath, StringComparer.OrdinalIgnoreCase)) journal.ReusedFiles.Add(gamePath);
                continue;
            }
            var relative = AnimationFileRename.NextRelativePath(ModFacePackMeta.Folder + gamePath);
            var target = Path.GetFullPath(Path.Combine(root, relative));
            TextureFiles.EnsureLocalPath(target);
            if (!PathRules.IsPathWithin(target, root)) throw new IOException("The output path is outside the mod folder.");
            if (File.Exists(target)) throw new IOException($"{target} already exists.");
            var staged = Path.Combine(dir, journal.Files.Count + ".staged");
            await File.WriteAllBytesAsync(staged, bytes, token);
            if (AnimationPap.Hash(await File.ReadAllBytesAsync(staged, token)) != after) throw new IOException("The temporary output file could not be verified.");
            journal.Files.Add(new AnimationFileChange(gamePath, target, mod, root, relative, "", after, "", staged, FacePack: true));
        }
    }

    /// <summary>
    /// The mod a save's face packs go in: a copy's own; in place, the mod of the file the save edits (<paramref name="edited"/>, else the
    /// captured clip: a startup or an expression's own timeline is another file), whatever other mods the save writes.
    /// </summary>
    private static (string ModDirectory, string ModRoot) FacePackMod(AnimationEditJournal journal, AnimationBakeRequest request,
        AnimationDependencyManifest manifest, string? edited)
    {
        if (AnimationBakeRules.IsCopy(request.Destination))
            return (journal.ModDirectory, journal.ModRoot);
        var path = edited ?? request.Capture.Clip.GamePath;
        return manifest.Resources.FirstOrDefault(r => ModPaths.SameGamePath(r.GamePath, path)) is { } clip &&
               AnimationResources.CanReplace(clip) ? (clip.ModDirectory!, clip.ModRoot!) : throw new InvalidDataException("This clip isn't from a mod.");
    }

    /// <summary>Where a new twin of the clip at <paramref name="gamePath"/> goes: a no_sounds folder beside where the save puts the clip.</summary>
    internal static string TwinFolder(AnimationEditJournal journal, AnimationBakeRequest request, string gamePath) =>
        IsRaceCopy(request, gamePath) ? RaceCopies.Folder + "no_sounds/"
        : !AnimationBakeRules.IsCopy(request.Destination) ? SilentTwinMeta.Folder
        : (journal.OptionFolder ?? "files/") + "no_sounds/";

    /// <summary>
    /// A copy of <paramref name="meta"/> with <paramref name="file"/>, a file an in-place save adds, mapped as <see cref="WriteAdded"/> maps
    /// it: wherever its owner is, or only where its owner is its AddedForFile, found at that file's path from before the save.
    /// </summary>
    private static JsonObject MappedBeside(JsonObject meta, AnimationFileChange file, IReadOnlyList<AnimationFileChange> files)
    {
        var result = (JsonObject)meta.DeepClone();
        var owner = file.AddedFor!;
        var ownerFile = file.AddedForFile is not { } named ? null
            : files.FirstOrDefault(f => f.AddedFor == null && !f.Twin && f.GamePath == owner && SameModFile(f.RelativePath, named))
                is { RenamedFromRelativePath: { } from } ? from : named;
        var containers = new List<JsonObject>();
        if (result["DefaultData"] is JsonObject defaults) containers.Add(defaults);
        foreach (var group in (result["Groups"] as JsonArray)?.OfType<JsonObject>() ?? [])
            containers.AddRange(new[] { group["Options"], group["Containers"] }.OfType<JsonArray>().SelectMany(list => list.OfType<JsonObject>()));
        var switchOptions = SilentTwinMeta.SwitchOptions(result);
        foreach (var container in containers.Where(container => !switchOptions.Contains(container)))
            if (container["Files"] is JsonObject mapped && !mapped.Any(pair => ModPaths.SameGamePath(pair.Key, file.GamePath)) &&
                mapped.Any(pair => ModPaths.SameGamePath(pair.Key, owner) && (ownerFile == null || SameModFile(ModJson.JsonString(pair.Value) ?? "", ownerFile))))
                mapped[file.GamePath] = file.RelativePath;
        return result;
    }

    /// <summary>
    /// A copy's mod: for New mod a folder in Penumbra's mod folder that isn't there yet; for New option the folder of the
    /// option's mod, which Penumbra must have at that place.
    /// </summary>
    private async Task<(string Directory, string Root)> CopyTargetAsync(AnimationBakeRequest request)
    {
        if (request.Destination == AnimationDestination.NewOption)
        {
            var mod = request.Option!.ModDirectory;
            if (!ModPaths.IsSafeModName(mod)) throw new InvalidDataException("Invalid animation recovery target.");
            var modsRoot = await animationMods.AnimationModRootAsync();
            TextureFiles.EnsureLocalPath(modsRoot);
            var modRoot = Path.GetFullPath(Path.Combine(modsRoot, mod));
            await animationMods.CheckAnimationModRootAsync(mod, modRoot);
            return (mod, modRoot);
        }
        if (!ModPaths.IsSafeNewModName(request.ModName)) throw new InvalidDataException("Choose a valid, unused mod name.");
        var root = await animationMods.AnimationModRootAsync();
        TextureFiles.EnsureLocalPath(root);
        var newRoot = Path.GetFullPath(Path.Combine(root, request.ModName));
        if (!PathRules.IsPathWithin(newRoot, root) || Directory.Exists(newRoot))
            throw new IOException("That mod folder already exists. Choose a different name.");
        return (request.ModName, newRoot);
    }

    /// <summary>
    /// An added copy whose original the edited mod maps to several files (one per option): <paramref name="From"/>
    /// is the file it was made from, <paramref name="Others"/> the copies made the same way from the others, by file.
    /// </summary>
    internal sealed record AddedCopies(string From, IReadOnlyDictionary<string, byte[]> Others);

    /// <summary>Where an in-place edit puts the files it adds, inside the edited animation's mod.</summary>
    internal const string AddedFolder = "instant_edit/";

    /// <summary>Whether <paramref name="gamePath"/> is a copy <paramref name="request"/>'s All races save writes.</summary>
    internal static bool IsRaceCopy(AnimationBakeRequest? request, string gamePath) =>
        request is { Operation: AnimationOperation.EditTimeline, Timeline: { } edit } && edit.RaceCopies.Contains(gamePath, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="gamePath"/> is the other half of the no-target pair <paramref name="request"/>'s save writes (see <see cref="NoTargetPairs"/>).</summary>
    internal static bool IsNoTargetPair(AnimationBakeRequest? request, string gamePath) =>
        request is { Operation: AnimationOperation.EditTimeline, Timeline.NoTargetPair: { } pair } && string.Equals(pair, gamePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="gamePath"/> is a PAP <paramref name="request"/>'s save writes beside the edited file, a race copy or a no-target pair: added, it maps
    /// only where the edited file's own file is; renamed in place, only in the option <c>raceOwners</c> names (see <see cref="PrepareAsync"/>).
    /// </summary>
    internal static bool WritesBeside(AnimationBakeRequest? request, string gamePath) => IsRaceCopy(request, gamePath) || IsNoTargetPair(request, gamePath);

    /// <summary>A race copy's file in its mod, under a fresh name each save: the game keeps a cached file by its physical path.</summary>
    internal static string RaceCopyRelative(string gamePath) => AnimationFileRename.NextRelativePath(RaceCopies.Folder + gamePath);

    /// <summary>
    /// Where a file <paramref name="request"/> adds goes in its mod. A save into an option puts it in <paramref name="optionFolder"/>
    /// under a fresh name, all but a race copy, which stays in the copies' folder so a later All races save still finds it.
    /// In place, a game prop slot's file and a no-target pair get a fresh name too: the game keeps a cached file by its path, and an earlier
    /// save's is taken out, or another option's pair is there.
    /// </summary>
    internal static string AddedRelative(AnimationBakeRequest request, string gamePath, string? optionFolder = null) =>
        IsRaceCopy(request, gamePath) ? RaceCopyRelative(gamePath)
        : optionFolder != null ? AnimationFileRename.NextRelativePath(optionFolder + gamePath)
        : request.Destination == AnimationDestination.NewMod ? "files/" + gamePath
        : Timeline.GearPropSlots.OfFile(gamePath) != null || IsNoTargetPair(request, gamePath) ? AnimationFileRename.NextRelativePath(AddedFolder + gamePath)
        : AddedFolder + gamePath;

    /// <summary>
    /// The kinds of file an edit may add: sounds, effects and what effects use, a prop's private copy (the model,
    /// materials and textures of a weapon body in b9000..b9999, which the game doesn't ship), for a timeline edit of
    /// <paramref name="request"/>'s startup that startup's own animation (an instant startup beside its loop), and
    /// the copies its All races save lists and the no-target pair it writes, and a bending prop's game prop slot files (<see cref="Timeline.GearPropSlots.OfFile"/>).
    /// </summary>
    internal static bool AddedGamePath(string gamePath, AnimationBakeRequest? request = null) => AnimationDependencies.SafeGamePath(gamePath) &&
        (Path.GetExtension(gamePath).ToLowerInvariant() is ".scd" or ".avfx" or ".atex" or ".tmb" ||
         Path.GetExtension(gamePath).ToLowerInvariant() is ".mdl" or ".mtrl" or ".tex" && PrivatePropBody.IsMatch(gamePath) ||
         Timeline.GearPropSlots.OfFile(gamePath) != null ||
         request is { Operation: AnimationOperation.EditTimeline, Timeline.Startup: true, Capture.Startup: { } startup } &&
         string.Equals(gamePath, startup.GamePath, StringComparison.OrdinalIgnoreCase) &&
         gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) ||
         WritesBeside(request, gamePath) && gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase));

    /// <summary>A weapon body in b9000..b9999, which the game doesn't ship: where a prop's private copy goes (the Preview's rule too).</summary>
    internal static readonly System.Text.RegularExpressions.Regex PrivatePropBody = new(@"^chara/weapon/w\d{4}/obj/body/b9\d{3}/",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// The journal entries of <paramref name="aliases"/> (alias game path to the added game path it shares): each is its
    /// file's entry at the alias's game path, so it names the same target, relative path and staged copy. Refused unless
    /// the alias may be added, is no path the edit writes already, and shares exactly one added file of the same kind.
    /// </summary>
    internal static List<AnimationFileChange> Aliased(IReadOnlyList<AnimationFileChange> files, IReadOnlyDictionary<string, string>? aliases,
        AnimationBakeRequest? request = null)
    {
        var result = new List<AnimationFileChange>();
        foreach (var (alias, target) in (aliases ?? ImmutableDictionary<string, string>.Empty).OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!AddedGamePath(alias, request) || files.Any(f => ModPaths.SameGamePath(f.GamePath, alias)) ||
                !string.Equals(Path.GetExtension(alias), Path.GetExtension(target), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{alias} can't be added to the mod.");
            var shared = files.Where(f => f.AddedFor != null && f.AliasOf == null && string.Equals(f.GamePath, target, StringComparison.Ordinal)).ToArray();
            if (shared.Length != 1) throw new InvalidDataException($"{alias} must map to a single added file.");
            result.Add(shared[0] with { GamePath = alias, AliasOf = target });
        }
        return result;
    }

    /// <summary>Whether two entries that write a file write the same one; aliases write none, and twins are left out.</summary>
    internal static bool SharesTarget(IEnumerable<AnimationFileChange> files)
    {
        var written = files.Where(f => f.AliasOf == null && !f.Twin).Select(f => f.Target).ToArray();
        return written.Distinct(StringComparer.OrdinalIgnoreCase).Count() != written.Length;
    }

    /// <summary>The game paths that map to <paramref name="file"/>'s target: its own, then its aliases'.</summary>
    private static List<(string GamePath, string RelativePath)> Mappings(AnimationFileChange file, IReadOnlyList<AnimationFileChange> files) =>
    [
        (file.GamePath, file.RelativePath),
        .. files.Where(f => f.AliasOf is { } of && string.Equals(of, file.GamePath, StringComparison.Ordinal) &&
                string.Equals(f.Target, file.Target, StringComparison.OrdinalIgnoreCase))
            .Select(f => (f.GamePath, f.RelativePath)),
    ];

    /// <summary>
    /// Commits a file the edit added: writes it from its staged copy and, in place, maps it and the aliases that
    /// share it wherever its owner is, in one write of meta.json. An alias is written and mapped with its file.
    /// A library file copied in (<see cref="AnimationFileChange.SharedDependency"/>) maps only where the owner's options lack its path.
    /// </summary>
    internal static void WriteAdded(AnimationFileChange file, IReadOnlyList<AnimationFileChange> files, bool inPlace)
    {
        if (file.AddedFor is not { } owner || file.BeforeHash.Length > 0) throw new InvalidDataException("Invalid animation recovery target.");
        if (file.AliasOf != null) return;
        if (File.Exists(file.Target)) throw new IOException($"Another operation created {file.Target}.");
        RequireHash(file.Staged, file.AfterHash);
        Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
        AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
        // An added file plays wherever its owner is: every option that maps the
        // animation, or the original of a copy, maps it too. A new mod's metadata maps it.
        if (inPlace)
            ModMetadata.AddAnimationResourceMappings(file.ModRoot, owner, Mappings(file, files), file.AddedForFile, fillOnly: file.SharedDependency);
    }

    /// <summary>Before an in-place undo writes anything: an added file still there must be what this edit wrote. An alias has no file of its own.</summary>
    internal static void CheckAddedUndo(AnimationFileChange file)
    {
        // Gone already means undone; otherwise only remove what this edit wrote.
        if (file.AliasOf == null && File.Exists(file.Target)) RequireHash(file.Target, file.AfterHash);
    }

    /// <summary>
    /// Undoes an added file in place: the mappings of its aliases and its own go in one write of meta.json, then the file.
    /// An alias's mapping goes with its file's, and it deletes nothing. True when a file was deleted.
    /// </summary>
    internal static bool UndoAdded(AnimationFileChange file, IReadOnlyList<AnimationFileChange> files)
    {
        if (file.AliasOf != null) return false;
        ModMetadata.RemoveAnimationResourceMappings(file.ModRoot, Mappings(file, files));
        if (!File.Exists(file.Target)) return false;
        File.Delete(file.Target);
        return true;
    }

    internal static AnimationBakeRequest RecoveryRequest(AnimationBakeRequest request)
    {
        AnimationClip Compact(AnimationClip clip) => clip.Resolution is { } resolution ? clip with
        {
            Resolution = resolution with
            {
                Candidates = resolution.Selected is { } selected ? [selected] : [],
                // A rebuild for another race retargets onto that race's standard, never the clip's own.
                Standards = request.RepairModel != null ? [] : [.. resolution.Standards.Where(s => s.Standard == request.RepairTarget)],
                ActorStandards = request.RepairModel != null ? [.. resolution.ActorStandards.Where(s => s.Standard == request.RepairTarget)] : [],
            },
        } : clip;
        return request with { Capture = request.Capture with { Clip = Compact(request.Capture.Clip),
            Startup = request.Capture.Startup == null ? null : Compact(request.Capture.Startup) },
            Timeline = request.Timeline is { } edit ? edit with { Motion = MotionCopies.Saved(edit.Motion) } : null };
    }

    internal static ImmutableDictionary<string, byte[]> SelectNewModFiles(
        AnimationDependencyManifest manifest, ImmutableDictionary<string, byte[]> outputs)
    {
        if (outputs.Keys.Any(path => !manifest.Files.ContainsKey(path)))
            throw new InvalidDataException("An edited animation is missing from the captured files.");
        return outputs;
    }

    public async Task CommitAsync(AnimationEditJournal journal, AnimationDependencyManifest manifest,
        Func<Task> checkActor, Action<string> status, CancellationToken token)
    {
        try { await CommitCoreAsync(journal, manifest, checkActor, status, token); }
        // Refused or cancelled before any file was written: nothing was saved and nothing needs undoing.
        catch (Exception error) when (journal.State == "Prepared")
        {
            journal.State = "FilesUndone";
            journal.Message = error is OperationCanceledException ? "Cancelled before saving." : error.Message;
            store.Save(journal);
            throw;
        }
    }

    private async Task CommitCoreAsync(AnimationEditJournal journal, AnimationDependencyManifest manifest,
        Func<Task> checkActor, Action<string> status, CancellationToken token)
    {
        await animationMods.AnimationExportAsync(async () =>
        {
            await checkActor();
            await resources.CheckAsync(journal.Request.Capture.CollectionId, manifest.Resources, token);
            if (AnimationBakeRules.IsCopy(journal.Request.Destination))
            {
                var metadata = AnimationMetadata.Applicable(
                    AnimationMetadata.Decode(await animationMods.AnimationMetadataAsync(journal.Request.Capture.CollectionId, journal.Request.Capture.ActorIndex)),
                    journal.Files.Where(file => file.AddedFor == null && !file.Twin && !file.FacePack).Select(file => file.GamePath)).ToJsonString();
                if (metadata != manifest.ManipulationsJson) throw new IOException("The collection changed during baking. Refresh and retry.");
            }
            ValidateTargets(journal);
            ValidateDroppedFiles(journal);
            if (journal.Request.Destination is AnimationDestination.InPlace or AnimationDestination.NewOption)
                foreach (var group in journal.Files.GroupBy(f => (f.ModDirectory, f.ModRoot)))
                    await animationMods.CheckAnimationModRootAsync(group.Key.ModDirectory, group.Key.ModRoot);
            if (journal.Library is { } library) await CheckLibraryAsync(journal, library);
            // Sound and effect libraries, for every destination: still where Penumbra has them, and still free at each path.
            foreach (var file in journal.LibraryFiles) ValidateLibraryFile(journal, file);
            foreach (var group in journal.LibraryFiles.GroupBy(f => (f.ModDirectory, f.ModRoot)))
                await animationMods.CheckAnimationModRootAsync(group.Key.ModDirectory, group.Key.ModRoot);
            foreach (var file in journal.LibraryFiles) CheckLibraryFileFree(journal, file);
            // Dependency and metadata reads can span several ticks; recheck the live destination last.
            await checkActor();
            token.ThrowIfCancellationRequested();
            status("Committing validated animation files");
            journal.State = "Committing"; store.Save(journal);
            // Cancellation ends here: complete or roll back this durable transaction.
            try
            {
                if (journal.Request.Destination == AnimationDestination.NewMod)
                {
                    if (Directory.Exists(journal.ModRoot)) throw new IOException("Another operation created the new mod folder.");
                    Directory.CreateDirectory(journal.ModRoot);
                    AnimationJournalStore.WriteAtomic(Path.Combine(journal.ModRoot, ".instant-edit-animation.json"), JsonSerializer.SerializeToUtf8Bytes(new { Id = journal.Id }));
                }
                // An earlier save's slot files go first: the save's own files take their game paths. Their backups stay beside the
                // journal (the backup store takes no skeletons).
                if (journal.Request.Destination == AnimationDestination.InPlace)
                    DropSlotFiles(journal, file => DroppedBackup(store.DirectoryFor(journal.Id), file), () => store.Save(journal));
                for (var i = 0; i < journal.Files.Count; i++)
                {
                    var file = journal.Files[i];
                    // An alias writes nothing of its own: its file's entry is checked again here.
                    if (file.AliasOf == null) ValidateTarget(journal, file);
                    // The face packs go with their group, off the game thread (WriteFacePacks).
                    if (file.FacePack) continue;
                    if (file.AddedFor != null)
                    {
                        WriteAdded(file, journal.Files, journal.Request.Destination == AnimationDestination.InPlace);
                        continue;
                    }
                    // A renamed output writes to a fresh path, so the file carrying the
                    // pre-edit bytes to verify and back up is the old path, not the target.
                    var renamed = file.RenamedFromRelativePath is { Length: > 0 };
                    var preEditTarget = renamed ? OldTargetPath(file) : file.Target;
                    if (file.BeforeHash.Length > 0)
                    {
                        RequireHash(preEditTarget, file.BeforeHash);
                        var backup = backups.Create(preEditTarget, file.ModDirectory, renamed ? file.RenamedFromRelativePath! : file.RelativePath);
                        RequireHash(backup, file.BeforeHash);
                        journal.Files[i] = file = file with { Backup = backup }; store.Save(journal);
                        // A twin's game path resolves to its clip: only the Sounds and effects switch maps the twin. A mod's file edited as
                        // that file may be of an option that is off: its rename checks that the mod still maps it.
                        if (!file.Twin && !file.EveryMapping)
                        {
                            var mapping = await animationMods.ResolveAnimationPathAsync(journal.Request.Capture.CollectionId, file.GamePath);
                            if (!PathRules.SamePhysicalPath(mapping, preEditTarget)) throw new IOException($"The mapping for {file.GamePath} changed while saving.");
                        }
                        RequireHash(preEditTarget, file.BeforeHash);
                        if (renamed && File.Exists(file.Target)) throw new IOException($"Another operation created {file.Target}.");
                    }
                    else if (File.Exists(file.Target)) throw new IOException($"Another operation created {file.Target}.");
                    RequireHash(file.Staged, file.AfterHash);
                    Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
                    AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
                    if (renamed) FinishRename(file, journal.Files);
                }
                // Attach overrides play wherever the animation does; the journal learns what each option held first.
                if (journal.Manipulations is { } atch && atch.Added.Count + atch.Removed.Count > 0 &&
                    journal.Request.Destination == AnimationDestination.InPlace)
                    ModMetadata.AddAnimationManipulations(atch.ModRoot, atch.For, atch.Added, changes =>
                    {
                        atch.Changes = [.. changes];
                        store.Save(journal);
                    }, atch.Removed);
                if (journal.Request.Destination == AnimationDestination.NewOption)
                    WriteOptionMetadata(journal, manifest.ManipulationsJson);
                // Read on the game thread, before the writes below leave it.
                var by = author?.Invoke();
                if (journal.Request.Destination == AnimationDestination.NewMod)
                {
                    var metadata = NewModMetadata(journal, manifest.ManipulationsJson, by);
                    AnimationJournalStore.WriteAtomic(
                        Path.Combine(journal.ModRoot, "meta.json"),
                        JsonSerializer.SerializeToUtf8Bytes(metadata));
                }
                // The Sounds and effects switch goes after every clip's rename, then the Expressions and lip sync group last of the save's
                // own writes to meta.json; a new mod's files are hashed after them, as they may delete a twin or pack nothing can take.
                WriteTwinMetadata(journal);
                // Off the game thread (the actor check leaves the commit there): an All races save writes a pack for each face folder.
                if (journal.Files.Any(f => f.FacePack))
                    await Task.Run(() =>
                    {
                        WriteFacePacks(journal);
                        if (journal.Request.Destination == AnimationDestination.NewMod) journal.ModFileHashes = ModHashes(journal.ModRoot);
                    });
                else if (journal.Request.Destination == AnimationDestination.NewMod) journal.ModFileHashes = ModHashes(journal.ModRoot);
                // The library goes after the save's own files, so a stop before it leaves nothing of it to undo; its race files after it.
                // Off the game thread: an All races save writes a few hundred files.
                if (journal.Library != null)
                    await Task.Run(() => WriteLibrary(journal, by));
                if (journal.LibraryFiles.Count > 0) WriteLibraryFiles(journal);
                journal.State = "Committed"; store.Save(journal);
                await checkActor();
                status("Activating and verifying animation resources");
                await animationMods.ActivateAnimationAsync(journal, () => store.Save(journal));
                // The race files are resolved in one framework call: a save can write a few hundred of them.
                var races = await animationMods.ResolveAnimationPathsAsync(journal.Request.Capture.CollectionId,
                    journal.RaceLibraries.Select(race => race.File.GamePath));
                await VerifyActivationAsync([.. journal.Files, .. Libraries(journal).Select(written => written.File)],
                    path => races.TryGetValue(path, out var resolved) ? Task.FromResult(resolved)
                        : animationMods.ResolveAnimationPathAsync(journal.Request.Capture.CollectionId, path),
                    file => RequireHash(file.Target, file.AfterHash),
                    // A mod's files edited as files are saved many in a row: the run redraws once at its end.
                    () => journal.Files.Any(file => file.EveryMapping) ? Task.CompletedTask
                        : animationMods.RedrawAnimationAsync(journal.Request.Capture.ActorIndex));
                if (journal.Request.Destination == AnimationDestination.NewMod) journal.ModFileHashes = ModHashes(journal.ModRoot);
                // Activated and verified: the library files stay from here on, also on Undo last save.
                journal.LibraryFilesKept = true;
                journal.State = "Activated"; store.Save(journal);
            }
            catch (Exception error)
            {
                // Rolled back (even when only saving the Activated record failed): the library files go with the save's own.
                journal.LibraryFilesKept = false;
                journal.State = "RecoveryRequired"; journal.Message = error.Message;
                // The rollback is what puts back the files already changed, so it runs even when the record cannot be written
                // (the same full disk or locked config folder that failed the commit can fail this too).
                TrySave(journal);
                try { await UndoFilesCoreAsync(journal); }
                catch (Exception rollback) { journal.Message += " Rollback needs attention: " + rollback.Message; TrySave(journal); }
                throw new IOException(journal.Message, error);
            }
        }, token);
    }

    /// <summary> Saves the record on a failure path, where a second failure must not hide the first one. </summary>
    private void TrySave(AnimationEditJournal journal)
    {
        try { store.Save(journal); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            journal.Message += $" (The recovery record could not be saved: {e.Message})";
        }
    }

    internal static async Task VerifyActivationAsync(IEnumerable<AnimationFileChange> files,
        Func<string, Task<string>> resolve, Action<AnimationFileChange> validate, Func<Task> redraw)
    {
        var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = files.ToList();
        foreach (var file in list)
        {
            // An alias shares a file checked by its own entry, and is mapped in the same write of meta.json as every other
            // alias of that file: one of them resolving shows the write landed, without a framework tick for each of 255.
            if (file.AliasOf is { } of)
            {
                if (checkedAliases.Add(of))
                {
                    var aliased = await resolve(file.GamePath);
                    if (!PathRules.SamePhysicalPath(aliased, file.Target))
                        throw new IOException($"Activation failed: {file.GamePath} resolves to {aliased}, expected {file.Target}.");
                }
                continue;
            }
            // Copies of one added file made from each of its original's files share its game path, which resolves
            // to the first: the one made from the file the collection resolves now. The others only need to be intact.
            // A race copy another mod outranks is Penumbra's decision, not a failed save: only its file is checked.
            // A twin's game path resolves to its clip while sounds and effects are on: only its file is checked. With Off or a twin
            // option picked, the clip's game path resolves to the twin this save wrote for it, which is as good.
            // A face pack plays only while the mod's Expressions and lip sync group is On where the actor plays: only its file is checked.
            // A library file copied in may be given by another mod with the same bytes, so which mod wins is Penumbra's decision: only its file is checked.
            // A mod's file edited as that file may be of an option that is off: only its file is checked.
            if (!file.RaceCopy && !file.Twin && !file.FacePack && !file.SharedDependency && !file.EveryMapping && (file.AddedForFile == null || checkedPaths.Add(file.GamePath)))
            {
                var resolved = await resolve(file.GamePath);
                if (!PathRules.SamePhysicalPath(resolved, file.Target) && !list.Any(twin => twin.Twin &&
                        ModPaths.SameGamePath(twin.GamePath, file.GamePath) && PathRules.SamePhysicalPath(resolved, twin.Target)))
                    throw new IOException($"Activation failed: {file.GamePath} resolves to {resolved}, expected {file.Target}.");
            }
            validate(file);
        }
        // Do not enqueue a native character rebuild until every mapping and file passed.
        await redraw();
    }

    /// <summary>
    /// A new mod's meta.json: with the request's option, the save's files and manipulations in that option of the mod's
    /// one group; without (journals from before options), in its default data.
    /// </summary>
    internal static JsonObject NewModMetadata(AnimationEditJournal journal, string manipulationsJson, string? author)
    {
        var description = journal.Request.Operation switch
        {
            AnimationOperation.EditTimeline => "Animation timeline edited by XIV Instant Edit.",
            // Use for: an expression playing a face from an expression library, made by a library save.
            AnimationOperation.CopyFaces => "Expression made by XIV Instant Edit.",
            _ => "Animation offsets baked by XIV Instant Edit.",
        };
        var added = journal.Manipulations?.Added;
        return journal.Request.Option is { } option
            ? AnimationOptionMeta.NewModWithOption(journal.ModDirectory, author, description, option, MappedFiles(journal.Files),
                CopyManipulations(manipulationsJson, added))
            : CreateNewModMetadata(journal.ModDirectory, journal.Files, manipulationsJson, description, author, added);
    }

    internal static JsonObject CreateNewModMetadata(
        string modName, IEnumerable<AnimationFileChange> changes, string manipulationsJson,
        string description = "Animation offsets baked by XIV Instant Edit.", string? author = null, IEnumerable<string>? added = null)
    {
        return ModMetadata.CreateV4ModMetadata(
            modName,
            ModMetadata.AuthorOrDefault(author),
            description,
            "1.0",
            new JsonObject
            {
                ["Files"] = MappedFiles(changes),
                ["FileSwaps"] = new JsonObject(),
                ["Manipulations"] = CopyManipulations(manipulationsJson, added),
            });
    }

    /// <summary>
    /// A copy's Files: each game path to its file in the mod. A twin isn't one: only the Sounds and effects switch maps it; nor is a face
    /// pack: only the Expressions and lip sync group does.
    /// </summary>
    internal static JsonObject MappedFiles(IEnumerable<AnimationFileChange> changes)
    {
        var files = new JsonObject();
        foreach (var change in changes.Where(change => !change.Twin && !change.FacePack))
            files[change.GamePath] = change.RelativePath.Replace('\\', '/');
        return files;
    }

    /// <summary>A copy's Manipulations: the collection's that apply to its clips, then the edit's own <paramref name="added"/>.</summary>
    private static JsonArray CopyManipulations(string manipulationsJson, IEnumerable<string>? added)
    {
        var manipulations = JsonNode.Parse(manipulationsJson) as JsonArray
            ?? throw new InvalidDataException("Animation manipulations are not a JSON array.");
        // The edit's own (a placed prop's attach overrides) follow the collection's, replacing one for the same place.
        foreach (var manipulation in added ?? [])
        {
            var item = JsonNode.Parse(manipulation) as JsonObject ?? throw new InvalidDataException("A manipulation is not a JSON object.");
            if (ModMetadata.IndexOfManipulation(manipulations, item) is >= 0 and var at)
                manipulations.RemoveAt(at);
            manipulations.Add(item);
        }
        return manipulations;
    }

    /// <summary>
    /// Adds a New option save's option to its mod's meta.json, or maps its files in the existing option it goes into, under the gate every
    /// writer of meta.json takes. Whether it makes the group, what an existing option mapped before and the manipulations it writes go into
    /// the journal first, so undo can tell the option is still as the save left it.
    /// </summary>
    internal void WriteOptionMetadata(AnimationEditJournal journal, string manipulationsJson)
    {
        var option = journal.Request.Option ?? throw new InvalidDataException("No target option was specified.");
        TextureFiles.EnsureLocalPath(Path.Combine(journal.ModRoot, "meta.json"));
        var manipulations = CopyManipulations(manipulationsJson, journal.Manipulations?.Added);
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var current = ModMetadata.LoadV4ModMetadata(journal.ModRoot);
            JsonObject meta;
            if (option.Existing)
            {
                (meta, var replaced, var added) = AnimationOptionMeta.MergeIntoOption(current, option, MappedFiles(journal.Files), manipulations);
                journal.OptionReplaced = replaced;
                journal.OptionManipulations = added;
            }
            else
            {
                (meta, var created) = AnimationOptionMeta.AddOption(current, option, MappedFiles(journal.Files), manipulations);
                journal.OptionGroupCreated = created;
                journal.OptionManipulations = [.. manipulations.Select(m => m!.ToJsonString())];
            }
            ModMetadata.TouchV4ModMetadata(meta);
            store.Save(journal);
            ModMetadata.WriteJsonAtomic(Path.Combine(journal.ModRoot, "meta.json"), meta);
        }
    }

    /// <summary>
    /// Before a New option undo writes anything: the save's option is still as it wrote it, or it isn't there while the
    /// commit or an undo stopped part way (never written, or taken out already), and each of the save's files still there
    /// is as the save wrote it. The rest of meta.json is never compared: Penumbra rewrites it on its own saves. The options of
    /// <paramref name="later"/>, undone before this one, may come after it in its group. The save's Sounds and effects switch and Expressions
    /// and lip sync group edits must come out too, unless <paramref name="twins"/> is false (a batch's newer save in the mod changes them first),
    /// and each face pack it replaced must be in its backup, or back as it was.
    /// </summary>
    internal static void CheckOptionUndo(AnimationEditJournal journal, IReadOnlyCollection<AnimationOptionTarget>? later = null, bool twins = true)
    {
        var option = journal.Request.Option ?? throw new InvalidDataException("Invalid animation recovery target.");
        JsonObject meta;
        lock (Studio.Services.Project.ModFiles.Gate)
            meta = ModMetadata.LoadV4ModMetadata(journal.ModRoot);
        if (OptionUndoProblem(journal, meta, option, later ?? []) is { } problem) throw new IOException(problem);
        if (twins && GroupsUndone(journal, journal.ModRoot, meta).Problem is { } groups) throw new IOException(groups);
        // An alias shares its file, which its file's own entry checks.
        foreach (var file in journal.Files.Where(f => f.AliasOf == null && File.Exists(f.Target)))
            if (HashFile(file.Target) != file.AfterHash) throw new IOException(OptionChanged);
        CheckDroppedFacePacks(journal);
    }

    private const string OptionChanged = "The mod changed after this save. Undo will not discard newer work.";

    /// <summary>
    /// Why the save's option can't come out of <paramref name="meta"/>, or null when it can or isn't there while the commit or
    /// an undo stopped part way. Only the last option of a group can go: Penumbra keeps each option's setting by its position.
    /// <paramref name="later"/> are options undone before this one, which may come after it, as may the save's own twin options.
    /// </summary>
    private static string? OptionUndoProblem(AnimationEditJournal journal, JsonObject meta, AnimationOptionTarget option,
        IReadOnlyCollection<AnimationOptionTarget> later)
    {
        later = [.. later, .. TwinOptions(journal)];
        // An existing option stays where it is: it only has to map the save's files still.
        if (option.Existing)
        {
            var files = MappedFiles(journal.Files);
            if (journal.OptionReplaced == null || AnimationOptionMeta.HoldsNoneMerged(meta, option, files))
                return journal.State is "Committing" or "RecoveryRequired" or "Undoing" ? null : OptionChanged;
            return AnimationOptionMeta.HoldsMerged(meta, option, files) ? null : OptionChanged;
        }
        if (!AnimationOptionMeta.Options(meta).Any(named => AnimationOptionMeta.IsOption(named, option)))
            return journal.State is "Committing" or "RecoveryRequired" or "Undoing" ? null : OptionChanged;
        if (journal.OptionManipulations is not { } written || !AnimationOptionMeta.Holds(meta, option, MappedFiles(journal.Files), written))
            return OptionChanged;
        return (later.Count == 0 ? AnimationOptionMeta.IsLastOption(meta, option) : AnimationOptionMeta.IsLastBut(meta, option, later))
            ? null : "A later save added an option after this one. Undo that one first.";
    }

    /// <summary>
    /// Before a Save every actor undo writes anything: each save of the batch, <paramref name="newestFirst"/>, checked as its own
    /// undo will find it once the newer ones are undone. A New option save may have the batch's newer options of its mod after
    /// its own; a new mod may hold the batch's newer options and their files. An In place save's files are checked as its own undo
    /// checks them, where a newer save of the batch that wrote the same file goes first. <paramref name="backup"/> finds a file's
    /// backup. A save that never wrote anything (Prepared, or one with nothing left to put back) has nothing to check.
    /// </summary>
    internal static void CheckBatchUndo(IReadOnlyList<AnimationEditJournal> newestFirst, Func<AnimationFileChange, string> backup)
    {
        for (var i = 0; i < newestFirst.Count; i++)
        {
            var journal = newestFirst[i];
            if (journal.State == "Prepared" || NoFilesLeft(journal, Directory.Exists(journal.ModRoot)))
                continue;
            var newer = newestFirst.Take(i).ToArray();
            var inMod = newer.Where(other => PathRules.SamePhysicalPath(other.ModRoot, journal.ModRoot)).ToArray();
            // A newer save of the batch that changes the Sounds and effects switch or the Expressions and lip sync group in one of its mods (its
            // twins or face packs, or an option it adds) is undone first: then this one's groups are checked by its own undo at its turn.
            var alone = !newer.Any(other => (other.TwinEdits.Count > 0 || other.DroppedTwins.Count > 0 || other.Files.Any(f => f.Twin || f.FacePack) ||
                                             other.FacePackEdits.Count > 0 || other.DroppedFacePacks.Count > 0 ||
                                             other.Request.Destination == AnimationDestination.NewOption) &&
                                            Roots(other).Any(root => Roots(journal).Any(mine => PathRules.SamePhysicalPath(mine, root))));
            if (journal.Request.Destination == AnimationDestination.NewOption)
                CheckOptionUndo(journal, [.. inMod.Select(other => other.Request.Option).OfType<AnimationOptionTarget>(), .. inMod.SelectMany(TwinOptions)], alone);
            else if (journal.Request.Destination == AnimationDestination.NewMod)
                CheckNewModUndo(journal, inMod);
            else if (journal.Request.Destination == AnimationDestination.InPlace)
                CheckInPlaceUndo(journal, newer, backup, alone);
        }

        static IEnumerable<string> Roots(AnimationEditJournal journal) => journal.Files.Select(f => f.ModRoot).Append(journal.ModRoot).Where(root => root.Length > 0);
    }

    /// <summary>
    /// An In place save's files as its undo's preflight checks them, once the batch's <paramref name="newer"/> saves are undone: a file a
    /// newer save wrote over again is expected as the newest of them left it; an output a newer save renamed again comes back with its undo,
    /// and a manipulation a newer save wrote again comes back as that undo leaves it. The save's Sounds and effects switch and Expressions and
    /// lip sync group edits are checked only when <paramref name="twins"/> (no newer save of the batch in its mods).
    /// </summary>
    private static void CheckInPlaceUndo(AnimationEditJournal journal, IReadOnlyList<AnimationEditJournal> newer, Func<AnimationFileChange, string> backup,
        bool twins = true)
    {
        var later = newer.SelectMany(other => other.Files).ToArray();
        if (journal.Manipulations is { Changes.Count: > 0 } atch)
            ModMetadata.CheckAnimationManipulations(atch.ModRoot, atch.Changes,
                [.. newer.Select(other => other.Manipulations).OfType<AnimationManipulationEdit>()
                    .Where(theirs => PathRules.SamePhysicalPath(theirs.ModRoot, atch.ModRoot)).SelectMany(theirs => Enumerable.Reverse(theirs.Changes))]);
        foreach (var file in journal.Files)
        {
            // A new twin or face pack is checked as an added file is: still as the save wrote it, or gone.
            if (file.AddedFor is not null || IsNewTwin(file) || file.FacePack)
            {
                CheckAddedUndo(file);
                continue;
            }
            if (file.RenamedFromRelativePath is { Length: > 0 })
            {
                if (!File.Exists(file.Target))
                {
                    // Renamed again by a newer save, whose undo brings it back: the backup and the old file are as they will be then.
                    if (later.Any(other => other.RenamedFromRelativePath is { } from && PathRules.SamePhysicalPath(other.ModRoot, file.ModRoot) &&
                                           SameModFile(from, file.RelativePath)))
                        CheckRenameBack(file, backup);
                    else if (journal.State is "Activated" or "ClearingOffsets" or "Completed")
                        throw new IOException($"{file.Target} is missing, likely replaced by a later edit. Undo that edit first.");
                    continue;
                }
                RequireHash(file.Target, file.AfterHash);
                CheckRenameBack(file, backup);
                continue;
            }
            var expected = later.FirstOrDefault(other => other.RenamedFromRelativePath == null && other.AddedFor == null &&
                                                         PathRules.SamePhysicalPath(other.Target, file.Target))?.AfterHash ?? file.AfterHash;
            var hash = HashFile(file.Target);
            if (hash == file.BeforeHash)
                continue;
            if (hash != expected)
                throw new IOException($"{file.Target} was changed after this save. Undo will not overwrite it.");
            RequireHash(backup(file), file.BeforeHash);
        }
        CheckTwinUndo(journal, backup, twins);
        CheckDroppedUndo(journal);
    }

    /// <summary>A renamed output's undo writes its backup back to the old path: the backup must still be the file from before, and so must the old path's file, if there.</summary>
    private static void CheckRenameBack(AnimationFileChange file, Func<AnimationFileChange, string> backup)
    {
        RequireHash(backup(file), file.BeforeHash);
        var oldTarget = OldTargetPath(file);
        if (File.Exists(oldTarget) && HashFile(oldTarget) != file.BeforeHash)
            throw new IOException($"{oldTarget} was changed after this save. Undo will not overwrite it.");
    }

    /// <summary>
    /// Before a Save every actor undo writes anything: every save's targets, libraries and mod folders as its own undo checks them before
    /// it starts (a new mod's ownership marker too), then <see cref="CheckBatchUndo"/>. <paramref name="libraryInUse"/> says whether a later
    /// save outside the batch plays its faces from a save's library file.
    /// </summary>
    internal async Task PreflightBatchUndoAsync(IReadOnlyList<AnimationEditJournal> newestFirst, Func<AnimationEditJournal, bool> libraryInUse)
    {
        foreach (var journal in newestFirst.Where(journal => journal.State != "Prepared"))
        {
            ValidateTargets(journal);
            ValidateDroppedFiles(journal);
            foreach (var file in journal.DroppedFacePacks) ValidateDroppedFacePack(journal, file);
            ValidateLibraries(journal);
            if (!journal.LibraryFilesKept) foreach (var file in journal.LibraryFiles) ValidateLibraryFile(journal, file);
            if (NoFilesLeft(journal, Directory.Exists(journal.ModRoot)))
                continue;
            if (journal.Library != null && await CheckLibraryUndoAsync(journal, libraryInUse(journal)) is var (step, races) && Restores(step, races))
                await animationMods.CheckAnimationModRootAsync(journal.Library.ModDirectory, journal.Library.ModRoot);
            foreach (var (mod, root) in LibrariesUndone(journal))
                await animationMods.CheckAnimationModRootAsync(mod, root);
            switch (journal.Request.Destination)
            {
                case AnimationDestination.NewOption:
                    await animationMods.CheckAnimationModRootAsync(journal.ModDirectory, journal.ModRoot);
                    break;
                case AnimationDestination.NewMod:
                    CheckNewModMarker(journal);
                    break;
                case AnimationDestination.InPlace:
                    foreach (var group in journal.Files.GroupBy(f => (f.ModDirectory, f.ModRoot)))
                        await animationMods.CheckAnimationModRootAsync(group.Key.ModDirectory, group.Key.ModRoot);
                    if (journal.Manipulations is { Changes.Count: > 0 } atch)
                    {
                        if (!ModPaths.IsSafeModName(atch.ModDirectory)) throw new InvalidDataException("Invalid animation recovery target.");
                        await animationMods.CheckAnimationModRootAsync(atch.ModDirectory, atch.ModRoot);
                    }
                    break;
            }
        }
        // Off the game thread: it hashes every file of every save of the batch.
        await Task.Run(() => CheckBatchUndo(newestFirst, ResolveBackup));
    }

    /// <summary>A new mod's ownership marker names this save: undo only ever disables a mod its own save made.</summary>
    internal static void CheckNewModMarker(AnimationEditJournal journal)
    {
        var marker = Path.Combine(journal.ModRoot, ".instant-edit-animation.json");
        if (!File.Exists(marker)) throw new IOException("The created mod's ownership marker is missing.");
        using var json = JsonDocument.Parse(File.ReadAllText(marker));
        if (json.RootElement.GetProperty("Id").GetGuid() != journal.Id) throw new IOException("The mod belongs to a different animation save.");
    }

    /// <summary>
    /// Undoes a New option save once <see cref="CheckOptionUndo"/> passed: its option out of meta.json (and its group, when the
    /// save made it, nothing else is in it and it is still the last group), then its files and the folders they leave empty, up to the mod's folder.
    /// Running it again after a stop changes nothing more. The option is checked again under the gate, and a change since
    /// refuses the undo before anything is deleted. The save's Expressions and lip sync group edits, then its Sounds and effects switch edits
    /// (its twin option), come out first, in the same write; the face packs it replaced come back last.
    /// </summary>
    internal static void UndoOption(AnimationEditJournal journal)
    {
        var option = journal.Request.Option ?? throw new InvalidDataException("Invalid animation recovery target.");
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = ModMetadata.LoadV4ModMetadata(journal.ModRoot);
            if (OptionUndoProblem(journal, meta, option, []) is { } problem) throw new IOException(problem);
            var (undone, groups) = GroupsUndone(journal, journal.ModRoot, meta);
            if (groups is not null) throw new IOException(groups);
            var changed = !JsonNode.DeepEquals(undone, meta);
            meta = undone;
            // An existing option maps again what it mapped before; a new one goes.
            if (option.Existing)
                changed |= journal.OptionReplaced is { } replaced && !AnimationOptionMeta.HoldsNoneMerged(meta, option, MappedFiles(journal.Files)) &&
                           AnimationOptionMeta.Unmerge(meta, option, replaced, journal.OptionManipulations ?? []);
            else
                changed |= AnimationOptionMeta.RemoveOption(meta, option, journal.OptionGroupCreated);
            if (changed)
            {
                ModMetadata.TouchV4ModMetadata(meta);
                ModMetadata.WriteJsonAtomic(Path.Combine(journal.ModRoot, "meta.json"), meta);
            }
        }
        foreach (var file in journal.Files.Where(f => f.AliasOf == null && File.Exists(f.Target)))
        {
            File.Delete(file.Target);
            // Only folders left empty go, never the mod's own folder: the option's folder, instant_edit/, a race copy's folders.
            for (var folder = Path.GetDirectoryName(file.Target); folder != null && !PathRules.IsPathWithin(file.ModRoot, folder) &&
                     PathRules.IsPathWithin(folder, file.ModRoot) && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any();
                 folder = Path.GetDirectoryName(folder))
                Directory.Delete(folder);
        }
        UndoFacePackFiles(journal);
    }

    /// <summary>
    /// A New option undo's writes once <see cref="CheckOptionUndo"/> passed and the record says "Undoing": the collection's settings back
    /// (<paramref name="restoreCollection"/>, given the group's options as the mod has them now), then the library (<paramref name="undoLibrary"/>),
    /// the library files and the option (<see cref="UndoOption"/>). The collection's step is recorded done by dropping
    /// <see cref="AnimationEditJournal.CollectionSet"/>, so a retry after a stop or a refusal never sets it again over what the user changed
    /// since. Returns the library mods it removed files from.
    /// </summary>
    internal async Task<List<string>> UndoOptionStepsAsync(AnimationEditJournal journal, Func<IReadOnlyCollection<string>, Task> restoreCollection,
        Func<Task> undoLibrary)
    {
        if (journal.CollectionSet != null)
        {
            var option = journal.Request.Option ?? throw new InvalidDataException("Invalid animation recovery target.");
            IReadOnlyList<string> inGroup;
            lock (Studio.Services.Project.ModFiles.Gate)
                inGroup = AnimationOptionMeta.GroupOptions(ModMetadata.LoadV4ModMetadata(journal.ModRoot), option.Group);
            await restoreCollection(inGroup);
            journal.CollectionSet = null;
            store.Save(journal);
        }
        await undoLibrary();
        var rolledBack = RemoveLibraryFiles(journal);
        // Off the game thread: an All races save's option holds a file and a face pack for each race and face folder.
        await Task.Run(() => UndoOption(journal));
        return rolledBack;
    }

    /// <summary>
    /// Before a new mod's undo: the mod's files are the ones it was made with, but for meta.json and Penumbra's .bak copies,
    /// which Penumbra rewrites, the Mod Browser's own files beside meta.json (its backup, its temporary copy and its project file), and the
    /// lip records in the mod root (<see cref="Timeline.ModLipRecords.FileName"/>), which this save and
    /// later ones into the mod write after their commits (the undo only turns the mod off); and its meta.json maps no default file the
    /// save didn't and holds no option but the save's own, its Sounds and effects switch's and Expressions and lip sync group's included. The options of <paramref name="newer"/>, saves into this mod
    /// that an undo takes out first, and their files don't count, nor do the face packs they took out, which their undo puts back.
    /// </summary>
    internal static void CheckNewModUndo(AnimationEditJournal journal, IReadOnlyCollection<AnimationEditJournal>? newer = null)
    {
        // A commit that stopped before the mod's metadata has nothing to compare.
        if (journal.ModFileHashes.Count == 0) return;
        const string changed = "The mod changed after it was created. Undo will not disable newer work.";
        var theirs = (newer ?? []).SelectMany(other => other.Files.Concat(other.DroppedFacePacks)).Select(f => Path.GetFullPath(f.Target))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Kept(string relative) => !relative.Equals("meta.json", StringComparison.OrdinalIgnoreCase) &&
            !relative.Equals("meta.json" + Studio.Services.Project.PenumbraModMeta.BackupSuffix, StringComparison.OrdinalIgnoreCase) &&
            !relative.Equals("meta.json" + Studio.Services.Project.PenumbraModMeta.TempSuffix, StringComparison.OrdinalIgnoreCase) &&
            !relative.Equals(Studio.Models.Project.StudioProject.FileName, StringComparison.OrdinalIgnoreCase) &&
            !relative.Equals(Timeline.ModLipRecords.FileName, StringComparison.OrdinalIgnoreCase) &&
            !relative.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) && !theirs.Contains(Path.GetFullPath(Path.Combine(journal.ModRoot, relative)));
        var made = journal.ModFileHashes.Where(p => Kept(p.Key)).ToArray();
        var current = ModHashes(journal.ModRoot);
        if (current.Count(p => Kept(p.Key)) != made.Length || made.Any(p => current.GetValueOrDefault(p.Key) != p.Value))
            throw new IOException(changed);
        JsonObject meta;
        lock (Studio.Services.Project.ModFiles.Gate)
            meta = ModMetadata.LoadV4ModMetadata(journal.ModRoot);
        var option = journal.Request.Option;
        var allowed = (newer ?? []).Select(other => other.Request.Option).Append(option).OfType<AnimationOptionTarget>()
            .Concat(TwinOptions(journal)).Concat((newer ?? []).SelectMany(TwinOptions))
            .Concat(FacePackOptions(journal)).Concat((newer ?? []).SelectMany(FacePackOptions)).ToArray();
        string[] mapped = option == null ? [.. journal.Files.Select(f => f.GamePath)] : [];
        if ((meta["DefaultData"] as JsonObject)?["Files"] is JsonObject defaults && defaults.Any(p => !mapped.Any(g => ModPaths.SameGamePath(g, p.Key))) ||
            AnimationOptionMeta.Options(meta).Any(named => !allowed.Any(own => AnimationOptionMeta.IsOption(named, own))))
            throw new IOException(changed);
    }

    /// <summary>
    /// After a renamed output is written: repoints the owning mod's own Files mapping at the new path so Penumbra resolves here
    /// from now on (ActivateAnimationAsync reloads the mod afterward to pick this up), and deletes the old file once no path maps it.
    /// A race copy (<see cref="AnimationFileChange.RenamedFor"/>) is repointed only in its option's containers, found by its option's file
    /// as it was or as <paramref name="files"/> (the journal's) renamed it, whichever was written first.
    /// </summary>
    internal static void FinishRename(AnimationFileChange file, IReadOnlyList<AnimationFileChange>? files = null)
    {
        var stillReferenced = ModMetadata.RenameAnimationFileMapping(file.ModRoot, file.GamePath, file.RenamedFromRelativePath!, file.RelativePath,
            RenameOwner(file, files), file.EveryMapping);
        if (!stillReferenced)
            try { File.Delete(OldTargetPath(file)); } catch (IOException) { }
    }

    /// <summary>
    /// The option a race copy's rename stays in (see <see cref="FinishRename"/>): its file as it was and as the save renamed it, and that
    /// file's twin, by which the option's "(no sounds)" twin option maps the same path. Null for any other file, which is repointed everywhere.
    /// </summary>
    internal static (string GamePath, IReadOnlyCollection<string> Files)? RenameOwner(AnimationFileChange file, IReadOnlyList<AnimationFileChange>? files)
    {
        if (file is not { RenamedFor: { } owner, RenamedForFile: { } ownerFile })
            return null;
        var journal = files ?? [];
        List<string> own = [ownerFile, .. journal.Where(f => f.AddedFor == null && !f.Twin && ModPaths.SameGamePath(f.GamePath, owner) &&
            f.RenamedFromRelativePath is { } from && SameModFile(from, ownerFile)).Select(f => f.RelativePath)];
        var twins = journal.Where(f => f.Twin && ModPaths.SameGamePath(f.GamePath, owner) && f.TwinOf is { } of && own.Any(clip => SameModFile(clip, of)))
            .SelectMany(f => f.RenamedFromRelativePath is { } from ? [from, f.RelativePath] : new[] { f.RelativePath }).ToList();
        return (owner, [.. own, .. twins]);
    }

    /// <summary>Undoes a renamed output: the old file back from <paramref name="backup"/> when it isn't there as it was, the mapping back, the new file gone.</summary>
    internal static void UndoRename(AnimationFileChange file, Func<string> backup)
    {
        if (!File.Exists(file.Target)) return;
        var oldTarget = OldTargetPath(file);
        if (!File.Exists(oldTarget) || HashFile(oldTarget) != file.BeforeHash)
            AnimationJournalStore.WriteAtomic(oldTarget, File.ReadAllBytes(backup()));
        try { ModMetadata.RenameAnimationFileMapping(file.ModRoot, file.GamePath, file.RelativePath, file.RenamedFromRelativePath!, every: file.EveryMapping); }
        catch (InvalidDataException) { /* Already points back at the original path. */ }
        try { File.Delete(file.Target); } catch (IOException) { }
    }

    /// <summary>Why a record kept only for its layers (<see cref="AnimationEditJournal.LayersOnly"/>) can't be undone: its backups are gone.</summary>
    internal const string ExpiredMessage = "This edit record has expired.";

    /// <param name="libraryInUse">A later save plays its faces from the library file this one wrote (see <see cref="CheckLibraryUndo"/>).</param>
    /// <param name="redraw">Redraws the character once the files are back; false when another undo that does follows.</param>
    public Task UndoFilesAsync(AnimationEditJournal journal, bool libraryInUse = false, bool redraw = true) =>
        journal.LayersOnly ? Task.FromException(new IOException(ExpiredMessage)) : animationMods.AnimationExportAsync(() => UndoFilesCoreAsync(journal, libraryInUse, redraw), CancellationToken.None);

    /// <summary>
    /// Whether nothing of <paramref name="journal"/>'s files is left to put back. FilesUndone: they were put back, or never
    /// written (a save refused, cancelled or rolled back), so an Undo of a "Not saved" row only finishes the record. A new
    /// mod whose commit stopped before its metadata, with no folder (<paramref name="modFolderExists"/>): it was never made.
    /// A finished new mod whose folder is gone was moved, and its Undo is refused (the ownership marker is missing).
    /// </summary>
    internal static bool NoFilesLeft(AnimationEditJournal journal, bool modFolderExists) =>
        journal.State == "FilesUndone" ||
        journal.Request.Destination == AnimationDestination.NewMod && !modFolderExists &&
        journal.State is "Committing" or "RecoveryRequired" && journal.ModFileHashes.Count == 0;

    private async Task UndoFilesCoreAsync(AnimationEditJournal journal, bool libraryInUse = false, bool redraw = true)
    {
        if (journal.State == "Prepared")
        { journal.State = "FilesUndone"; journal.Message = "This save had not changed any files."; store.Save(journal); return; }
        ValidateTargets(journal);
        foreach (var file in journal.DroppedFacePacks) ValidateDroppedFacePack(journal, file);
        ValidateLibraries(journal);
        if (!journal.LibraryFilesKept) foreach (var file in journal.LibraryFiles) ValidateLibraryFile(journal, file);
        if (NoFilesLeft(journal, Directory.Exists(journal.ModRoot)))
        {
            journal.State = "FilesUndone"; store.Save(journal);
            return;
        }
        // The library goes back before the save's own files; a later change that refuses the undo refuses it here, before any write.
        // Every race file of the library is checked here too: one that refuses refuses the whole undo.
        var (libraryUndo, raceUndo) = journal.Library != null ? await CheckLibraryUndoAsync(journal, libraryInUse) : (LibraryUndo.Nothing, []);
        if (Restores(libraryUndo, raceUndo)) await animationMods.CheckAnimationModRootAsync(journal.Library!.ModDirectory, journal.Library.ModRoot);
        // A sound or effect library the rollback removes files or folders from must still be where Penumbra has it.
        foreach (var (mod, root) in LibrariesUndone(journal))
            await animationMods.CheckAnimationModRootAsync(mod, root);
        Task UndoLibrary() => journal.Library == null ? Task.CompletedTask : UndoLibraryAsync(journal, libraryUndo,
            () => animationMods.DisableAnimationModAsync(journal.Library!.ModDirectory, journal.Library.ModRoot,
                journal.Request.Capture.CollectionId, journal.Request.Capture.ActorIndex),
            () => animationMods.ReloadAnimationSourcesAsync([journal.Library!.ModDirectory], journal.Request.Capture.ActorIndex), raceUndo);
        if (journal.Request.Destination == AnimationDestination.NewOption)
        {
            await animationMods.CheckAnimationModRootAsync(journal.ModDirectory, journal.ModRoot);
            // Off the game thread (the mod check leaves the undo there): it hashes every file the save wrote, a face pack for each face folder too.
            await Task.Run(() => CheckOptionUndo(journal));
            journal.State = "Undoing"; store.Save(journal);
            // The collection's settings go back while Penumbra still knows the option; the reload's redraw then shows them.
            var rolledBack = await UndoOptionStepsAsync(journal, inGroup => animationMods.RestoreOptionCollectionAsync(journal, inGroup), UndoLibrary);
            await animationMods.ReloadAnimationSourcesAsync([journal.ModDirectory, .. rolledBack.Where(mod => mod != journal.ModDirectory)], journal.Request.Capture.ActorIndex);
        }
        else if (journal.Request.Destination == AnimationDestination.NewMod)
        {
            CheckNewModMarker(journal);
            // Off the game thread: every file of the mod is hashed.
            await Task.Run(() =>
            {
                // An alias shares its file, which its file's own entry checks.
                foreach (var file in journal.Files.Where(f => f.AliasOf == null && File.Exists(f.Target))) RequireHash(file.Target, file.AfterHash);
                CheckNewModUndo(journal);
            });
            journal.State = "Undoing"; store.Save(journal);
            await UndoLibrary();
            var rolledBack = RemoveLibraryFiles(journal);
            await animationMods.DisableAnimationModAsync(journal, journal.Request.Capture.ActorIndex);
            if (rolledBack.Count > 0) await animationMods.ReloadAnimationSourcesAsync(rolledBack, journal.Request.Capture.ActorIndex);
        }
        else
        {
            foreach (var group in journal.Files.GroupBy(f => (f.ModDirectory, f.ModRoot)))
                await animationMods.CheckAnimationModRootAsync(group.Key.ModDirectory, group.Key.ModRoot);
            // Preflight every backup and target before restoring any file. Restart can resume a partly completed undo.
            var atch = journal.Manipulations is { Changes.Count: > 0 } written ? written : null;
            if (atch != null)
            {
                if (!ModPaths.IsSafeModName(atch.ModDirectory)) throw new InvalidDataException("Invalid animation recovery target.");
                await animationMods.CheckAnimationModRootAsync(atch.ModDirectory, atch.ModRoot);
                ModMetadata.CheckAnimationManipulations(atch.ModRoot, atch.Changes);
            }
            // Off the game thread (the mod checks leave the undo there): every file the save wrote is hashed, a face pack for each face folder too.
            await Task.Run(() =>
            {
                foreach (var file in journal.Files)
                {
                    // A new twin or face pack is checked as an added file is: still as the save wrote it, or gone.
                    if (file.AddedFor is not null || IsNewTwin(file) || file.FacePack)
                    {
                        CheckAddedUndo(file);
                        continue;
                    }
                    if (file.RenamedFromRelativePath is { Length: > 0 })
                    {
                        // The rename's own output file no longer existing is what "already
                        // undone" looks like here: the old path keeps its pre-edit bytes
                        // for as long as the rename is in effect, so it cannot tell the
                        // two states apart on its own.
                        if (!File.Exists(file.Target))
                        {
                            // While the edit is still in effect, its output can only be gone because
                            // something replaced it, such as a later in-place edit of the same clip.
                            if (journal.State is "Activated" or "ClearingOffsets" or "Completed")
                                throw new IOException($"{file.Target} is missing, likely replaced by a later edit. Undo that edit first.");
                            continue;
                        }
                        RequireHash(file.Target, file.AfterHash);
                        RequireHash(ResolveBackup(file), file.BeforeHash);
                        // Undo writes the backup to the original path; never over a file changed since.
                        var oldTarget = OldTargetPath(file);
                        if (File.Exists(oldTarget) && HashFile(oldTarget) != file.BeforeHash)
                            throw new IOException($"{oldTarget} was changed after this save. Undo will not overwrite it.");
                        continue;
                    }
                    var hash = HashFile(file.Target);
                    if (hash == file.BeforeHash) continue;
                    if (hash != file.AfterHash) throw new IOException($"{file.Target} was changed after this save. Undo will not overwrite it.");
                    RequireHash(ResolveBackup(file), file.BeforeHash);
                }
                CheckTwinUndo(journal, ResolveBackup);
                ValidateDroppedFiles(journal);
                CheckDroppedUndo(journal);
            });
            journal.State = "Undoing"; store.Save(journal);
            await UndoLibrary();
            var rolledBack = RemoveLibraryFiles(journal);
            await Task.Run(() => UndoInPlaceFiles(journal, ResolveBackup));
            await animationMods.ReloadAnimationSourcesAsync(journal.Files.Select(f => f.ModDirectory).Concat(rolledBack), journal.Request.Capture.ActorIndex, redraw);
        }
        journal.State = "FilesUndone"; store.Save(journal);
    }

    /// <summary>
    /// An In place undo's writes to the mod once its checks passed: the Expressions and lip sync group and the Sounds and effects switch
    /// first (before any rename goes back), the attach overrides, each file back from <paramref name="backup"/>, then the twins
    /// (<see cref="UndoTwinFiles"/>) and the face packs (<see cref="UndoFacePackFiles"/>).
    /// </summary>
    internal static void UndoInPlaceFiles(AnimationEditJournal journal, Func<AnimationFileChange, string> backup)
    {
        UndoTwinMetadata(journal);
        if (journal.Manipulations is { Changes.Count: > 0 } atch) ModMetadata.RemoveAnimationManipulations(atch.ModRoot, atch.Changes);
        foreach (var file in journal.Files)
        {
            if (file.AddedFor is not null)
            {
                UndoAdded(file, journal.Files);
                continue;
            }
            if (IsNewTwin(file) || file.FacePack) continue;
            if (file.RenamedFromRelativePath is { Length: > 0 })
            {
                UndoRename(file, () => backup(file));
                continue;
            }
            if (HashFile(file.Target) == file.BeforeHash) continue;
            RequireHash(file.Target, file.AfterHash);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(backup(file)));
        }
        RestoreDroppedSlotFiles(journal);
        UndoTwinFiles(journal, backup);
        UndoFacePackFiles(journal);
    }

    /// <summary>
    /// The game prop slot files an earlier save added beside <paramref name="owner"/> in the mod at <paramref name="modRoot"/> for
    /// <paramref name="sets"/>, as an In place save takes them out: one entry per game path and file mapped in any option, AddedFor
    /// the animation, each file there with its hash now. Only mappings of the options that map the animation are listed (where a save
    /// of it put them: instant_edit in place, files/ in a new mod, an option's folder), at a safe path inside the mod, never one of an
    /// option that doesn't map the animation, nor a mapping whose file is gone.
    /// </summary>
    internal static List<AnimationFileChange> SlotFilesToDrop(string modRoot, string modDirectory, string owner, IReadOnlyCollection<ushort> sets)
    {
        var result = new List<AnimationFileChange>();
        if (sets.Count == 0) return result;
        var mapped = ModMetadata.MappedFilesWhere(modRoot, path => Timeline.GearPropSlots.OfFile(path) is { } slot && sets.Contains(slot.Set), owner);
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, relativePath) in mapped)
        {
            var relative = relativePath.Replace('\\', '/').TrimStart('/');
            if (!AnimationDependencies.SafeGamePath(gamePath) || !ModPaths.IsSafeGameResourcePath(relative, Path.GetExtension(gamePath)))
                continue;
            var target = Path.GetFullPath(Path.Combine(modRoot, relative));
            if (!PathRules.IsPathWithin(target, modRoot)) continue;
            if (!hashes.TryGetValue(target, out var hash))
            {
                TextureFiles.EnsureLocalPath(target);
                if (!File.Exists(target)) continue;
                hashes[target] = hash = HashFile(target);
            }
            if (result.Any(f => ModPaths.SameGamePath(f.GamePath, gamePath) && string.Equals(f.RelativePath, relative, StringComparison.OrdinalIgnoreCase)))
                continue;
            result.Add(new AnimationFileChange(gamePath, target, modDirectory, modRoot, relative, hash, "", "", "", AddedFor: owner));
        }
        return result;
    }

    /// <summary>
    /// A copy of a dropped slot file in <paramref name="journalFolder"/>, the file still as it was listed: what undo puts back.
    /// </summary>
    internal static string DroppedBackup(string journalFolder, AnimationFileChange file)
    {
        RequireHash(file.Target, file.BeforeHash);
        var copy = Path.Combine(journalFolder, $"dropped-{Guid.NewGuid():N}{Path.GetExtension(file.Target)}");
        File.Copy(file.Target, copy);
        RequireHash(copy, file.BeforeHash);
        return copy;
    }

    /// <summary>
    /// A dropped slot file names a slot file at a safe path inside the mod the save writes, beside a safe animation path, with its backup
    /// (once made) in <paramref name="journalFolder"/>.
    /// </summary>
    internal static void ValidateDropped(AnimationEditJournal journal, AnimationFileChange file, string journalFolder) =>
        ValidateDropped(journal, file, journalFolder, TextureFiles.EnsureLocalPath);

    private void ValidateDroppedFiles(AnimationEditJournal journal)
    {
        if (journal.DroppedFiles.Count == 0) return;
        var journalFolder = store.DirectoryFor(journal.Id);
        var ensureLocal = EachPathOnce();
        foreach (var file in journal.DroppedFiles) ValidateDropped(journal, file, journalFolder, ensureLocal);
    }

    private static void ValidateDropped(AnimationEditJournal journal, AnimationFileChange file, string journalFolder, Action<string> ensureLocal)
    {
        var relative = file.RelativePath.Replace('\\', '/');
        if (file.Backup.Length > 0 && !PathRules.IsPathWithin(file.Backup, journalFolder))
            throw new InvalidDataException("Invalid animation recovery backup.");
        if (Timeline.GearPropSlots.OfFile(file.GamePath) == null || !AnimationDependencies.SafeGamePath(file.GamePath) ||
            file.AddedFor is not { } owner || !AnimationDependencies.SafeGamePath(owner) || !ModPaths.IsSafeModName(file.ModDirectory) ||
            !ModPaths.IsSafeGameResourcePath(relative, Path.GetExtension(file.GamePath)) ||
            !string.Equals(Path.GetFullPath(Path.Combine(file.ModRoot, file.RelativePath)), Path.GetFullPath(file.Target), StringComparison.OrdinalIgnoreCase) ||
            !PathRules.IsPathWithin(file.Target, file.ModRoot) ||
            // Only out of the mod the save itself writes: one of its edited files', or its meta edits'.
            !journal.Files.Any(f => f.AddedFor == null && !f.Twin && f.ModDirectory == file.ModDirectory && PathRules.SamePhysicalPath(f.ModRoot, file.ModRoot)) &&
            !(journal.Manipulations is { } edit && edit.ModDirectory == file.ModDirectory && PathRules.SamePhysicalPath(edit.ModRoot, file.ModRoot)))
            throw new InvalidDataException("Invalid animation recovery target.");
        ensureLocal(file.Target);
    }

    /// <summary>
    /// An In place commit's first write: the earlier save's slot files (<see cref="AnimationEditJournal.DroppedFiles"/>) out, each file
    /// still as it was listed, backed up by <paramref name="backup"/> and journaled (<paramref name="save"/>) before its mappings go in one
    /// write of meta.json, then deleted once nothing maps it. Running it again after a stop changes nothing more.
    /// </summary>
    internal static void DropSlotFiles(AnimationEditJournal journal, Func<AnimationFileChange, string> backup, Action save)
    {
        if (journal.DroppedFiles.Count == 0) return;
        var backedUp = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < journal.DroppedFiles.Count; i++)
        {
            var file = journal.DroppedFiles[i];
            if (file.Backup.Length > 0) { backedUp.TryAdd(file.Target, file.Backup); continue; }
            if (!backedUp.TryGetValue(file.Target, out var copy))
            {
                if (!File.Exists(file.Target)) throw new IOException($"{file.Target} is missing. Stopped to protect newer work.");
                RequireHash(file.Target, file.BeforeHash);
                backedUp[file.Target] = copy = backup(file);
            }
            journal.DroppedFiles[i] = file with { Backup = copy };
        }
        save();
        foreach (var mod in journal.DroppedFiles.GroupBy(f => f.ModRoot, StringComparer.OrdinalIgnoreCase))
        {
            ModMetadata.RemoveAnimationResourceMappings(mod.Key, [.. mod.Select(f => (f.GamePath, f.RelativePath))]);
            HashSet<string> mapped;
            lock (Studio.Services.Project.ModFiles.Gate)
                mapped = ModMetadata.MappedModFiles(ModMetadata.LoadV4ModMetadata(mod.Key));
            foreach (var file in mod.DistinctBy(f => f.Target, StringComparer.OrdinalIgnoreCase))
                if (!mapped.Contains(file.RelativePath.Replace('\\', '/').TrimStart('/')) && File.Exists(file.Target))
                    File.Delete(file.Target);
        }
    }

    /// <summary>
    /// Before an In place undo writes anything: each slot file the save took out is back as it was, or its backup is.
    /// </summary>
    internal static void CheckDroppedUndo(AnimationEditJournal journal)
    {
        foreach (var file in journal.DroppedFiles.Where(f => f.Backup.Length > 0).DistinctBy(f => f.Target, StringComparer.OrdinalIgnoreCase))
        {
            TextureFiles.EnsureLocalPath(file.Target);
            if (!File.Exists(file.Target)) RequireHash(file.Backup, file.BeforeHash);
            else if (HashFile(file.Target) != file.BeforeHash) throw new IOException($"{file.Target} was changed after this save. Undo will not overwrite it.");
        }
    }

    /// <summary>
    /// An In place undo puts the slot files the save took out back, once the save's own files and mappings are gone: each file from its
    /// backup where it isn't there, and its mappings beside its animation again, wherever that is mapped, in one write per animation.
    /// </summary>
    private static void RestoreDroppedSlotFiles(AnimationEditJournal journal)
    {
        var restored = journal.DroppedFiles.Where(f => f.Backup.Length > 0).ToList();
        foreach (var file in restored.DistinctBy(f => f.Target, StringComparer.OrdinalIgnoreCase).Where(f => !File.Exists(f.Target)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Backup));
        }
        foreach (var group in restored.GroupBy(f => (Root: f.ModRoot.ToUpperInvariant(), Owner: f.AddedFor!)))
            ModMetadata.AddAnimationResourceMappings(group.First().ModRoot, group.Key.Owner, [.. group.Select(f => (f.GamePath, f.RelativePath))]);
    }

    /// <summary>A twin the save wrote as a new file (no file before it to back up): undo deletes it once nothing maps it.</summary>
    private static bool IsNewTwin(AnimationFileChange file) => file.Twin && file.RenamedFromRelativePath == null;

    /// <summary>
    /// Puts the save's twins in each mod's Sounds and effects switch (<see cref="SilentTwinMeta.Place"/>), after every other write of
    /// meta.json and after the clips' renames, so each twin goes beside its clip's new path; a renamed twin is placed again, so its twin
    /// option is copied from its option once more. In place, a clip written without a twin while the mod maps twins for it lost its last
    /// sound and effect: those come out (<see cref="SilentTwinMeta.Unplace"/>), each file backed up and deleted once nothing maps it.
    /// A rebake only points the places that map a twin already at the new one. A new twin left unmapped (the switch can no longer take it,
    /// as the mod changed since the save was prepared) is deleted and leaves the journal. The edits and backups are journaled before
    /// meta.json is written.
    /// </summary>
    internal void WriteTwinMetadata(AnimationEditJournal journal)
    {
        var inPlace = journal.Request.Destination == AnimationDestination.InPlace;
        var clips = journal.Files.Where(f => !f.Twin && TwinClip(f)).ToList();
        foreach (var root in clips.Select(clip => clip.ModRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
        {
            var path = Path.Combine(root, "meta.json");
            TextureFiles.EnsureLocalPath(path);
            // An In place mod without meta.json maps nothing, so it has no switch (staging read it the same way).
            if (!File.Exists(path)) continue;
            lock (Studio.Services.Project.ModFiles.Gate)
            {
                var before = ModMetadata.LoadV4ModMetadata(root);
                var meta = before;
                var sameFile = SilentTwinMeta.SameFileIn(root);
                var edits = new List<SilentTwinMeta.TwinEdit>();
                var newTwins = new List<AnimationFileChange>();
                var removed = new List<(AnimationFileChange Clip, string Relative)>();
                foreach (var clip in clips.Where(clip => string.Equals(clip.ModRoot, root, StringComparison.OrdinalIgnoreCase)))
                {
                    // A twin belongs to the clip it was stripped from: copies of one original share its game path, each in a file of its own.
                    var twins = journal.Files.Where(f => f.Twin && f.GamePath == clip.GamePath &&
                        string.Equals(f.ModRoot, root, StringComparison.OrdinalIgnoreCase) &&
                        (f.TwinOf is not { } of || SameModFile(of, clip.RelativePath))).ToList();
                    if (twins.Count == 0)
                    {
                        if (!inPlace || SilentTwinMeta.Twins(meta, clip.GamePath, clip.RelativePath, sameFile) is not { Count: > 0 } old) continue;
                        (meta, var taken) = SilentTwinMeta.Unplace(meta, clip.GamePath, clip.RelativePath, sameFile);
                        edits.AddRange(taken);
                        removed.AddRange(old.Select(relative => (clip, relative)));
                        continue;
                    }
                    newTwins.AddRange(twins.Where(IsNewTwin));
                    // Twins of one clip the mod maps apart (by hand) that a rename moved stay where it moved them. New ones (their files were
                    // gone) are placed once: the first takes every place, and the others are left unmapped. A rebake keeps twins in step and
                    // makes no new place for one.
                    if (twins.Count > 1 && twins.Any(twin => !IsNewTwin(twin))) continue;
                    (meta, var placed) = SilentTwinMeta.Place(meta, clip.GamePath, clip.RelativePath, twins[0].RelativePath,
                        journal.Request.Operation == AnimationOperation.EditTimeline, sameFile);
                    edits.AddRange(placed);
                }
                var mapped = ModMetadata.MappedModFiles(meta);
                // A new twin left unmapped (the mod changed since the save was prepared, or another twin of its clip took its places) goes.
                var unplaced = newTwins.Where(twin => !mapped.Contains(twin.RelativePath.Replace('\\', '/').TrimStart('/'))).ToList();
                // A twin taken out goes once nothing maps it, backed up first so undo can put it back; a file already gone has nothing to back up.
                var dropped = new List<AnimationFileChange>();
                foreach (var (clip, relative) in removed)
                {
                    var file = Path.GetFullPath(Path.Combine(root, relative));
                    if (mapped.Contains(relative) || !PathRules.IsPathWithin(file, root) || !AnimationResources.SafeModRelativePath(relative, clip.GamePath))
                        continue;
                    TextureFiles.EnsureLocalPath(file);
                    if (!File.Exists(file)) continue;
                    var hash = HashFile(file);
                    var backup = backups.Create(file, clip.ModDirectory, relative);
                    RequireHash(backup, hash);
                    dropped.Add(new AnimationFileChange(clip.GamePath, file, clip.ModDirectory, root, relative, hash, "", backup, "", Twin: true,
                        TwinOf: clip.RelativePath));
                }
                if (edits.Count == 0 && unplaced.Count == 0 && dropped.Count == 0 && JsonNode.DeepEquals(before, meta)) continue;
                // Written but unmapped: gone before the journal forgets it, so a stop between leaves the rollback a file it deletes anyway.
                foreach (var twin in unplaced)
                {
                    File.Delete(twin.Target);
                    journal.Files.Remove(twin);
                }
                journal.TwinEdits.AddRange(edits);
                journal.DroppedTwins.AddRange(dropped);
                store.Save(journal);
                if (!JsonNode.DeepEquals(before, meta))
                {
                    ModMetadata.TouchV4ModMetadata(meta);
                    ModMetadata.WriteJsonAtomic(path, meta);
                }
                foreach (var file in dropped) File.Delete(file.Target);
            }
        }
    }

    /// <summary>
    /// The commit's face packs: each pack's file from its staged copy, at a path nothing holds yet, then the group
    /// (<see cref="WriteFacePackMetadata"/>). Plain file work: the commit runs it off the game thread.
    /// </summary>
    internal void WriteFacePacks(AnimationEditJournal journal)
    {
        foreach (var pack in journal.Files.Where(f => f.FacePack).ToList())
        {
            ValidateTarget(journal, pack);
            if (File.Exists(pack.Target)) throw new IOException($"Another operation created {pack.Target}.");
            RequireHash(pack.Staged, pack.AfterHash);
            Directory.CreateDirectory(Path.GetDirectoryName(pack.Target)!);
            AnimationJournalStore.WriteAtomic(pack.Target, File.ReadAllBytes(pack.Staged));
        }
        WriteFacePackMetadata(journal);
    }

    /// <summary>
    /// Maps the save's face packs in the On option of its mod's Expressions and lip sync group (<see cref="ModFacePackMeta.Place"/>), after the
    /// Sounds and effects switch, so a group the save makes comes last. A pack of the group's own (in its faces folder) that a new one replaces
    /// goes once nothing maps it, backed up beside the journal first so undo can put it back. A pack left unmapped (the user took the group's
    /// On option out) is deleted and leaves the journal. The edits and backups are journaled before meta.json is written.
    /// </summary>
    internal void WriteFacePackMetadata(AnimationEditJournal journal)
    {
        var packs = journal.Files.Where(f => f.FacePack).ToList();
        if (packs.Count == 0) return;
        var (mod, root) = (packs[0].ModDirectory, packs[0].ModRoot);
        var path = Path.Combine(root, "meta.json");
        TextureFiles.EnsureLocalPath(path);
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var (meta, edits) = ModFacePackMeta.Place(ModMetadata.LoadV4ModMetadata(root), [.. packs.Select(pack => (pack.GamePath, pack.RelativePath))]);
            var mapped = ModMetadata.MappedModFiles(meta);
            var unplaced = packs.Where(pack => !mapped.Contains(pack.RelativePath.Replace('\\', '/').TrimStart('/'))).ToList();
            var dropped = new List<AnimationFileChange>();
            foreach (var edit in edits.Where(edit => edit.Kind == "map" && edit.Previous != null))
            {
                var relative = edit.Previous!.Trim().Replace('\\', '/').TrimStart('/');
                var file = Path.GetFullPath(Path.Combine(root, relative));
                // Only a pack in the group's own folder, as recovery takes a taken-out pack (ValidateDroppedFacePack).
                if (!relative.StartsWith(ModFacePackMeta.Folder, StringComparison.OrdinalIgnoreCase) ||
                    mapped.Contains(relative) || !PathRules.IsPathWithin(file, root) || !AnimationResources.SafeModRelativePath(relative, edit.GamePath) ||
                    dropped.Any(other => PathRules.SamePhysicalPath(other.Target, file)))
                    continue;
                TextureFiles.EnsureLocalPath(file);
                if (!File.Exists(file)) continue;
                var change = new AnimationFileChange(edit.GamePath, file, mod, root, relative, HashFile(file), "", "", "", FacePack: true);
                dropped.Add(change with { Backup = DroppedBackup(store.DirectoryFor(journal.Id), change) });
            }
            // Written but unmapped: gone before the journal forgets it, so a stop between leaves the rollback a file it deletes anyway.
            foreach (var pack in unplaced)
            {
                File.Delete(pack.Target);
                journal.Files.Remove(pack);
            }
            journal.FacePackEdits.AddRange(edits);
            journal.DroppedFacePacks.AddRange(dropped);
            store.Save(journal);
            if (edits.Count > 0)
            {
                ModMetadata.TouchV4ModMetadata(meta);
                ModMetadata.WriteJsonAtomic(path, meta);
            }
            foreach (var file in dropped) File.Delete(file.Target);
        }
    }

    /// <summary>The options the save's switch edits made, which its undo takes out with it: a new switch's On and Off, and each new twin option.</summary>
    private static IEnumerable<AnimationOptionTarget> TwinOptions(AnimationEditJournal journal) => journal.TwinEdits
        .Where(edit => edit.Previous == null && edit.Kind is "group" or "option")
        .SelectMany(edit => (edit.Kind == "group" ? new[] { SilentTwinMeta.On, SilentTwinMeta.Off } : [edit.Option ?? ""])
            .Select(name => new AnimationOptionTarget(journal.ModDirectory, edit.Group, name)));

    /// <summary>The options of the Expressions and lip sync group the save made, which its undo takes out with it: On and Off.</summary>
    private static IEnumerable<AnimationOptionTarget> FacePackOptions(AnimationEditJournal journal) => journal.FacePackEdits
        .Where(edit => edit.Previous == null && edit.Kind == "group")
        .SelectMany(edit => new[] { ModFacePackMeta.On, ModFacePackMeta.Off }.Select(name => new AnimationOptionTarget(journal.ModDirectory, edit.Group, name)));

    /// <summary>The mod the save's face packs went to, written or taken out (a copy's own when none is left); null for a save without any.</summary>
    private static string? FacePackRoot(AnimationEditJournal journal) =>
        journal.Files.Concat(journal.DroppedFacePacks).FirstOrDefault(f => f.FacePack)?.ModRoot ??
        (journal.FacePackEdits.Count == 0 ? null : journal.ModRoot.Length > 0 ? journal.ModRoot : throw new InvalidDataException("Invalid animation recovery target."));

    /// <summary>Every mod the save's group edits went to: the switch's, by its clips, and the Expressions and lip sync group's.</summary>
    private static IEnumerable<string> EditedRoots(AnimationEditJournal journal) =>
        TwinEditsByMod(journal).Select(mod => mod.Root).Concat(journal.FacePackEdits.Count > 0 ? [FacePackRoot(journal)!] : [])
            .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="meta"/>, the meta.json of the mod at <paramref name="root"/>, with the save's group edits there taken back: its
    /// Expressions and lip sync group's first, then its Sounds and effects switch's on what that leaves. The commit made them the other way
    /// round, so a group the save made for each is last in turn. Edits the meta holds none of while the commit or an undo stopped part way are
    /// left. The problem when either set can't come out, else null.
    /// </summary>
    private static (JsonObject Meta, string? Problem) GroupsUndone(AnimationEditJournal journal, string root, JsonObject meta)
    {
        if (journal.FacePackEdits.Count > 0 && string.Equals(FacePackRoot(journal), root, StringComparison.OrdinalIgnoreCase))
        {
            if (GroupUndoProblem(journal, meta, journal.FacePackEdits, ModFacePackMeta.ReverseProblem) is { } problem) return (meta, problem);
            if (ModFacePackMeta.ReverseProblem(meta, journal.FacePackEdits) == null) meta = ModFacePackMeta.Reverse(meta, journal.FacePackEdits);
        }
        List<SilentTwinMeta.TwinEdit> twins = [.. TwinEditsByMod(journal).Where(mod => string.Equals(mod.Root, root, StringComparison.OrdinalIgnoreCase))
            .SelectMany(mod => mod.Edits)];
        if (twins.Count > 0)
        {
            if (GroupUndoProblem(journal, meta, twins, SilentTwinMeta.ReverseProblem) is { } problem) return (meta, problem);
            if (SilentTwinMeta.ReverseProblem(meta, twins) == null) meta = SilentTwinMeta.Reverse(meta, twins);
        }
        return (meta, null);
    }

    /// <summary>The save's switch edits by the mod each went to: the mod of the save's clip at the edit's game path.</summary>
    private static IEnumerable<(string Root, List<SilentTwinMeta.TwinEdit> Edits)> TwinEditsByMod(AnimationEditJournal journal) =>
        journal.TwinEdits.GroupBy(edit => journal.Files.FirstOrDefault(f => !f.Twin && f.AliasOf == null && ModPaths.SameGamePath(f.GamePath, edit.GamePath))?.ModRoot
                ?? throw new InvalidDataException("Invalid animation recovery target."), StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.Key, group.ToList()));

    /// <summary>
    /// Why <paramref name="edits"/>, the save's edits to one of its groups in one mod, can't come out of its <paramref name="meta"/>
    /// (<paramref name="reverseProblem"/> says), or null when they can or the meta holds none of them while the commit or an undo stopped
    /// part way (never written, or taken out already).
    /// </summary>
    private static string? GroupUndoProblem(AnimationEditJournal journal, JsonObject meta, IReadOnlyList<SilentTwinMeta.TwinEdit> edits,
        Func<JsonObject, IReadOnlyList<SilentTwinMeta.TwinEdit>, string?> reverseProblem) =>
        reverseProblem(meta, edits) is not { } problem ? null
        : journal.State is "Committing" or "RecoveryRequired" or "Undoing" && SilentTwinMeta.HoldsNone(meta, edits) ? null
        : problem;

    /// <summary>
    /// Before an In place undo writes anything: the save's group edits can come out of each mod's meta.json (<see cref="GroupsUndone"/>; unless
    /// <paramref name="edits"/> is false: a batch's newer save in the same mod changes them first), and each twin and face pack the save took
    /// out is in its backup, or back as it was.
    /// </summary>
    private static void CheckTwinUndo(AnimationEditJournal journal, Func<AnimationFileChange, string> backup, bool edits = true)
    {
        if (edits)
            foreach (var root in EditedRoots(journal))
            {
                JsonObject meta;
                lock (Studio.Services.Project.ModFiles.Gate)
                    meta = ModMetadata.LoadV4ModMetadata(root);
                if (GroupsUndone(journal, root, meta).Problem is { } problem) throw new IOException(problem);
            }
        CheckDroppedFacePacks(journal);
        foreach (var file in journal.DroppedTwins)
        {
            if (!file.Twin || !ModPaths.IsSafeModName(file.ModDirectory) || !AnimationDependencies.SafeGamePath(file.GamePath) ||
                !AnimationResources.SafeModRelativePath(file.RelativePath, file.GamePath) ||
                !journal.Files.Any(f => string.Equals(f.ModRoot, file.ModRoot, StringComparison.OrdinalIgnoreCase)) ||
                !string.Equals(Path.GetFullPath(Path.Combine(file.ModRoot, file.RelativePath)), Path.GetFullPath(file.Target), StringComparison.OrdinalIgnoreCase) ||
                !PathRules.IsPathWithin(file.Target, file.ModRoot))
                throw new InvalidDataException("Invalid animation recovery target.");
            TextureFiles.EnsureLocalPath(file.Target);
            if (!File.Exists(file.Target)) RequireHash(backup(file), file.BeforeHash);
            else if (HashFile(file.Target) != file.BeforeHash) throw new IOException($"{file.Target} was changed after this save. Undo will not overwrite it.");
        }
    }

    /// <summary>
    /// An In place undo's first write: the save's group edits out of each mod's meta.json (<see cref="GroupsUndone"/>), one write each under
    /// the gate. A mod that holds none of them while the commit or an undo stopped part way is left as it is.
    /// </summary>
    internal static void UndoTwinMetadata(AnimationEditJournal journal)
    {
        foreach (var root in EditedRoots(journal))
            lock (Studio.Services.Project.ModFiles.Gate)
            {
                var meta = ModMetadata.LoadV4ModMetadata(root);
                var (undone, problem) = GroupsUndone(journal, root, meta);
                if (problem is not null) throw new IOException(problem);
                if (JsonNode.DeepEquals(undone, meta)) continue;
                ModMetadata.TouchV4ModMetadata(undone);
                ModMetadata.WriteJsonAtomic(Path.Combine(root, "meta.json"), undone);
            }
    }

    /// <summary>An In place undo's last write: its new twins go once nothing maps them (gone already is fine), and the twins it took out come back.</summary>
    private static void UndoTwinFiles(AnimationEditJournal journal, Func<AnimationFileChange, string> backup)
    {
        foreach (var mod in journal.Files.Where(IsNewTwin).GroupBy(f => f.ModRoot, StringComparer.OrdinalIgnoreCase))
        {
            HashSet<string> mapped;
            lock (Studio.Services.Project.ModFiles.Gate)
                mapped = File.Exists(Path.Combine(mod.Key, "meta.json")) ? ModMetadata.MappedModFiles(ModMetadata.LoadV4ModMetadata(mod.Key)) : [];
            foreach (var twin in mod)
                if (!mapped.Contains(twin.RelativePath.Replace('\\', '/').TrimStart('/')) && File.Exists(twin.Target))
                    File.Delete(twin.Target);
        }
        foreach (var file in journal.DroppedTwins.Where(file => !File.Exists(file.Target)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(backup(file)));
        }
    }

    /// <summary>
    /// An undo's last write to the face packs, once the group edits are out: the save's own go once nothing maps them (gone already is fine),
    /// and those it took out come back from their backups beside the journal.
    /// </summary>
    private static void UndoFacePackFiles(AnimationEditJournal journal)
    {
        foreach (var mod in journal.Files.Where(f => f.FacePack).GroupBy(f => f.ModRoot, StringComparer.OrdinalIgnoreCase))
        {
            HashSet<string> mapped;
            lock (Studio.Services.Project.ModFiles.Gate)
                mapped = File.Exists(Path.Combine(mod.Key, "meta.json")) ? ModMetadata.MappedModFiles(ModMetadata.LoadV4ModMetadata(mod.Key)) : [];
            foreach (var pack in mod)
                if (!mapped.Contains(pack.RelativePath.Replace('\\', '/').TrimStart('/')) && File.Exists(pack.Target))
                    File.Delete(pack.Target);
        }
        foreach (var file in journal.DroppedFacePacks.Where(file => !File.Exists(file.Target)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Backup));
        }
    }

    /// <summary>Before an undo writes anything: each face pack the save took out is back as it was, or its backup is.</summary>
    private static void CheckDroppedFacePacks(AnimationEditJournal journal)
    {
        foreach (var file in journal.DroppedFacePacks)
        {
            TextureFiles.EnsureLocalPath(file.Target);
            if (!File.Exists(file.Target)) RequireHash(file.Backup, file.BeforeHash);
            else if (HashFile(file.Target) != file.BeforeHash) throw new IOException($"{file.Target} was changed after this save. Undo will not overwrite it.");
        }
    }

    /// <summary>
    /// A face pack the save took out names a pack file of the group's own, at a safe path inside a mod the save writes, with its backup
    /// beside the journal.
    /// </summary>
    private void ValidateDroppedFacePack(AnimationEditJournal journal, AnimationFileChange file)
    {
        var relative = file.RelativePath.Replace('\\', '/');
        if (!file.FacePack || !ModFacePackMeta.IsPackPath(file.GamePath) || !AnimationDependencies.SafeGamePath(file.GamePath) ||
            !ModPaths.IsSafeModName(file.ModDirectory) || !relative.StartsWith(ModFacePackMeta.Folder, StringComparison.OrdinalIgnoreCase) ||
            !AnimationResources.SafeModRelativePath(relative, file.GamePath) ||
            !journal.Files.Any(f => string.Equals(f.ModRoot, file.ModRoot, StringComparison.OrdinalIgnoreCase)) &&
            !string.Equals(journal.ModRoot, file.ModRoot, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(Path.Combine(file.ModRoot, file.RelativePath)), Path.GetFullPath(file.Target), StringComparison.OrdinalIgnoreCase) ||
            !PathRules.IsPathWithin(file.Target, file.ModRoot) || !PathRules.IsPathWithin(file.Backup, store.DirectoryFor(journal.Id)))
            throw new InvalidDataException("Invalid animation recovery target.");
        TextureFiles.EnsureLocalPath(file.Target);
    }

    /// <summary>
    /// A face library PAP a save writes into an expression library mod other than its own: its game path
    /// (chara/human/&lt;race&gt;/animation/&lt;face&gt;/nonresident/&lt;pack&gt;.pap), its bytes, the library's folder name, root and
    /// marker, whether the save makes the library, and for an existing one the file the collection resolves the game path to
    /// (null when it has none for that face folder yet). <paramref name="Mixed"/>: the faces of a timeline from several sets,
    /// copied in so it plays them all; undoing the save once a later one changed the library leaves them there.
    /// </summary>
    internal sealed record LibraryFile(string GamePath, byte[] Bytes, string ModDirectory, string ModRoot,
        Timeline.FaceLibraryMarker Marker, bool Created, AnimationResource? Current, bool Mixed = false);

    /// <summary>What undoing a save's library file does, decided before anything is written.</summary>
    internal enum LibraryUndo { Nothing, Restore, Disable, Leave }

    /// <summary>The message of an undo that leaves a library a later save changed.</summary>
    internal const string LibraryLeftMessage = "Copied faces were kept in the library.";

    /// <summary>
    /// Stages the library file in the job folder as <paramref name="name"/>, at a fresh path in the library (the game keeps an unchanged
    /// path's file). <paramref name="inMadeLibrary"/>: a race file of a library the save makes, whose folder isn't there yet. A race file with
    /// <paramref name="sharesWith"/>, an earlier race file of the save with the same bytes, maps that one's file instead of staging its own.
    /// </summary>
    private async Task<AnimationLibraryEdit> StageLibraryAsync(AnimationEditJournal journal, LibraryFile library, string dir, CancellationToken token,
        string name = "library.staged", bool inMadeLibrary = false, AnimationLibraryEdit? sharesWith = null)
    {
        token.ThrowIfCancellationRequested();
        var marker = library.Marker;
        if (!Timeline.FaceLibraryIndex.TryParse(library.GamePath, out _, out _, out var pack) || pack != marker.Pack ||
            marker.Version != Timeline.FaceLibraryMod.Version || string.IsNullOrWhiteSpace(marker.Name) ||
            Timeline.FaceLibraryMod.PackName(marker.Pack) != marker.Pack)
            throw new InvalidDataException($"{library.GamePath} does not belong to that library.");
        if (!(library.Created ? ModPaths.IsSafeNewModName(library.ModDirectory) : ModPaths.IsSafeModName(library.ModDirectory)))
            throw new InvalidDataException("Invalid library name.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(library.ModRoot));
        TextureFiles.EnsureLocalPath(root);
        if (journal.Files.Select(f => (f.ModDirectory, f.ModRoot)).Append((journal.ModDirectory, journal.ModRoot)).Where(m => m.ModRoot.Length > 0)
                .Any(m => string.Equals(m.ModDirectory, library.ModDirectory, StringComparison.OrdinalIgnoreCase) ||
                          PathRules.IsPathWithin(root, m.ModRoot) || PathRules.IsPathWithin(m.ModRoot, root)))
            throw new InvalidDataException("Faces must be saved to a separate library, not the saved mod.");
        if (library.Created)
        {
            if (library.Current != null || !string.Equals(Path.GetFileName(root), library.ModDirectory, StringComparison.Ordinal))
                throw new InvalidDataException("Invalid library name.");
            if (Directory.Exists(root)) throw new IOException("That library already exists. Choose a new name.");
        }
        else if (inMadeLibrary)
        {
            // Its library's own file makes the folder; the commit checks it once that is written.
            if (library.Current != null) throw new InvalidDataException("Invalid library name.");
        }
        else
        {
            if (!Timeline.FaceLibraryMod.TryRead(root, out var found) || found != marker)
                throw new IOException("That mod is no longer the expected expression library.");
            if (library.Current is { } current)
            {
                if (!AnimationResources.CanReplace(current) || !ModPaths.SameGamePath(current.GamePath, library.GamePath) ||
                    !string.Equals(current.ModDirectory, library.ModDirectory, StringComparison.Ordinal) || !PathRules.SamePhysicalPath(current.ModRoot, root))
                    throw new IOException($"{library.GamePath} has no writable file in the library.");
                if ((File.GetAttributes(current.ResolvedPath) & FileAttributes.ReadOnly) != 0) throw new IOException($"{current.ResolvedPath} is read-only.");
            }
        }
        var renamedFrom = library.Current?.RelativePath;
        if (sharesWith != null)
        {
            var writer = sharesWith.File;
            if (sharesWith.SharedFile || writer.AfterHash != AnimationPap.Hash(library.Bytes))
                throw new InvalidDataException("Invalid face library target.");
            var shared = new AnimationLibraryEdit
            {
                ModDirectory = library.ModDirectory, ModRoot = root, Created = library.Created, Name = marker.Name, Pack = marker.Pack,
                Automatic = marker.Automatic, Mixed = library.Mixed, SharedFile = true,
                File = new AnimationFileChange(library.GamePath, writer.Target, library.ModDirectory, root, writer.RelativePath, library.Current?.Hash ?? "",
                    writer.AfterHash, "", writer.Staged, renamedFrom),
            };
            ValidateLibrary(journal, shared);
            return shared;
        }
        string relative, target;
        // A name none of the save's other library files takes: a file the library maps at several race paths gives each its own.
        do
        {
            relative = AnimationFileRename.NextRelativePath(renamedFrom ?? "files/" + library.GamePath);
            target = Path.GetFullPath(Path.Combine(root, relative));
        }
        while (Libraries(journal).Any(written => string.Equals(Path.GetFullPath(written.File.Target), target, StringComparison.OrdinalIgnoreCase)));
        TextureFiles.EnsureLocalPath(target);
        if (!PathRules.IsPathWithin(target, root)) throw new IOException("The output path is outside the mod folder.");
        if (File.Exists(target)) throw new IOException($"{target} already exists.");
        var staged = Path.Combine(dir, name);
        await File.WriteAllBytesAsync(staged, library.Bytes, token);
        var after = AnimationPap.Hash(library.Bytes);
        if (AnimationPap.Hash(await File.ReadAllBytesAsync(staged, token)) != after) throw new IOException("The temporary output file could not be verified.");
        var edit = new AnimationLibraryEdit
        {
            ModDirectory = library.ModDirectory, ModRoot = root, Created = library.Created, Name = marker.Name, Pack = marker.Pack,
            Automatic = marker.Automatic, Mixed = library.Mixed,
            File = new AnimationFileChange(library.GamePath, target, library.ModDirectory, root, relative, library.Current?.Hash ?? "", after, "",
                staged, renamedFrom),
        };
        ValidateLibrary(journal, edit);
        return edit;
    }

    /// <summary>The library entry's rules on top of <see cref="ValidateTarget"/>: its file is the library's PAP for its pack, in its own mod.</summary>
    internal void ValidateLibrary(AnimationEditJournal journal, AnimationLibraryEdit library)
    {
        var file = library.File;
        if (file is null || file.AddedFor != null || file.AliasOf != null || file.AddedForFile != null ||
            !string.Equals(file.ModDirectory, library.ModDirectory, StringComparison.Ordinal) || !PathRules.SamePhysicalPath(file.ModRoot, library.ModRoot) ||
            !Timeline.FaceLibraryIndex.TryParse(file.GamePath, out _, out _, out var pack) || pack != library.Pack ||
            Timeline.FaceLibraryMod.PackName(library.Pack) != library.Pack || string.IsNullOrWhiteSpace(library.Name) ||
            (file.BeforeHash.Length > 0) != (file.RenamedFromRelativePath is { Length: > 0 }) ||
            library.Created && file.BeforeHash.Length > 0)
            throw new InvalidDataException("Invalid face library target.");
        ValidateTarget(journal, file);
    }

    /// <summary>
    /// Stages <paramref name="races"/>, the library's other race and face folders, after its own file (<paramref name="library"/>): each a
    /// file of the same library at a game path of its own, staged as that file is, never as a library it makes. With <paramref name="share"/>
    /// one with the bytes of an earlier one maps that one's file (<see cref="SameBytesWriters"/>).
    /// </summary>
    private async Task StageRaceLibrariesAsync(AnimationEditJournal journal, LibraryFile library, IReadOnlyList<LibraryFile> races, string dir,
        CancellationToken token, bool share = false)
    {
        var paths = new List<string> { library.GamePath };
        var writers = share ? SameBytesWriters([.. races.Select(race => race?.Bytes ?? [])]) : null;
        for (var i = 0; i < races.Count; i++)
        {
            var race = races[i] ?? throw new InvalidDataException("Invalid face library target.");
            if (!string.Equals(race.ModDirectory, library.ModDirectory, StringComparison.Ordinal) ||
                !PathRules.SamePhysicalPath(race.ModRoot, library.ModRoot) || race.Marker != library.Marker)
                throw new InvalidDataException("Race library files must belong to the same library.");
            if (paths.Any(path => ModPaths.SameGamePath(path, race.GamePath)))
                throw new InvalidDataException($"{race.GamePath} would be written twice.");
            paths.Add(race.GamePath);
            journal.RaceLibraries.Add(await StageLibraryAsync(journal, race with { Created = false, Mixed = library.Mixed }, dir, token,
                $"library-race-{i}.staged", library.Created, writers != null && writers[i] != i ? journal.RaceLibraries[writers[i]] : null));
        }
        ValidateLibraries(journal);
    }

    /// <summary>
    /// For each of <paramref name="files"/>, the first one with the same bytes: itself for the first of its bytes, which is written, else the
    /// earlier one whose file it maps.
    /// </summary>
    internal static int[] SameBytesWriters(IReadOnlyList<byte[]> files)
    {
        var writers = new int[files.Count];
        var first = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < files.Count; i++)
        {
            var hash = AnimationPap.Hash(files[i]);
            if (!first.TryGetValue(hash, out var same))
                first[hash] = same = [];
            var match = same.FirstOrDefault(j => files[j].AsSpan().SequenceEqual(files[i]), -1);
            writers[i] = match < 0 ? i : match;
            if (match < 0)
                same.Add(i);
        }
        return writers;
    }

    /// <summary>The library files a save writes: its library's own, then each race file (none for a save without a library).</summary>
    internal static IEnumerable<AnimationLibraryEdit> Libraries(AnimationEditJournal journal) =>
        journal.Library is { } library ? [library, .. journal.RaceLibraries] : [];

    /// <summary>
    /// <see cref="ValidateLibrary"/> on the save's library and each of its race files, which are files of that library (not one they make)
    /// at game paths of their own; in a library the save makes, each is new.
    /// </summary>
    internal void ValidateLibraries(AnimationEditJournal journal)
    {
        if (journal.Library is not { } library)
        {
            if (journal.RaceLibraries.Count > 0) throw new InvalidDataException("Invalid face library target.");
            return;
        }
        ValidateLibrary(journal, library);
        var paths = new List<string> { library.File.GamePath };
        // Each file of the save at a target of its own: two writes to one file would leave one path mapping the other's bytes.
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(library.File.Target) };
        var writers = new List<AnimationLibraryEdit>();
        foreach (var race in journal.RaceLibraries)
        {
            if (race?.File is null || race.Created || !string.Equals(race.ModDirectory, library.ModDirectory, StringComparison.Ordinal) ||
                !PathRules.SamePhysicalPath(race.ModRoot, library.ModRoot) || race.Name != library.Name || race.Pack != library.Pack ||
                race.Automatic != library.Automatic || race.Mixed != library.Mixed || library.Created && race.File.BeforeHash.Length > 0 ||
                paths.Any(path => ModPaths.SameGamePath(path, race.File.GamePath)))
                throw new InvalidDataException("Invalid face library target.");
            ValidateLibrary(journal, race);
            // A shared race file maps an earlier race file's file, the one that writes it, as staged for it.
            if (race.SharedFile)
            {
                if (!writers.Any(writer => string.Equals(Path.GetFullPath(writer.File.Target), Path.GetFullPath(race.File.Target), StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(writer.File.RelativePath, race.File.RelativePath, StringComparison.Ordinal) && writer.File.AfterHash == race.File.AfterHash &&
                        string.Equals(writer.File.Staged, race.File.Staged, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Invalid face library target.");
            }
            else
            {
                if (!targets.Add(Path.GetFullPath(race.File.Target))) throw new InvalidDataException("Invalid face library target.");
                writers.Add(race);
            }
            paths.Add(race.File.GamePath);
        }
        if (journal.RaceLibrariesWritten < 0 || journal.RaceLibrariesWritten > journal.RaceLibraries.Count)
            throw new InvalidDataException("Invalid face library target.");
    }

    /// <summary>Whether an undo's library steps put back any file: then the library must still be where Penumbra has it.</summary>
    private static bool Restores(LibraryUndo library, IEnumerable<LibraryUndo> races) =>
        library == LibraryUndo.Restore || races.Contains(LibraryUndo.Restore);

    /// <summary>
    /// The commit's checks of the library through Penumbra, before any file is written; then <see cref="CheckLibraryBefore"/>, on its race
    /// files too. A library the save makes isn't there yet: its race files are checked as each is written.
    /// </summary>
    private async Task CheckLibraryAsync(AnimationEditJournal journal, AnimationLibraryEdit library)
    {
        ValidateLibraries(journal);
        if (library.Created)
        {
            var root = await animationMods.AnimationModRootAsync();
            TextureFiles.EnsureLocalPath(root);
            if (!PathRules.SamePhysicalPath(library.ModRoot, Path.Combine(root, library.ModDirectory)))
                throw new IOException("A new library must be inside Penumbra's mod folder.");
        }
        else
        {
            await animationMods.CheckAnimationModRootAsync(library.ModDirectory, library.ModRoot);
            if (library.File.RenamedFromRelativePath is { Length: > 0 })
            {
                var mapping = await animationMods.ResolveAnimationPathAsync(journal.Request.Capture.CollectionId, library.File.GamePath);
                if (!PathRules.SamePhysicalPath(mapping, OldTargetPath(library.File)))
                    throw new IOException($"The mapping for {library.File.GamePath} changed. Refresh and retry.");
            }
            // In one framework call: a save can write a few hundred race files.
            var renamed = journal.RaceLibraries.Where(race => race.File.RenamedFromRelativePath is { Length: > 0 }).ToList();
            var resolved = await animationMods.ResolveAnimationPathsAsync(journal.Request.Capture.CollectionId, renamed.Select(race => race.File.GamePath));
            foreach (var race in renamed)
                if (!PathRules.SamePhysicalPath(resolved[race.File.GamePath], OldTargetPath(race.File)))
                    throw new IOException($"The mapping for {race.File.GamePath} changed. Refresh and retry.");
        }
        // Off the game thread: an All races save checks a few hundred files.
        await Task.Run(() =>
        {
            CheckLibraryBefore(library);
            if (!library.Created)
                foreach (var race in journal.RaceLibraries) CheckLibraryBefore(race);
        });
    }

    /// <summary>
    /// Before the library file is written: a new library's folder isn't there yet; an existing library is still the same
    /// one, and its file is still the one the save was built from, or it still maps no file at that game path.
    /// </summary>
    internal static void CheckLibraryBefore(AnimationLibraryEdit library)
    {
        var file = library.File;
        if (library.Created)
        {
            if (Directory.Exists(library.ModRoot)) throw new IOException("Another operation created the new library folder.");
            return;
        }
        if (!Timeline.FaceLibraryMod.TryRead(library.ModRoot, out var marker) || marker.Name != library.Name || marker.Pack != library.Pack)
            throw new IOException("That mod is no longer the expected expression library.");
        if (file.RenamedFromRelativePath is { Length: > 0 } old)
        {
            if (!ModMetadata.AnimationMappedFiles(library.ModRoot, file.GamePath).Any(mapped => SameModFile(mapped, old)))
                throw new IOException($"The library no longer maps {file.GamePath} to {old}. Refresh and retry.");
            RequireHash(OldTargetPath(file), file.BeforeHash);
        }
        else if (ModMetadata.ModMapsGamePath(library.ModRoot, file.GamePath))
            throw new IOException($"The library already maps {file.GamePath}. Refresh and retry.");
        if (File.Exists(file.Target)) throw new IOException($"Another operation created {file.Target}.");
    }

    /// <summary>
    /// Writes the library file, after the save's own files. An existing library's file is backed up, and the journal
    /// records the backup, before the new file lands at its fresh path and the library maps it there. A new library gets
    /// its folder, the job's ownership marker, the file, meta.json and last its library marker, so a half-made one is never listed.
    /// The race files follow (<see cref="WriteRaceLibraries"/>). Plain file work: the commit runs it off the game thread.
    /// </summary>
    internal void WriteLibrary(AnimationEditJournal journal, string? author)
    {
        var library = journal.Library ?? throw new InvalidDataException("This save has no library to write.");
        ValidateLibraries(journal);
        CheckLibraryBefore(library);
        WriteLibraryFile(journal, library, author);
        if (journal.RaceLibraries.Count > 0) WriteRaceLibraries(journal, library);
    }

    /// <summary>
    /// Writes the library's race files once its own file is written: every one is checked first (in a library the save makes, now
    /// that its folder is there), so a refusal leaves them all unwritten. Then the old files' backups and the count of race files
    /// written go into one save of the journal before any file changes, the files land at their fresh paths, the library maps them
    /// all in one write of meta.json, and the old files no path maps any more go.
    /// </summary>
    private void WriteRaceLibraries(AnimationEditJournal journal, AnimationLibraryEdit library)
    {
        foreach (var race in journal.RaceLibraries) CheckLibraryBefore(race);
        foreach (var race in journal.RaceLibraries.Where(race => race.File.RenamedFromRelativePath is { Length: > 0 }))
        {
            var file = race.File;
            var backup = backups.Create(OldTargetPath(file), file.ModDirectory, file.RenamedFromRelativePath!);
            RequireHash(backup, file.BeforeHash);
            race.File = file with { Backup = backup };
        }
        // As if every race file were written: an undo after a stop checks each, and finds one never written as it was.
        journal.RaceLibrariesWritten = journal.RaceLibraries.Count; store.Save(journal);
        foreach (var race in journal.RaceLibraries)
        {
            var file = race.File;
            if (file.RenamedFromRelativePath is { Length: > 0 }) RequireHash(OldTargetPath(file), file.BeforeHash);
            // A shared file is written once, by the race file it shares.
            if (race.SharedFile) continue;
            RequireHash(file.Staged, file.AfterHash);
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
        }
        var unused = ModMetadata.MapLibraryFiles(library.ModRoot,
            [.. journal.RaceLibraries.Select(race => (race.File.GamePath, race.File.RenamedFromRelativePath is { Length: > 0 } from ? from : null, race.File.RelativePath))]);
        // An old file another game path still maps stays; the backup brings back the others on undo.
        foreach (var old in unused)
            if (journal.RaceLibraries.FirstOrDefault(race => race.File.RenamedFromRelativePath is { } from && SameModFile(from, old)) is { } renamed)
                try { File.Delete(OldTargetPath(renamed.File)); } catch (IOException) { }
    }

    /// <summary><see cref="WriteLibrary"/>'s writes of one library file, once its checks passed.</summary>
    private void WriteLibraryFile(AnimationEditJournal journal, AnimationLibraryEdit library, string? author)
    {
        var file = library.File;
        var renamed = file.RenamedFromRelativePath is { Length: > 0 };
        if (library.Created)
        {
            Directory.CreateDirectory(library.ModRoot);
            AnimationJournalStore.WriteAtomic(Path.Combine(library.ModRoot, ".instant-edit-animation.json"), JsonSerializer.SerializeToUtf8Bytes(new { Id = journal.Id }));
        }
        else if (renamed)
        {
            var backup = backups.Create(OldTargetPath(file), file.ModDirectory, file.RenamedFromRelativePath!);
            RequireHash(backup, file.BeforeHash);
            library.File = file = file with { Backup = backup }; store.Save(journal);
            RequireHash(OldTargetPath(file), file.BeforeHash);
        }
        RequireHash(file.Staged, file.AfterHash);
        Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
        AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
        if (library.Created)
        {
            var meta = ModMetadata.CreateV4ModMetadata(library.Name, ModMetadata.AuthorOrDefault(author), "Expression library made by XIV Instant Edit.",
                "1.0", new JsonObject
                {
                    ["Files"] = new JsonObject { [file.GamePath] = file.RelativePath },
                    ["FileSwaps"] = new JsonObject(),
                    ["Manipulations"] = new JsonArray(),
                });
            AnimationJournalStore.WriteAtomic(Path.Combine(library.ModRoot, "meta.json"), JsonSerializer.SerializeToUtf8Bytes(meta));
            AnimationJournalStore.WriteAtomic(Path.Combine(library.ModRoot, Timeline.FaceLibraryMod.MarkerFile), System.Text.Encoding.UTF8.GetBytes(
                Timeline.FaceLibraryMod.Serialize(new Timeline.FaceLibraryMarker(Timeline.FaceLibraryMod.Version, library.Name, library.Pack, library.Automatic))));
        }
        else if (renamed)
        {
            // The old file stays while another game path maps it; the backup brings it back on undo otherwise.
            if (!ModMetadata.RenameAnimationFileMapping(file.ModRoot, file.GamePath, file.RenamedFromRelativePath!, file.RelativePath))
                try { File.Delete(OldTargetPath(file)); } catch (IOException) { }
        }
        else ModMetadata.AddDefaultFileMapping(file.ModRoot, file.GamePath, file.RelativePath);
    }

    /// <summary>
    /// Before an undo writes anything: what putting the library file back takes. Still what the save wrote, or never
    /// written: restore the old file and mapping, or disable a library the save made. Changed by a later save since:
    /// a mixed timeline's copied faces stay (<see cref="LibraryUndo.Leave"/>), as nothing is lost by keeping them; any other
    /// save's undo is refused, as that save built on this one's faces. So is a library a later save plays its faces from
    /// (<paramref name="inUse"/>), or one this save made that a later save added another race or face folder to.
    /// The race files are checked too (see the overload with their steps).
    /// </summary>
    internal LibraryUndo CheckLibraryUndo(AnimationEditJournal journal, bool inUse = false) => CheckLibraryUndo(journal, out _, inUse);

    /// <summary>
    /// <see cref="CheckLibraryUndo(AnimationEditJournal, bool)"/> on the library's own file and on each race file the commit got to, with
    /// the race files' steps (<paramref name="races"/>, in their order); one that refuses refuses the whole undo. A race file in a library
    /// the save made goes with the library (Disable). When the save made the library and one of its race files is left, the library is too.
    /// </summary>
    internal LibraryUndo CheckLibraryUndo(AnimationEditJournal journal, out LibraryUndo[] races, bool inUse = false)
    {
        var library = journal.Library ?? throw new InvalidDataException("This save did not write a library.");
        ValidateLibraries(journal);
        // The save's own game paths in the library: its race files there are no later save's growth.
        var own = Libraries(journal).Select(written => written.File.GamePath).ToArray();
        var step = CheckLibraryFileUndo(journal, library, library.Created, own, inUse);
        races = [.. journal.RaceLibraries.Select((race, i) =>
            i < journal.RaceLibrariesWritten ? CheckLibraryFileUndo(journal, race, library.Created, own, inUse) : LibraryUndo.Nothing)];
        return library.Created && step == LibraryUndo.Disable && races.Contains(LibraryUndo.Leave) ? LibraryUndo.Leave : step;
    }

    /// <summary><see cref="CheckLibraryUndo(AnimationEditJournal, out LibraryUndo[], bool)"/> off the game thread: it reads and hashes every library file.</summary>
    private Task<(LibraryUndo Library, LibraryUndo[] Races)> CheckLibraryUndoAsync(AnimationEditJournal journal, bool inUse) =>
        Task.Run(() => (CheckLibraryUndo(journal, out var races, inUse), races));

    /// <summary>
    /// One library file's step: <paramref name="made"/> when the save made its library, <paramref name="own"/> the game paths the save
    /// writes there.
    /// </summary>
    private LibraryUndo CheckLibraryFileUndo(AnimationEditJournal journal, AnimationLibraryEdit library, bool made, IReadOnlyCollection<string> own,
        bool inUse)
    {
        var file = library.File;
        if (inUse) return Changed();
        if (made)
        {
            if (!Directory.Exists(library.ModRoot)) return LibraryUndo.Nothing;
            var owner = Path.Combine(library.ModRoot, ".instant-edit-animation.json");
            if (!File.Exists(owner))
            {
                // Stopped right after making the folder: nothing in it to put back, and the save's own files still go back.
                if (!Directory.EnumerateFileSystemEntries(library.ModRoot).Any()) return LibraryUndo.Nothing;
                throw new IOException("The created library's ownership marker is missing.");
            }
            using (var json = JsonDocument.Parse(File.ReadAllText(owner)))
                if (json.RootElement.GetProperty("Id").GetGuid() != journal.Id) throw new IOException("The library belongs to a different animation save.");
            // Stopped before its meta.json: never listed by Penumbra, and disabling it changes nothing.
            if (!File.Exists(Path.Combine(library.ModRoot, "meta.json"))) return LibraryUndo.Disable;
        }
        else if (!Timeline.FaceLibraryMod.TryRead(library.ModRoot, out var marker) || marker.Name != library.Name || marker.Pack != library.Pack)
            return Changed();
        IReadOnlyList<string> mapped;
        bool grown;
        try
        {
            mapped = ModMetadata.AnimationMappedFiles(library.ModRoot, file.GamePath);
            // The library this save made holds only its own files: anything else came from a later save, and disabling would take it away.
            grown = made && ModMetadata.MapsOtherGamePaths(library.ModRoot, own);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { return Changed(); }
        if (grown) return Changed();
        var renamedFrom = file.RenamedFromRelativePath is { Length: > 0 } from ? from : null;
        if (mapped.Any(m => SameModFile(m, file.RelativePath)))
        {
            // Mapped here but no longer the bytes this save wrote: something rewrote the file since.
            if (!File.Exists(file.Target) || HashFile(file.Target) != file.AfterHash) return Changed();
        }
        else if (renamedFrom != null ? !mapped.Any(m => SameModFile(m, renamedFrom)) : mapped.Count > 0)
            return Changed();
        else if (!File.Exists(file.Target))
            return made ? LibraryUndo.Disable : LibraryUndo.Nothing;   // never written, or put back already
        else RequireHash(file.Target, file.AfterHash);   // written but not mapped yet
        if (made) return LibraryUndo.Disable;
        if (renamedFrom != null)
        {
            // Undo writes the backup to the original path; never over a file changed since.
            var oldTarget = OldTargetPath(file);
            if (File.Exists(oldTarget) && HashFile(oldTarget) != file.BeforeHash)
                throw new IOException($"{oldTarget} was changed after this save. Undo will not overwrite it.");
            if (!File.Exists(oldTarget)) RequireHash(ResolveBackup(file), file.BeforeHash);
        }
        return LibraryUndo.Restore;

        LibraryUndo Changed() => library.Mixed ? LibraryUndo.Leave : throw new IOException("A later save changed the library. Undo that save first.");
    }

    /// <summary>
    /// Puts the library file back as <see cref="CheckLibraryUndo"/> decided: the old file and mapping, then the new file
    /// goes; a library the save made is only disabled (<paramref name="disable"/>). The race files go first, each as its step in
    /// <paramref name="races"/> says (one in a library the save made goes with the library), all their mappings in one write of
    /// meta.json; the library is reloaded once. The file work runs off the game thread. Running it again after a stop changes nothing more.
    /// </summary>
    internal async Task UndoLibraryAsync(AnimationEditJournal journal, LibraryUndo step, Func<Task> disable, Func<Task> reload,
        IReadOnlyList<LibraryUndo>? races = null)
    {
        var library = journal.Library ?? throw new InvalidDataException("This save did not write a library.");
        races ??= [];
        if (races.Count != journal.RaceLibraries.Count) throw new InvalidDataException("Missing undo steps for some race library files.");
        var restored = await Task.Run(() =>
            UndoRaceLibraries(journal, library, races) | (step != LibraryUndo.Disable && UndoLibraryFile(journal, library, step)));
        if (step == LibraryUndo.Disable)
        {
            // Once: a retry after a stop leaves a library the user turned back on since.
            if (!library.Disabled)
            {
                await disable();
                library.Disabled = true;
                store.Save(journal);
            }
        }
        if (restored) await reload();
    }

    /// <summary>
    /// <see cref="UndoLibraryAsync"/>'s race files: the note for those left (Leave); for those put back (Restore), each old file back
    /// from its backup when it isn't there as it was, every mapping back in one write of meta.json, then the new files. True when it
    /// put a file back.
    /// </summary>
    private bool UndoRaceLibraries(AnimationEditJournal journal, AnimationLibraryEdit library, IReadOnlyList<LibraryUndo> races)
    {
        if (races.Contains(LibraryUndo.Leave)) UndoLibraryFile(journal, library, LibraryUndo.Leave);
        var restoring = journal.RaceLibraries.Where((race, i) => races[i] == LibraryUndo.Restore).Select(race => race.File).ToList();
        if (restoring.Count == 0) return false;
        foreach (var file in restoring.Where(file => file.RenamedFromRelativePath is { Length: > 0 }))
        {
            var oldTarget = OldTargetPath(file);
            if (!File.Exists(oldTarget) || HashFile(oldTarget) != file.BeforeHash)
                AnimationJournalStore.WriteAtomic(oldTarget, File.ReadAllBytes(ResolveBackup(file)));
        }
        ModMetadata.UnmapLibraryFiles(library.ModRoot,
            [.. restoring.Select(file => (file.GamePath, file.RenamedFromRelativePath is { Length: > 0 } from ? from : null, file.RelativePath))]);
        // A file several race files share stays while a game path of the library still maps it (one this undo leaves).
        var shared = journal.RaceLibraries.Where(race => race.SharedFile).Select(race => Path.GetFullPath(race.File.Target)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in restoring.DistinctBy(file => Path.GetFullPath(file.Target), StringComparer.OrdinalIgnoreCase))
            if (File.Exists(file.Target) && HashFile(file.Target) == file.AfterHash &&
                !(shared.Contains(Path.GetFullPath(file.Target)) && ModMetadata.MapsFile(library.ModRoot, file.RelativePath)))
                File.Delete(file.Target);
        return true;
    }

    /// <summary>
    /// <see cref="UndoLibraryAsync"/> on one library file, but for Disable, which is the library's: its old file and mapping back
    /// (Restore), or the note that the faces stay (Leave). True when it put a file back.
    /// </summary>
    private bool UndoLibraryFile(AnimationEditJournal journal, AnimationLibraryEdit library, LibraryUndo step)
    {
        var file = library.File;
        switch (step)
        {
            case LibraryUndo.Leave:
                if (!journal.Message.Contains(LibraryLeftMessage, StringComparison.Ordinal))
                {
                    journal.Message = journal.Message.Length == 0 ? LibraryLeftMessage : journal.Message + " " + LibraryLeftMessage;
                    store.Save(journal);
                }
                return false;
            case LibraryUndo.Restore:
                if (file.RenamedFromRelativePath is { Length: > 0 } old)
                {
                    var oldTarget = OldTargetPath(file);
                    if (!File.Exists(oldTarget) || HashFile(oldTarget) != file.BeforeHash)
                        AnimationJournalStore.WriteAtomic(oldTarget, File.ReadAllBytes(ResolveBackup(file)));
                    try { ModMetadata.RenameAnimationFileMapping(file.ModRoot, file.GamePath, file.RelativePath, old); }
                    catch (InvalidDataException) { /* Already points back at the original path. */ }
                }
                else ModMetadata.RemoveAnimationResourceMapping(file.ModRoot, file.GamePath, file.RelativePath);
                if (File.Exists(file.Target) && HashFile(file.Target) == file.AfterHash) File.Delete(file.Target);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Stages the sound and effect files the save adds to libraries, each at its game path in its library. A file the library
    /// already has with the same bytes is left out; one it has with other bytes, or a file already at the path, is refused.
    /// </summary>
    private async Task StageLibraryFilesAsync(AnimationEditJournal journal, IReadOnlyList<(Timeline.TimelineLibraryFile File, string ModRoot)> files,
        string dir, CancellationToken token)
    {
        // The paths and libraries come back from the kept edits file: check them all before reading anything.
        foreach (var (file, modRoot) in files)
            if (file is null || file.Bytes is null || !ModPaths.IsSafeModName(file.ModDirectory) || !LibraryGamePath(file.GamePath) ||
                string.IsNullOrWhiteSpace(modRoot) || !Path.IsPathFullyQualified(modRoot))
                throw new InvalidDataException("Invalid library file.");
        // A new mod or new option save rewrites its mod's meta.json itself, and its undo puts that back: a library there would clash.
        foreach (var (file, _) in files)
            if (journal.ModDirectory.Length > 0 && string.Equals(file.ModDirectory, journal.ModDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Choose another library: this save already changes {file.Name}.");
        foreach (var (file, modRoot) in files)
        {
            token.ThrowIfCancellationRequested();
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modRoot));
            TextureFiles.EnsureLocalPath(root);
            try { ModMetadata.LoadV4ModMetadata(root); }
            catch (Exception e) when (e is InvalidDataException or JsonException or IOException)
            {
                throw new InvalidDataException($"Open {file.Name} in Penumbra once to update it.", e);
            }
            if (file.Replaces != null)
            {
                await StageLibraryOverwriteAsync(journal, file, root, dir, token);
                continue;
            }
            var relative = file.GamePath;
            var target = Path.GetFullPath(Path.Combine(root, relative));
            if (!PathRules.IsPathWithin(target, root)) throw new InvalidDataException("Invalid library file.");
            TextureFiles.EnsureLocalPath(target);
            var after = AnimationPap.Hash(file.Bytes);
            // The same file twice (two effects sharing a texture) is staged once.
            if (journal.LibraryFiles.FirstOrDefault(f => string.Equals(f.Target, target, StringComparison.OrdinalIgnoreCase)) is { } twice)
            {
                if (twice.AfterHash == after) continue;
                throw Taken(file);
            }
            if (ModMetadata.ModMapsGamePath(root, file.GamePath))
            {
                if (SameMappedFiles(root, file.GamePath, after)) continue;
                throw Taken(file);
            }
            if (File.Exists(target)) throw Taken(file);
            var staged = Path.Combine(dir, $"library-{journal.LibraryFiles.Count}.staged");
            await File.WriteAllBytesAsync(staged, file.Bytes, token);
            if (AnimationPap.Hash(await File.ReadAllBytesAsync(staged, token)) != after) throw new IOException("The temporary output file could not be verified.");
            journal.LibraryFiles.Add(new AnimationFileChange(file.GamePath, target, file.ModDirectory, root, relative, "", after, "", staged, null));
            journal.LibraryNames[file.ModDirectory] = file.Name;
            if (!file.Main) journal.LibraryDependencies.Add(file.GamePath);
        }
        foreach (var file in journal.LibraryFiles) ValidateLibraryFile(journal, file);

        static IOException Taken(Timeline.TimelineLibraryFile file) => new(InLibrary(file.GamePath, file.Name, file.Main));
    }

    /// <summary>
    /// Stages a library sound the save writes over: the one file the library maps its game path to, still with the bytes the edit
    /// was made on, with a copy of those beside the journal for a failed commit's rollback.
    /// </summary>
    private async Task StageLibraryOverwriteAsync(AnimationEditJournal journal, Timeline.TimelineLibraryFile file, string root, string dir, CancellationToken token)
    {
        if (!string.Equals(Path.GetExtension(file.GamePath), ".scd", StringComparison.OrdinalIgnoreCase) || !file.Main)
            throw new InvalidDataException("Invalid library file.");
        if (ModMetadata.AnimationMappedFiles(root, file.GamePath) is not [var relative])
            throw new IOException(LibraryChanged(file.GamePath, file.Name));
        var target = Path.GetFullPath(Path.Combine(root, relative));
        if (!PathRules.IsPathWithin(target, root)) throw new InvalidDataException("Invalid library file.");
        TextureFiles.EnsureLocalPath(target);
        if (!File.Exists(target) || HashFile(target) != file.Replaces) throw new IOException(LibraryChanged(file.GamePath, file.Name));
        if (journal.LibraryFiles.Any(f => string.Equals(f.Target, target, StringComparison.OrdinalIgnoreCase)))
            throw new IOException(InLibrary(file.GamePath, file.Name, false));
        var index = journal.LibraryFiles.Count;
        var after = AnimationPap.Hash(file.Bytes);
        var staged = Path.Combine(dir, $"library-{index}.staged");
        await File.WriteAllBytesAsync(staged, file.Bytes, token);
        RequireHash(staged, after);
        var before = Path.Combine(dir, $"library-{index}.before");
        File.Copy(target, before, overwrite: true);
        RequireHash(before, file.Replaces!);
        journal.LibraryFiles.Add(new AnimationFileChange(file.GamePath, target, file.ModDirectory, root, relative, file.Replaces!, after, before, staged, null));
        journal.LibraryNames[file.ModDirectory] = file.Name;
    }

    /// <summary>The refusal for a library sound that changed since the edit was made on it.</summary>
    private static string LibraryChanged(string gamePath, string library) =>
        $"{Path.GetFileName(gamePath)} changed in {library}. Open the timeline again.";

    /// <summary>The refusal for a library file whose path is taken: an import's own file can be renamed, a dependency can't.</summary>
    private static string InLibrary(string gamePath, string library, bool main) => main
        ? $"{Path.GetFileName(gamePath)} is already in {library}. Rename it."
        : $"{library} already has a different {Path.GetFileName(gamePath)}.";

    /// <summary>Whether every file the library maps <paramref name="gamePath"/> to is inside it and has the bytes hashing to <paramref name="hash"/>.</summary>
    private static bool SameMappedFiles(string root, string gamePath, string hash)
    {
        var mapped = ModMetadata.AnimationMappedFiles(root, gamePath);
        return mapped.Count > 0 && mapped.All(relative =>
        {
            var path = Path.GetFullPath(Path.Combine(root, relative));
            return PathRules.IsPathWithin(path, root) && File.Exists(path) && HashFile(path) == hash;
        });
    }

    /// <summary>The files a save may add to a sound or effect library: sounds, effects and what effects use.</summary>
    internal static bool LibraryGamePath(string? gamePath) => gamePath != null && AddedGamePath(gamePath) &&
        Path.GetExtension(gamePath).ToLowerInvariant() is ".scd" or ".avfx" or ".atex" or ".tmb";

    /// <summary>
    /// A library file entry as staging makes it: a new file at its game path inside its library, or a sound written over (with the
    /// hash it had and a copy of it in the job's folder) at the file the library maps; staged in the job's folder.
    /// </summary>
    internal void ValidateLibraryFile(AnimationEditJournal journal, AnimationFileChange file)
    {
        var overwrite = file is { BeforeHash.Length: > 0 };
        if (file is null || !ModPaths.IsSafeModName(file.ModDirectory) || !LibraryGamePath(file.GamePath) ||
            (overwrite
                ? !string.Equals(Path.GetExtension(file.GamePath), ".scd", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(file.RelativePath) ||
                  !Path.IsPathFullyQualified(file.Backup ?? "") || !PathRules.IsPathWithin(file.Backup!, store.DirectoryFor(journal.Id))
                : !string.Equals(file.RelativePath, file.GamePath, StringComparison.Ordinal) || !string.IsNullOrEmpty(file.Backup)) ||
            file.AfterHash.Length == 0 || file.RenamedFromRelativePath != null || file.AddedFor != null ||
            file.AddedForFile != null || file.AliasOf != null || file.RaceCopy ||
            !Path.IsPathFullyQualified(file.ModRoot) || !Path.IsPathFullyQualified(file.Target) || !Path.IsPathFullyQualified(file.Staged) ||
            !string.Equals(Path.GetFullPath(Path.Combine(file.ModRoot, file.RelativePath)), Path.GetFullPath(file.Target), StringComparison.OrdinalIgnoreCase) ||
            !PathRules.IsPathWithin(file.Target, file.ModRoot) || !PathRules.IsPathWithin(file.Staged, store.DirectoryFor(journal.Id)))
            throw new InvalidDataException("Invalid library file.");
        TextureFiles.EnsureLocalPath(file.Target);
        TextureFiles.EnsureLocalPath(file.Staged);
        if (overwrite) TextureFiles.EnsureLocalPath(file.Backup!);
    }

    /// <summary>
    /// Before a library file is written: nothing is at its path, and the library maps no file there; for a sound written over,
    /// the library still maps its game path to that file only, with the bytes the edit was made on.
    /// </summary>
    private static void CheckLibraryFileFree(AnimationEditJournal journal, AnimationFileChange file)
    {
        var name = journal.LibraryNames.GetValueOrDefault(file.ModDirectory) is { Length: > 0 } named ? named : file.ModDirectory;
        if (file.BeforeHash.Length > 0)
        {
            if (ModMetadata.AnimationMappedFiles(file.ModRoot, file.GamePath) is not [var relative] || !SameModFile(relative, file.RelativePath) ||
                !File.Exists(file.Target) || HashFile(file.Target) != file.BeforeHash)
                throw new IOException(LibraryChanged(file.GamePath, name));
            return;
        }
        if (File.Exists(file.Target) || ModMetadata.ModMapsGamePath(file.ModRoot, file.GamePath))
            throw new IOException(InLibrary(file.GamePath, name,
                !journal.LibraryDependencies.Contains(file.GamePath, StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>The folders a library file needs that aren't there yet, from the outermost in, inside its library.</summary>
    private static List<string> MissingLibraryFolders(AnimationFileChange file)
    {
        var missing = new List<string>();
        for (var folder = Path.GetDirectoryName(file.Target); folder != null && !Directory.Exists(folder) && IsLibraryFolder(folder, file.ModRoot);
             folder = Path.GetDirectoryName(folder))
            missing.Insert(0, folder);
        return missing;
    }

    /// <summary>A folder inside <paramref name="root"/>, never the root itself.</summary>
    private static bool IsLibraryFolder(string folder, string root) =>
        Path.IsPathFullyQualified(folder) && PathRules.IsPathWithin(folder, root) &&
        !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Writes the library files after the save's own, each mapped in its library's default data. Every one is checked
    /// before the first is written, and the journal counts each before writing it, so a rollback touches only those.
    /// </summary>
    internal void WriteLibraryFiles(AnimationEditJournal journal)
    {
        foreach (var file in journal.LibraryFiles) ValidateLibraryFile(journal, file);
        foreach (var file in journal.LibraryFiles) CheckLibraryFileFree(journal, file);
        for (var i = 0; i < journal.LibraryFiles.Count; i++)
        {
            var file = journal.LibraryFiles[i];
            CheckLibraryFileFree(journal, file);
            RequireHash(file.Staged, file.AfterHash);
            journal.LibraryFilesWritten = i + 1;
            // A sound written over keeps its place and mapping; its old bytes wait beside the journal for a rollback.
            if (file.BeforeHash.Length > 0)
            {
                RequireHash(file.Backup, file.BeforeHash);
                store.Save(journal);
                AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
                continue;
            }
            // Recorded before they are made, so a rollback after any stop finds them.
            journal.LibraryFolders.AddRange(MissingLibraryFolders(file).Where(f => !journal.LibraryFolders.Contains(f, StringComparer.OrdinalIgnoreCase)));
            store.Save(journal);
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
            ModMetadata.AddDefaultFileMapping(file.ModRoot, file.GamePath, file.RelativePath);
            store.Save(journal);
        }
    }

    /// <summary>The library files a rollback may remove: none once kept, else those the commit got to.</summary>
    private static IEnumerable<AnimationFileChange> WrittenLibraryFiles(AnimationEditJournal journal) =>
        journal.LibraryFilesKept ? [] : journal.LibraryFiles.Take(Math.Max(0, journal.LibraryFilesWritten));

    /// <summary>
    /// A failed commit's rollback of the library files: each still as the save wrote it loses its mapping, then goes; one
    /// changed since stays. Nothing once the save was activated (<see cref="AnimationEditJournal.LibraryFilesKept"/>), so
    /// Undo last save keeps them. Every entry is checked before anything is removed.
    /// </summary>
    internal void RollbackLibraryFiles(AnimationEditJournal journal) => RemoveLibraryFiles(journal);

    /// <summary><see cref="RollbackLibraryFiles"/>, returning the library mods it removed files from.</summary>
    private List<string> RemoveLibraryFiles(AnimationEditJournal journal)
    {
        var changed = new List<string>();
        if (journal.LibraryFilesKept) return changed;
        foreach (var file in journal.LibraryFiles) ValidateLibraryFile(journal, file);
        if (journal.LibraryFolders.Any(folder => LibraryOfFolder(journal, folder) == null))
            throw new InvalidDataException("Invalid library file.");
        foreach (var file in WrittenLibraryFiles(journal))
        {
            if (!File.Exists(file.Target) || HashFile(file.Target) != file.AfterHash) continue;
            // A sound written over gets its old bytes back.
            if (file.BeforeHash.Length > 0)
            {
                RequireHash(file.Backup, file.BeforeHash);
                AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Backup));
                changed.Add(file.ModDirectory);
                continue;
            }
            ModMetadata.RemoveAnimationResourceMapping(file.ModRoot, file.GamePath, file.RelativePath);
            File.Delete(file.Target);
            changed.Add(file.ModDirectory);
        }
        // The folders the commit made go too, innermost first, once nothing is left in them.
        foreach (var folder in journal.LibraryFolders.OrderByDescending(folder => folder.Length))
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                try { Directory.Delete(folder); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Something was put there meanwhile, or it's locked: it stays. */ }
        return changed;
    }

    /// <summary>The written library file whose library holds <paramref name="folder"/>; null when none does. Only those roots were checked against Penumbra.</summary>
    /// <summary>The sound and effect libraries an undo of <paramref name="journal"/> removes files or folders from, by mod folder and root.</summary>
    private static IEnumerable<(string ModDirectory, string ModRoot)> LibrariesUndone(AnimationEditJournal journal) =>
        WrittenLibraryFiles(journal).Where(f => File.Exists(f.Target))
            .Concat(journal.LibraryFilesKept ? [] : journal.LibraryFolders.Where(Directory.Exists)
                .Select(folder => LibraryOfFolder(journal, folder) ?? throw new InvalidDataException("Invalid library file.")))
            .Select(f => (f.ModDirectory, f.ModRoot)).Distinct();

    private static AnimationFileChange? LibraryOfFolder(AnimationEditJournal journal, string folder) =>
        WrittenLibraryFiles(journal).FirstOrDefault(file => IsLibraryFolder(folder, file.ModRoot));

    private static bool SameModFile(string left, string right) =>
        string.Equals(left.Replace('\\', '/').Trim().TrimStart('/'), right.Replace('\\', '/').Trim().TrimStart('/'), StringComparison.OrdinalIgnoreCase);

    private string ResolveBackup(AnimationFileChange file)
    {
        // A renamed file's backup was taken from - and is described by - the
        // original path, not the fresh one this edit wrote to.
        var relative = file.RenamedFromRelativePath is { Length: > 0 } renamedFrom ? renamedFrom : file.RelativePath;
        var target = backups.Describe(file.ModDirectory, relative);
        try { return backups.Resolve(target.Id, Path.GetFileName(file.Backup)); }
        catch (FileNotFoundException) when (legacyBackups is not null)
        {
            // Edits made before backups moved out of the cache keep theirs in the shared store.
            return legacyBackups.Resolve(target.Id, Path.GetFileName(file.Backup));
        }
    }
    /// <summary>The physical path of the original file a rename replaced, still inside its mod root.</summary>
    private static string OldTargetPath(AnimationFileChange file)
    {
        var old = file.RenamedFromRelativePath ?? throw new InvalidDataException("This file change was not renamed.");
        var path = Path.GetFullPath(Path.Combine(file.ModRoot, old));
        if (!PathRules.IsPathWithin(path, file.ModRoot)) throw new InvalidDataException("Invalid animation recovery target.");
        return path;
    }
    internal void ValidateTarget(AnimationEditJournal journal, AnimationFileChange file) =>
        ValidateTarget(journal, file, store.DirectoryFor(journal.Id), TextureFiles.EnsureLocalPath);

    /// <summary>Every file of the save: a prop's hundreds of aliases share one file, whose path is checked once.</summary>
    private void ValidateTargets(AnimationEditJournal journal)
    {
        if (journal.Files.Count == 0) return;
        var journalFolder = store.DirectoryFor(journal.Id);
        var ensureLocal = EachPathOnce();
        foreach (var file in journal.Files) ValidateTarget(journal, file, journalFolder, ensureLocal);
    }

    /// <summary><see cref="TextureFiles.EnsureLocalPath"/> for one pass over a save's files, before anything is written.</summary>
    private static Action<string> EachPathOnce()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return path =>
        {
            if (seen.Contains(path)) return;
            TextureFiles.EnsureLocalPath(path);
            seen.Add(path);
        };
    }

    private static void ValidateTarget(AnimationEditJournal journal, AnimationFileChange file, string journalFolder, Action<string> ensureLocal)
    {
        var safeRelative = file.AddedFor is null
            ? AnimationResources.SafeModRelativePath(file.RelativePath, file.GamePath) && file.AliasOf == null
            : AddedGamePath(file.GamePath, journal.Request) && AnimationDependencies.SafeGamePath(file.AddedFor) &&
              ModPaths.IsSafeGameResourcePath(file.RelativePath.Replace('\\', '/'), Path.GetExtension(file.GamePath));
        // An alias names the file of one added entry of this journal, in the same mod, for the same owner.
        if (file.AliasOf is { } of && journal.Files.Count(f => f.AliasOf == null && f.AddedFor != null &&
                string.Equals(f.GamePath, of, StringComparison.Ordinal) && string.Equals(f.Target, file.Target, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(f.RelativePath, file.RelativePath, StringComparison.Ordinal) && f.ModDirectory == file.ModDirectory &&
                string.Equals(f.ModRoot, file.ModRoot, StringComparison.OrdinalIgnoreCase) && f.AddedFor == file.AddedFor &&
                f.AddedForFile == file.AddedForFile) != 1)
            throw new InvalidDataException("Invalid animation recovery target.");
        // A face pack is a new file in the faces folder, at a face folder's nonresident PAP.
        if (file.FacePack && (file.Twin || file.AddedFor != null || file.RenamedFromRelativePath != null || file.BeforeHash.Length > 0 ||
                !ModFacePackMeta.IsPackPath(file.GamePath) || !file.RelativePath.Replace('\\', '/').StartsWith(ModFacePackMeta.Folder, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Invalid animation recovery target.");
        if (!ModPaths.IsSafeModName(file.ModDirectory) || !AnimationDependencies.SafeGamePath(file.GamePath) ||
            !safeRelative ||
            !string.Equals(Path.GetFullPath(Path.Combine(file.ModRoot, file.RelativePath)), Path.GetFullPath(file.Target), StringComparison.OrdinalIgnoreCase) ||
            !PathRules.IsPathWithin(file.Target, file.ModRoot)) throw new InvalidDataException("Invalid animation recovery target.");
        ensureLocal(file.Target);
        if (file.RenamedFromRelativePath is { Length: > 0 } renamedFrom)
        {
            if (!AnimationResources.SafeModRelativePath(renamedFrom, file.GamePath)) throw new InvalidDataException("Invalid animation recovery source.");
            ensureLocal(OldTargetPath(file));
        }
        if (!PathRules.IsPathWithin(file.Staged, journalFolder)) throw new InvalidDataException("Invalid animation staging path.");
        ensureLocal(file.Staged);
    }
    private static string HashFile(string path) { TextureFiles.EnsureLocalPath(path); return AnimationPap.Hash(File.ReadAllBytes(path)); }
    internal static Dictionary<string, string> ModHashes(string root)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Visit(string directory)
        {
            TextureFiles.EnsureLocalPath(directory);
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (result.Count >= 8192) throw new IOException("The created mod has too many files to verify.");
                result.Add(Path.GetRelativePath(root, file), HashFile(file));
            }
            foreach (var child in Directory.EnumerateDirectories(directory)) Visit(child);
        }
        Visit(root); return result;
    }
    internal static void RequireHash(string path, string hash)
    {
        if (HashFile(path) != hash) throw new IOException($"{path} changed. Stopped to protect newer work.");
    }
}
