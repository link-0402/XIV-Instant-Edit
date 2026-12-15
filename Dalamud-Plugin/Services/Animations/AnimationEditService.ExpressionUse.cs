using System.Collections.Immutable;
using System.Diagnostics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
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
    /// (<see cref="FolderFacesAsync"/>), so it plays without the library and on every character: an All races save's faces (<paramref name="made"/>)
    /// are taken as made. Made as a New mod save is, above the mods that change that expression, with its own undo. The mod's name once made,
    /// and why its face doesn't play when it doesn't, else whether some races play no face with it.
    /// </summary>
    private async Task<(string Mod, string? Problem)> UseForExpressionAsync(FaceLibrarySave save, ExpressionUseTarget target, FaceCopySource copy, string race, string face,
        CancellationToken token, FolderFaces? made = null)
    {
        var capture = save.Source.Capture;
        if (!ushort.TryParse(race.AsSpan(1), out var modelId)) throw new InvalidDataException("Faces must be copied for a single race and face.");
        Status = $"Making {target.Name}'s mod";
        // The library commit turned Cancel off; this part runs long (every race's face) and a cancel leaves the library save as it is.
        CanCancel = true;
        var (timeline, vanilla) = await ExpressionTimelineAsync(target, token);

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
        var faces = await FolderFacesAsync(save, $"Making {target.Name}'s faces", $"Use for {target.Name}", copy, pap, (modelId, face), played, true, made,
            journals.DirectoryFor(id), token);
        var (others, faceless) = (faces.Packs, faces.Problem);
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
    /// The faces <see cref="FolderFacesAsync"/> made: every face folder it looked at (the saving character's first), with its players' face
    /// folders by race; each other folder's pack (the face alone under the save's name), with its length in seconds and how it got it; the
    /// folders that got none; and why some races got no face (<see cref="ExpressionUse.FacelessProblem"/>), or null.
    /// </summary>
    private sealed record FolderFaces(ImmutableArray<(ushort Race, string Face)> Folders, IReadOnlyDictionary<ushort, IReadOnlySet<ushort>?> Players,
        List<((ushort Race, string Face) Folder, byte[] Pack, float Seconds, FolderMade Made)> Packs, List<string> None, string? Problem);

    /// <summary>How a face folder got the face (<see cref="ExpressionUse.FolderAttempt"/>).</summary>
    private enum FolderMade { Transferred, Baked, Copied, Expression }

    /// <summary>
    /// The face <paramref name="save"/> made for every player race and face folder the collection has (<see cref="ExpressionUse.Folders"/>) but
    /// the saving character's (<paramref name="own"/>), each as a pack holding it alone: a face not edited that only exists baked
    /// (<paramref name="saved"/>, its file's bytes) has its motion carried onto each folder's own game face (<see cref="MovedFaceAsync"/>; for a
    /// library entry without <paramref name="played"/>, the still expression face closest to it when the game lacks its own), after the folder's own copy when the mod or library that gives the saved face gives that one too; else each
    /// folder's own copy of the face the edit was made from (<paramref name="copy"/>), baked with the edit's layers when it was edited, else, with
    /// <paramref name="fallback"/> (Use for), the face the expression's game timeline plays there (<paramref name="played"/>), under the save's
    /// name (<see cref="ExpressionUse.FolderAttempts"/>). A library entry has no <paramref name="fallback"/>: a folder that can't get the saved face
    /// gets none. The folders <paramref name="made"/> holds a face for (an All races save's) take it as it is. A folder with none gets no file.
    /// One folder after another, each one's Havok work on the framework thread as the face builders do it; <paramref name="status"/> says how far.
    /// Logs what each got, as <paramref name="logName"/>.
    /// </summary>
    private async Task<FolderFaces> FolderFacesAsync(FaceLibrarySave save, string status, string logName, FaceCopySource copy, byte[] saved,
        (ushort Race, string Face) own, (string Motion, string? Pack)? played, bool fallback, FolderFaces? made, string workDirectory, CancellationToken token)
    {
        var collection = save.Source.Capture.CollectionId;
        var clock = Stopwatch.StartNew();
        var (folders, players, _, _, _) = made ?? await FaceFoldersAsync(collection, own, token);
        var taken = made?.Packs.ToDictionary(pack => pack.Folder) ?? new Dictionary<(ushort Race, string Face), ((ushort Race, string Face) Folder, byte[] Pack, float Seconds, FolderMade Made)>();

        var sourcePack = ExpressionUse.SourcePack(copy.GamePath);
        var edited = copy.Built != null;
        var frames = save.Document.Face!.Frames;
        // Each folder still to make: its resident faces and own copy of the face, as the collection gives them.
        var pending = Enumerable.Range(1, folders.Length - 1).Where(i => !taken.ContainsKey(folders[i])).ToList();
        var moved = edited || pending.Count == 0 ? null
            : await MovedFaceAsync(save.Source.Capture, copy, saved, own, played, fallback ? null : save.Name, Path.Combine(workDirectory, "transfer"), token);
        var packs = new List<((ushort Race, string Face) Folder, byte[] Pack, float Seconds, FolderMade Made)>(folders.Length - 1);
        var (none, lengths) = (new List<string>(), new List<string>());
        var residents = new IReadOnlySet<string>[folders.Length];
        var sourcePaths = new string?[folders.Length];
        foreach (var i in pending)
        {
            token.ThrowIfCancellationRequested();
            var (race, face) = folders[i];
            try { residents[i] = await ResidentMotionsAsync(collection, ExpressionUse.ResidentPath(race, face), token); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.Debug(e, $"{logName}: c{race:D4} {face}'s resident faces couldn't be read.");
                residents[i] = new HashSet<string>(StringComparer.Ordinal);
            }
            sourcePaths[i] = TimelineFace.FacePath(new TimelineCatalogKey(race, face), copy.Motion, sourcePack, residents[i]);
        }
        // Which of those copies the mod or library that gives the saved face gives too, read in one call: that one is the face made for its
        // folder and goes before a carried one. Another mod's version of the face, or the game's, is not the saved face. Without the fallback (a
        // library entry) a face not edited takes no other copy, so it is asked also with nothing to carry; there a face the game gives counts as
        // its own copy in each folder the game gives too.
        var fromSaved = new bool[folders.Length];
        var ownCopies = !fallback && !edited;
        if (moved != null || ownCopies && pending.Count > 0)
        {
            var asked = pending.Where(i => sourcePaths[i] != null).ToList();
            try
            {
                var gameFace = ownCopies && await resources.ReadGameAsync(copy.GamePath, token) is { } vanilla && vanilla.AsSpan().SequenceEqual(saved);
                var mods = await resources.ModNamesAsync(collection, [copy.GamePath, .. asked.Select(i => sourcePaths[i]!)]);
                for (var at = 0; at < asked.Count; at++)
                    fromSaved[asked[at]] = mods[0] != null ? string.Equals(mods[at + 1], mods[0], StringComparison.OrdinalIgnoreCase)
                        : gameFace && mods[at + 1] == null;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.Warning(e, $"{logName}: couldn't read which mods give {copy.Motion} in each face folder, so its motion isn't carried to other faces.");
                moved = null;
                Array.Clear(fromSaved);
            }
        }
        for (var i = 1; i < folders.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var (race, face) = folders[i];
            var name = $"c{race:D4} {face}";
            Status = $"{status} ({i} of {folders.Length - 1})";
            if (taken.TryGetValue(folders[i], out var ready))
            {
                packs.Add(ready);
                continue;
            }
            var resident = residents[i];
            var key = new TimelineCatalogKey(race, face);
            // The base face as the game has it there, which the saved face's motion is carried onto: never a mod's.
            (string Path, string Motion)? transfer = null;
            if (moved != null)
                try
                {
                    if (TimelineFace.FacePath(key, moved.Motion, moved.Pack, await GameResidentMotionsAsync(race, face, token)) is { } onto)
                        transfer = (onto, moved.Motion);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.Debug(e, $"{logName}: {name}'s game faces couldn't be read.");
                }
            var attempts = ExpressionUse.FolderAttempts(sourcePaths[i], copy.Motion, edited,
                played is { } game ? TimelineFace.FacePath(key, game.Motion, game.Pack, resident) : null, played?.Motion, transfer, fromSaved[i], fallback);
            var done = false;
            foreach (var attempt in attempts)
            {
                try
                {
                    var (bytes, seconds) = await FolderFaceAsync(save, race, face, attempt, moved, Path.Combine(workDirectory, $"c{race:D4}{face}"), token);
                    packs.Add(((race, face), bytes, seconds,
                        attempt.Transfer ? FolderMade.Transferred : attempt.Bake ? FolderMade.Baked : attempt.Fallback ? FolderMade.Expression : FolderMade.Copied));
                    done = true;
                    break;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.Debug(e, $"{logName}: {name} couldn't take {attempt.Motion} from {attempt.Path}.");
                }
            }
            if (!done)
                none.Add(name);
        }
        foreach (var (folder, _, seconds, _) in packs)
            if (TimelineDocument.MotionFrames(seconds) is { } length && length != frames)
                lengths.Add($"c{folder.Race:D4} {folder.Face} {length}");
        string List(FolderMade how) => Names(packs.Where(pack => pack.Made == how).Select(pack => $"c{pack.Folder.Race:D4} {pack.Folder.Face}").ToList());
        static string Names(List<string> names) => names.Count == 0 ? "0" : $"{names.Count} ({string.Join(", ", names)})";
        var unknown = RaceInfo.PlayableCodes.Where(race => players[race] == null).Select(race => $"c{race:D4}").ToList();
        log.Information($"{logName} {save.Name}: {folders.Length} face folders in {clock.Elapsed.TotalSeconds:0.0} s; yours, transferred {List(FolderMade.Transferred)}, " +
                        $"baked {List(FolderMade.Baked)}, copied {List(FolderMade.Copied)}, the expression's own face {List(FolderMade.Expression)}, none {Names(none)}; " +
                        $"another length than {frames} frames: {Names(lengths)}; player faces unknown {Names(unknown)}" +
                        (taken.Count == 0 ? "." : $"; {taken.Count} taken from the library save."));
        // A race whose player faces are unknown got no folder: the game's own face folders say whether it has any besides the saver's.
        var problem = ExpressionUse.FacelessProblem(none.Count, RaceInfo.PlayableCodes, race => players[race], race => GameFaceFolders.Any(face =>
            !(race == own.Race && string.Equals(face, own.Face, StringComparison.OrdinalIgnoreCase)) && resources.GameFileExists(ExpressionUse.ResidentPath(race, face))));
        return new FolderFaces(folders, players, packs, none, problem);
    }

    /// <summary>
    /// The face folders <see cref="FolderFacesAsync"/> makes the face for (<see cref="ExpressionUse.Folders"/>, the saving character's
    /// <paramref name="own"/> first), with each race's player face folders, as faces none is made for yet.
    /// </summary>
    private async Task<FolderFaces> FaceFoldersAsync(Guid collection, (ushort Race, string Face) own, CancellationToken token)
    {
        // Which faces each race's players can pick, read off the game thread, and which of their folders the collection has.
        var players = await Task.Run(() => RaceInfo.PlayableCodes.ToDictionary(race => race, race => PlayerFaceFolders(race)), token);
        var candidates = RaceInfo.PlayableCodes.SelectMany(race => GameFaceFolders.Where(face => LipSyncRaces.PlayerFace(players[race], face))
            .Select(face => ExpressionUse.ResidentPath(race, face))).ToList();
        var fromMods = await resources.ModNamesAsync(collection, candidates);
        var given = candidates.Where((path, i) => fromMods[i] != null || resources.GameFileExists(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = ExpressionUse.Folders(own, RaceInfo.PlayableCodes, race => players[race], GameFaceFolders,
            (race, face) => given.Contains(ExpressionUse.ResidentPath(race, face)));
        return new FolderFaces(folders, players, [], [], null);
    }

    /// <summary>
    /// <paramref name="target"/>'s expression timeline as a game path, and the game's own file there, whatever mods change it: a Use for mod
    /// goes above them.
    /// </summary>
    private async Task<(string GamePath, byte[] Vanilla)> ExpressionTimelineAsync(ExpressionUseTarget target, CancellationToken token)
    {
        var timeline = ExpressionUse.GamePath(target.Key);
        if (!AnimationDependencies.SafeGamePath(timeline)) throw new InvalidDataException("That expression can't play a face.");
        return (timeline, await Task.Run(() => data.GetFile(timeline)?.Data, token) ?? throw new InvalidDataException("Could not read the game's expression file."));
    }

    /// <summary>
    /// One face folder's pack for a Use for mod (<see cref="ExpressionFacesAsync"/>): <paramref name="attempt"/>'s face in that folder, baked with
    /// <paramref name="save"/>'s layers on the folder's own face skeleton (<see cref="BuildFaceAsync"/>), with <paramref name="moved"/>'s motion
    /// carried onto it (<see cref="FaceTransfer"/>) or as it is, alone under the save's name; with its length in seconds. Throws when the folder
    /// can't give it.
    /// </summary>
    private async Task<(byte[] Pack, float Seconds)> FolderFaceAsync(FaceLibrarySave save, ushort race, string face, ExpressionUse.FolderAttempt attempt,
        MovedFace? moved, string workDirectory, CancellationToken token)
    {
        var capture = save.Source.Capture;
        byte[] pap;
        if (attempt.Transfer)
        {
            // The folder's face as the game has it, decoded on its face skeleton, takes the saved face's motion and is built back into the game's file.
            if (moved is not { } carried) throw new InvalidOperationException("There is no motion to carry over.");
            var game = await resources.ReadGameAsync(attempt.Path, token) ?? throw new FileNotFoundException($"The game has no {attempt.Path}.");
            Directory.CreateDirectory(workDirectory);
            var (clip, skeleton, still) = await DecodeFaceFileAsync(capture, attempt.Path, attempt.Motion, game, workDirectory, token);
            var motion = await Task.Run(() => FaceTransfer.Transfer(carried.Face, carried.Base, still, message => log.Debug($"Use for: c{race:D4} {face}: {message}")), token)
                ?? throw new InvalidDataException($"{attempt.Motion} there can't take the saved face's motion.");
            var replaced = (await baker.ReplaceAsync(game, skeleton, clip, capture, motion, workDirectory, _ => { }, token)).Bytes;
            // The face's own timeline lasts as long as its motion now: one still at a pose's length holds the first frame in game. Off the game
            // thread the build may have ended on.
            var frames = save.Document.Face!.Frames;
            pap = await Task.Run(() =>
            {
                var file = new AnimationPap(replaced);
                var entry = file.EntryIndex(attempt.Motion, clip.BindingIndex);
                return file.WithTimeline(entry, FaceTimeline(file.TimelineBytes(entry), TimelineDocument.MotionFrames(still.Duration) ?? 1, frames));
            }, token);
        }
        else if (attempt.Bake)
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

    /// <summary>
    /// A face not edited carried to other face folders (<see cref="MovedFaceAsync"/>): <paramref name="Face"/> made from <paramref name="Base"/>,
    /// both on the saver's face skeleton; <paramref name="Base"/> is face <paramref name="Motion"/> as the game has it, from the pack
    /// <paramref name="Pack"/> unless resident, and each other folder's game copy of it takes the motion.
    /// </summary>
    private sealed record MovedFace(MotionClip Face, MotionClip Base, string Motion, string? Pack);

    /// <summary>
    /// For Use for or an All races library save of a face not edited (<paramref name="copy"/>, its file's bytes <paramref name="saved"/>): its motion and the face it was made
    /// from in the saver's folder <paramref name="own"/> as the game has it, both decoded on that folder's face skeleton, to carry onto the other
    /// folders' own (<see cref="FaceTransfer"/>). That face is the game's copy of the saved face's own motion when the game has one, else the one
    /// the expression plays (<paramref name="played"/>, none without Use for), else, for an All races save (<paramref name="closestFor"/>, its
    /// name) without Use for, the game's still expression face there closest to the saved face (<see cref="ClosestStillAsync"/>). Null when there
    /// is nothing to carry (the face is the game's own file, or the same as that face), when that face moves, or when either can't be read: the
    /// folders then get the face as before. Ends off the game thread.
    /// </summary>
    private async Task<MovedFace?> MovedFaceAsync(AnimationCapture capture, FaceCopySource copy, byte[] saved,
        (ushort Race, string Face) own, (string Motion, string? Pack)? played, string? closestFor, string workDirectory, CancellationToken token)
    {
        try
        {
            // A first quick test: the game's own file has its own copy in every folder.
            if (await resources.ReadGameAsync(copy.GamePath, token) is { } vanilla && vanilla.AsSpan().SequenceEqual(saved))
                return null;
            var key = new TimelineCatalogKey(own.Race, own.Face);
            var resident = await GameResidentMotionsAsync(own.Race, own.Face, token);
            (string Motion, string? Pack) basis = (copy.Motion, ExpressionUse.SourcePack(copy.GamePath));
            var (basePath, baseFile) = await GameFaceAsync(key, basis, resident, token);
            if (baseFile == null && played is { } plays)
            {
                basis = plays;
                (basePath, baseFile) = await GameFaceAsync(key, basis, resident, token);
            }
            MotionClip? face = null, still = null;
            var of = 0;
            if (baseFile == null && played == null && closestFor != null)
            {
                Directory.CreateDirectory(workDirectory);
                face = (await DecodeFaceFileAsync(capture, copy.GamePath, copy.Motion, saved, workDirectory, token)).Motion;
                if (await ClosestStillAsync(capture, closestFor, face, key, resident, workDirectory, token) is { } closest)
                    (basis, basePath, baseFile, still, of) = (closest.Face, closest.Path, closest.Bytes, closest.Clip, closest.Of);
            }
            if (basePath == null || baseFile == null)
            {
                log.Debug($"Use for: the game has neither {copy.Motion} nor {played?.Motion ?? "an expression's face"} in c{own.Race:D4} {own.Face}; nothing is carried to other faces.");
                return null;
            }
            Directory.CreateDirectory(workDirectory);
            face ??= (await DecodeFaceFileAsync(capture, copy.GamePath, copy.Motion, saved, workDirectory, token)).Motion;
            still ??= (await DecodeFaceFileAsync(capture, basePath, basis.Motion, baseFile, workDirectory, token)).Motion;
            if (face.Skeleton.Fingerprint != still.Skeleton.Fingerprint)
            {
                log.Debug($"Use for: {copy.Motion} and the game's {basis.Motion} matched different face skeletons; nothing is carried to other faces.");
                return null;
            }
            var (isStill, differs) = await Task.Run(() => (FaceTransfer.Still(still), FaceTransfer.Differs(face, still)), token);
            if (isStill && differs)
            {
                if (of > 0)
                    log.Information($"All races {closestFor}: carried from {basis.Motion} (closest of {of}).");
                return new MovedFace(face, still, basis.Motion, basis.Pack);
            }
            log.Debug(isStill ? $"Use for: {copy.Motion} is the game's {basis.Motion}; nothing to carry to other faces."
                : $"Use for: the game's {basis.Motion} moves; {copy.Motion} isn't carried to other faces.");
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Debug(e, $"Use for: {copy.Motion}'s motion couldn't be read to carry it to other faces.");
            return null;
        }
    }

    /// <summary>
    /// The face an All races save <paramref name="name"/> of <paramref name="face"/> (decoded on folder <paramref name="key"/>'s face skeleton) was
    /// most likely made from when the game lacks its own motion: of the faces the game's standalone expressions play, each the game's file in
    /// that folder (resident when <paramref name="resident"/> has it, else its pack), the still one closest to it (<see cref="FaceTransfer.Closest"/>),
    /// with its file, decoded clip and how many counted. Candidates are read and decoded for this save only, each file once; one that can't be
    /// is left out. Null when none counts.
    /// </summary>
    private async Task<((string Motion, string? Pack) Face, string Path, byte[] Bytes, MotionClip Clip, int Of)?> ClosestStillAsync(AnimationCapture capture,
        string name, MotionClip face, TimelineCatalogKey key, IReadOnlySet<string> resident, string workDirectory, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        // The faces the expressions play, each once, in the expressions' order (by name), off the game thread.
        var played = await Task.Run(() =>
        {
            var faces = new List<(string Motion, string? Pack)>();
            foreach (var (expression, _) in ExpressionFaces.Standalone(AnimationLibrary.Read(data)))
            {
                token.ThrowIfCancellationRequested();
                if (!AnimationDependencies.SafeGamePath(ExpressionUse.GamePath(expression)))
                    continue;
                try
                {
                    if (data.GetFile(ExpressionUse.GamePath(expression))?.Data is { } timeline && ExpressionUse.PlayedFace(timeline) is { } still && !faces.Contains(still))
                        faces.Add(still);
                }
                catch (Exception e)
                {
                    log.Debug(e, $"All races {name}: {expression}'s timeline couldn't be read.");
                }
            }
            return faces;
        }, token);
        var files = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<((string Motion, string? Pack) Face, string Path, byte[] Bytes, MotionClip Clip)>();
        foreach (var still in played)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (TimelineFace.FacePath(key, still.Motion, still.Pack, resident) is not { } path)
                    continue;
                if (!files.TryGetValue(path, out var bytes))
                    files[path] = bytes = await resources.ReadGameAsync(path, token);
                // Parsed off the game thread the last decode may have ended on.
                if (bytes == null || await Task.Run(() => FaceEntryProblem(new AnimationPap(bytes), still.Motion), token) != null)
                    continue;
                candidates.Add((still, path, bytes, (await DecodeFaceFileAsync(capture, path, still.Motion, bytes, workDirectory, token)).Motion));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.Debug(e, $"All races {name}: the game's {still.Motion} couldn't be read as a base.");
            }
        }
        var scores = new List<(int At, float Score)>();
        var pick = await Task.Run(() => FaceTransfer.Closest(face, candidates.Select(c => c.Clip).ToList(), (at, score) => scores.Add((at, score))), token);
        log.Debug($"All races {name}: {candidates.Count} of {played.Count} expression faces read in {clock.Elapsed.TotalSeconds:0.0} s; closest " +
                  string.Join(", ", scores.OrderBy(s => s.Score).Take(5).Select(s => $"{candidates[s.At].Face.Motion} {s.Score:0.###}")) + ".");
        return pick < 0 ? null : (candidates[pick].Face, candidates[pick].Path, candidates[pick].Bytes, candidates[pick].Clip, scores.Count);
    }

    /// <summary>
    /// Face <paramref name="motion"/> in <paramref name="bytes"/>, the PAP at <paramref name="gamePath"/>, decoded on its folder's face skeleton as
    /// <paramref name="capture"/>'s collection gives it, with its clip and that skeleton's bytes. The bytes may be the game's, not the collection's.
    /// </summary>
    private async Task<(AnimationClip Clip, byte[] Skeleton, MotionClip Motion)> DecodeFaceFileAsync(AnimationCapture capture, string gamePath, string motion,
        byte[] bytes, string workDirectory, CancellationToken token)
    {
        var pap = new AnimationPap(bytes);
        if (FaceEntryProblem(pap, motion) is { } problem)
            throw new InvalidDataException(problem);
        var binding = pap.Entries.Single(e => e.Name == motion && e.Type == FaceEntryType).Binding;
        var (fingerprint, seconds) = await framework.RunOnFrameworkThread(() =>
            (AnimationRuntime.InspectPap(bytes).GetValueOrDefault(binding, string.Empty),
             AnimationRuntime.InspectPapDurations(bytes).TryGetValue(binding, out var found) ? found : 0f));
        var clip = FaceClip(gamePath, motion, pap, seconds, fingerprint);
        clip = clip with { Resolution = await skeletons.ResolveAsync(capture.CollectionId, clip, bytes, capture.LoadedResourcePaths, null, null, token) };
        if (clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            throw new InvalidDataException(clip.Resolution?.Reason ?? $"The face skeleton of {gamePath} could not be matched.");
        var skeleton = (await resources.ReadSkeletonAsync(capture.CollectionId, selected.Source, token)).Bytes;
        var decoded = await baker.DecodeAsync(bytes, skeleton, clip, capture, workDirectory, _ => { }, token, () => { });
        return (clip, skeleton, decoded);
    }

    /// <summary>
    /// The game's own file holding face <paramref name="face"/> in folder <paramref name="key"/> (its resident face.pap when <paramref name="resident"/>,
    /// the game's resident motions there, has it, else its pack), with its bytes; null bytes when the game has none or the file lacks that face.
    /// </summary>
    private async Task<(string? Path, byte[]? Bytes)> GameFaceAsync(TimelineCatalogKey key, (string Motion, string? Pack) face, IReadOnlySet<string> resident,
        CancellationToken token)
    {
        if (TimelineFace.FacePath(key, face.Motion, face.Pack, resident) is not { } path)
            return (null, null);
        var bytes = await resources.ReadGameAsync(path, token);
        return bytes != null && FaceEntryProblem(new AnimationPap(bytes), face.Motion) == null ? (path, bytes) : (path, null);
    }

    /// <summary>The motions a face folder's resident face.pap holds as the game has it, whatever mods change it; none when the game has none.</summary>
    private async Task<IReadOnlySet<string>> GameResidentMotionsAsync(ushort race, string face, CancellationToken token) =>
        await resources.ReadGameAsync(ExpressionUse.ResidentPath(race, face), token) is { } bytes
            ? new AnimationPap(bytes).Entries.Select(e => e.Name).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
}
