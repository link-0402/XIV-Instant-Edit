using System.Collections.Immutable;
using System.Diagnostics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Models;

namespace InstantEdit.Services.Animations;

/// <summary>An expression a library save also makes play the saved face (Use for): its timeline key and its name.</summary>
internal sealed record ExpressionUseTarget(string Key, string Name);

/// <summary>Use for: a new mod in which an expression emote plays a face just saved into a library.</summary>
internal sealed partial class AnimationEditService
{
    /// <summary>
    /// After <paramref name="save"/>'s face went into its library: a new mod in which <paramref name="target"/>'s expression plays it, kept and
    /// looping (<see cref="ExpressionUse.Build"/>), with its own copy of the face (<paramref name="copy"/>, under the save's name) in a pack of its
    /// own for <paramref name="race"/>'s face folder <paramref name="face"/>, and for every other player race and face folder the collection has
    /// (<see cref="ExpressionFacesAsync"/>), so it plays without the library and on every character. Made as a New mod save is, above the
    /// mods that change that expression, with its own undo. The mod's name once made, and why its face doesn't play when it doesn't, else
    /// whether some races play no face with it.
    /// </summary>
    private async Task<(string Mod, string? Problem)> UseForExpressionAsync(FaceLibrarySave save, ExpressionUseTarget target, FaceCopySource copy, string race, string face,
        CancellationToken token)
    {
        var capture = save.Source.Capture;
        var timeline = ExpressionUse.GamePath(target.Key);
        if (!AnimationDependencies.SafeGamePath(timeline)) throw new InvalidDataException("That expression can't play a face.");
        if (!ushort.TryParse(race.AsSpan(1), out var modelId)) throw new InvalidDataException("Faces must be copied for a single race and face.");
        Status = $"Making {target.Name}'s mod";
        // The library commit turned Cancel off; this part runs long (every race's face) and a cancel leaves the library save as it is.
        CanCancel = true;
        // The game's own timeline, whatever mods change it: the new mod goes above them.
        var vanilla = await Task.Run(() => data.GetFile(timeline)?.Data, token) ?? throw new InvalidDataException("Could not read the game's expression file.");

        var id = Guid.NewGuid();
        // The face as the library save took it: its edit's build, or the file it was copied from.
        var pap = copy.Built?.Pap ?? (await resources.ReadAsync(capture.CollectionId, copy.GamePath, token)).Bytes;
        var entries = new AnimationPap(pap).Entries;
        var found = Enumerable.Range(0, entries.Length).Where(i => entries[i].Name == copy.Motion && entries[i].Type is 17 or 18 or 19).ToArray();
        if (found.Length != 1) throw new InvalidDataException($"{copy.Motion} is not in that file once.");
        var facePap = await BuildFacesAsync(modelId, [(pap, found[0], save.Name)], journals.DirectoryFor(id), token);

        var taken = (await InstantEditLibrariesAsync()).Select(l => l.Marker.Pack).Concat(FaceLibraries.Libraries.Select(l => l.Pack))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pack = ModFacePackMeta.NewPack(p => taken.Contains(p) || GamePackAnywhere(p), () => (uint)Random.Shared.NextInt64(1L << 32));
        var played = ExpressionUse.PlayedFace(vanilla);
        var tmb = ExpressionUse.Build(vanilla, save.Name, pack, save.Document.Face!.Frames);
        // Every other race and face gets the face too: the expression names the pack for all of them, and one without it plays no face.
        var (others, faceless) = await ExpressionFacesAsync(save, target, copy, (modelId, face), pack, played, journals.DirectoryFor(id), token);
        var files = ExpressionUse.Files(target.Key, pack, [(modelId, face), .. others.Select(other => other.Folder)]);
        var packPath = files[1];
        var packs = files.Skip(1).Zip([facePap, .. others.Select(other => other.Pack)]).ToList();

        var modsRoot = await animationMods.AnimationModRootAsync();
        var modName = PreviewModWriter.UniqueModName(ExpressionUse.ModName(target.Name, save.Name), name => Directory.Exists(Path.Combine(modsRoot, name)));
        // The expression's timeline as the collection gives it now, checked again at the commit; the mod carries the metadata that applies to it.
        var manifest = await resources.ManifestAsync(capture, [timeline], AnimationDestination.NewMod, token);
        var outputs = ImmutableDictionary<string, byte[]>.Empty.Add(manifest.Files.Keys.Single(), tmb);
        var request = new AnimationBakeRequest(id, capture, AnimationDestination.NewMod, modName, false, AnimationOperation.CopyFaces);
        var journal = await commits.PrepareAsync(request, manifest, outputs, token, facePacks: packs);
        recovery = recovery.Insert(0, journal);
        await commits.CommitAsync(journal, manifest, () => CheckActorAsync(capture, false), message =>
        {
            Status = message;
            if (message.StartsWith("Committing", StringComparison.Ordinal)) CanCancel = false;
        }, token);
        journal.State = "Completed";
        journal.Message = $"{target.Name} plays {save.Name} from {modName}.";
        journals.Save(journal);
        Status = journal.Message;
        // The face pack plays only while the mod's Expressions and lip sync group is on, which the commit doesn't check.
        var written = journal.Files.FirstOrDefault(file => file.FacePack && ModPaths.SameGamePath(file.GamePath, packPath));
        // Some races without a face matter less than the face not playing at all: one sentence, that one first.
        if (written != null && PathRules.SamePhysicalPath(await animationMods.ResolveAnimationPathAsync(capture.CollectionId, packPath), written.Target))
            return (modName, faceless);
        log.Warning($"{modName}'s face doesn't play in this collection: {packPath} resolves elsewhere.");
        return (modName, $"{modName}'s face doesn't play. Turn on its Expressions and lip sync in Penumbra.");
    }

    /// <summary>
    /// The face <paramref name="save"/> made for every player race and face folder the collection has (<see cref="ExpressionUse.Folders"/>) but
    /// the saving character's (<paramref name="own"/>), as packs <paramref name="pack"/>: each folder's own copy of the face the edit was made
    /// from (<paramref name="copy"/>), baked with the edit's layers when it was edited, else the face the expression's game timeline plays there
    /// (<paramref name="played"/>), under the save's name (<see cref="ExpressionUse.FolderAttempts"/>). A folder with neither gets no file; none
    /// fails the mod. One folder after another, each one's Havok work on the framework thread as the face builders do it. Logs what each got.
    /// With the packs, why some races play no face (<see cref="ExpressionUse.FacelessProblem"/>), or null.
    /// </summary>
    private async Task<(List<((ushort Race, string Face) Folder, byte[] Pack)> Packs, string? Problem)> ExpressionFacesAsync(FaceLibrarySave save, ExpressionUseTarget target, FaceCopySource copy,
        (ushort Race, string Face) own, string pack, (string Motion, string? Pack)? played, string workDirectory, CancellationToken token)
    {
        var collection = save.Source.Capture.CollectionId;
        var clock = Stopwatch.StartNew();
        // Which faces each race's players can pick, read off the game thread, and which of their folders the collection has.
        var players = await Task.Run(() => RaceInfo.PlayableCodes.ToDictionary(race => race, race => PlayerFaceFolders(race)), token);
        var candidates = RaceInfo.PlayableCodes.SelectMany(race => GameFaceFolders.Where(face => LipSyncRaces.PlayerFace(players[race], face))
            .Select(face => ExpressionUse.ResidentPath(race, face))).ToList();
        var fromMods = await resources.ModNamesAsync(collection, candidates);
        var given = candidates.Where((path, i) => fromMods[i] != null || resources.GameFileExists(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = ExpressionUse.Folders(own, RaceInfo.PlayableCodes, race => players[race], GameFaceFolders,
            (race, face) => given.Contains(ExpressionUse.ResidentPath(race, face)));

        var sourcePack = ExpressionUse.SourcePack(copy.GamePath);
        var edited = copy.Built != null;
        var frames = save.Document.Face!.Frames;
        var packs = new List<((ushort Race, string Face) Folder, byte[] Pack)>(folders.Length - 1);
        var (baked, copied, expression, none, lengths) = (new List<string>(), new List<string>(), new List<string>(), new List<string>(), new List<string>());
        for (var i = 1; i < folders.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var (race, face) = folders[i];
            var name = $"c{race:D4} {face}";
            Status = $"Making {target.Name}'s faces ({i} of {folders.Length - 1})";
            IReadOnlySet<string> resident;
            try { resident = await ResidentMotionsAsync(collection, ExpressionUse.ResidentPath(race, face), token); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.Debug(e, $"Use for: {name}'s resident faces couldn't be read.");
                resident = new HashSet<string>(StringComparer.Ordinal);
            }
            var key = new TimelineCatalogKey(race, face);
            var attempts = ExpressionUse.FolderAttempts(TimelineFace.FacePath(key, copy.Motion, sourcePack, resident), copy.Motion, edited,
                played is { } game ? TimelineFace.FacePath(key, game.Motion, game.Pack, resident) : null, played?.Motion);
            var made = false;
            foreach (var attempt in attempts)
            {
                try
                {
                    var (bytes, seconds) = await FolderFaceAsync(save, race, face, attempt, Path.Combine(workDirectory, $"c{race:D4}{face}"), token);
                    packs.Add(((race, face), bytes));
                    (attempt.Bake ? baked : attempt.Fallback ? expression : copied).Add(name);
                    if (TimelineDocument.MotionFrames(seconds) is { } length && length != frames)
                        lengths.Add($"{name} {length}");
                    made = true;
                    break;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.Debug(e, $"Use for: {name} couldn't take {attempt.Motion} from {attempt.Path}.");
                }
            }
            if (!made)
                none.Add(name);
        }
        static string List(List<string> names) => names.Count == 0 ? "0" : $"{names.Count} ({string.Join(", ", names)})";
        var unknown = RaceInfo.PlayableCodes.Where(race => players[race] == null).Select(race => $"c{race:D4}").ToList();
        log.Information($"Use for {target.Name} {save.Name}: {folders.Length} face folders in {clock.Elapsed.TotalSeconds:0.0} s; yours, baked {List(baked)}, " +
                        $"copied {List(copied)}, the expression's own face {List(expression)}, none {List(none)}; another length than {frames} frames: {List(lengths)}; " +
                        $"player faces unknown {List(unknown)}.");
        // A race whose player faces are unknown got no folder: the game's own face folders say whether it has any besides the saver's.
        var problem = ExpressionUse.FacelessProblem(none.Count, RaceInfo.PlayableCodes, race => players[race], race => GameFaceFolders.Any(face =>
            !(race == own.Race && string.Equals(face, own.Face, StringComparison.OrdinalIgnoreCase)) && resources.GameFileExists(ExpressionUse.ResidentPath(race, face))));
        return (packs, problem);
    }

    /// <summary>
    /// One face folder's pack for a Use for mod (<see cref="ExpressionFacesAsync"/>): <paramref name="attempt"/>'s face in that folder, baked with
    /// <paramref name="save"/>'s layers on the folder's own face skeleton (<see cref="BuildFaceAsync"/>) or as it is, alone under the save's name;
    /// with its length in seconds. Throws when the folder can't give it.
    /// </summary>
    private async Task<(byte[] Pack, float Seconds)> FolderFaceAsync(FaceLibrarySave save, ushort race, string face, ExpressionUse.FolderAttempt attempt,
        string workDirectory, CancellationToken token)
    {
        var capture = save.Source.Capture;
        byte[] pap;
        if (attempt.Bake)
        {
            // The folder's own face, read and matched to its face skeleton as Edit face opens one, baked as the library save baked the edit.
            var source = await LoadFaceAsync(capture, attempt.Path, attempt.Motion, token);
            var session = save.Document.Face!;
            if (source.Document?.Face is { } folder && folder.SourceFrames != session.SourceFrames)
                throw new InvalidDataException($"{attempt.Motion} is {folder.SourceFrames} frames long there, not {session.SourceFrames}.");
            var request = TimelineRequest(source, save.Document, AnimationDestination.Library, "");
            CheckBones(request, source);
            pap = (await BuildFaceAsync(request, source.MotionTarget, source.MotionTarget.Pap, save.Document, Path.Combine(workDirectory, "bake"), token)).Bytes;
        }
        else
            pap = (await resources.ReadAsync(capture.CollectionId, attempt.Path, token)).Bytes;
        // The PAPs are parsed off the game thread a bake or a read may have ended on, as the lip sync's folders are.
        var found = await Task.Run(() =>
        {
            var entries = new AnimationPap(pap).Entries;
            return Enumerable.Range(0, entries.Length).Where(i => entries[i].Name == attempt.Motion && entries[i].Type is 17 or 18 or 19).ToArray();
        }, token);
        if (found.Length != 1) throw new InvalidDataException($"{attempt.Motion} is not in that file once.");
        var built = await BuildFacesAsync(race, [(pap, found[0], save.Name)], workDirectory, token);
        var binding = new AnimationPap(built).Entries[0].Binding;
        var seconds = await framework.RunOnFrameworkThread(() => AnimationRuntime.InspectPapDurations(built).TryGetValue(binding, out var length) ? length : 0f);
        // The next folder starts off the game thread.
        return await Task.Run(() => (built, seconds), token);
    }
}
