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
    /// own for <paramref name="race"/>'s face folder <paramref name="face"/>, so it plays without the library; with All races
    /// (<see cref="FaceLibrarySave.AllRaces"/>) also for every other player race and face folder the collection has (<see cref="FolderFacesAsync"/>),
    /// so it plays on every character: the library save's faces (<paramref name="made"/>) are taken as made. Made as a New mod save is, above the
    /// mods that change that expression, with its own undo. The mod's name once made, and why its face doesn't play when it doesn't, else whether
    /// some races play no face with it.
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
        // The expression names the pack for every race and face, and one without it plays no face. All races: every other race and face gets
        // the face too. Off, every other folder gets the face the expression plays there as it is, so it keeps a face.
        var others = new List<((ushort Race, string Face) Folder, byte[] Pack)>();
        var work = journals.DirectoryFor(id);
        var faces = await FolderFacesAsync(save.Source.Capture, save.Document, save.Name, $"Making {target.Name}'s faces", $"Use for {target.Name}", copy,
            pap, (modelId, face), played, true, save.AllRaces ? made : null, work, token, expressionOnly: !save.AllRaces);
        foreach (var other in faces.Faces)
        {
            Status = $"Making {target.Name}'s faces ({others.Count + 1} of {faces.Faces.Count})";
            others.Add((other.Folder, await FolderPackAsync(faces, other, save.Name, work, token)));
        }
        var faceless = faces.Problem;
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
    /// folders by race; each other folder's face (<see cref="FolderFace"/>); the folders that got none; and why some races got no face
    /// (<see cref="ExpressionUse.FacelessProblem"/>), or null.
    /// </summary>
    private sealed record FolderFaces(ImmutableArray<(ushort Race, string Face)> Folders, IReadOnlyDictionary<ushort, IReadOnlySet<ushort>?> Players,
        List<FolderFace> Faces, List<string> None, string? Problem)
    {
        /// <summary>Each face's pack once built (<see cref="FolderPackAsync"/>), by folder and name: Use for takes a library save's as built.</summary>
        public Dictionary<((ushort Race, string Face) Folder, string Name), byte[]> Packs { get; } = [];
    }

    /// <summary>
    /// The face made for one other face folder: the file it is in (<paramref name="Pap"/>, at entry <paramref name="Entry"/>), how long it is in
    /// seconds and how it was made; <paramref name="Whole"/> when that file is the folder's own face file at the saved face's path, its entry
    /// replaced and every other one kept (<see cref="ExpressionUse.WholeFile"/>).
    /// </summary>
    private sealed record FolderFace((ushort Race, string Face) Folder, byte[] Pap, int Entry, float Seconds, FolderMade Made, bool Whole);

    /// <summary>How a face folder got the face (<see cref="ExpressionUse.FolderAttempt"/>).</summary>
    private enum FolderMade { Transferred, Baked, Copied, Expression }

    /// <summary>
    /// The face a face save (<paramref name="document"/>'s, named <paramref name="name"/>) made for every player race and face folder the collection
    /// has (<see cref="ExpressionUse.Folders"/>) but the saving character's (<paramref name="own"/>), one folder after another
    /// (<see cref="ExpressionUse.FolderAttempts"/>): an edit made on the game's own file (<see cref="FaceCopyBuilt.Loaded"/>) is baked with its
    /// layers on each folder's game copy, else, and when that fails, the face as the save writes it (<paramref name="saved"/>, its file's bytes) has
    /// its motion carried onto each folder's own game face (<see cref="MovedFaceAsync"/>; without <paramref name="played"/>, the still expression
    /// face closest to it when the game lacks its own). A face not edited takes a folder's own copy first when the mod or library that gives the
    /// saved face gives that one too. With <paramref name="fallback"/> (Use for) a folder may take the face the expression's game timeline plays
    /// there (<paramref name="played"/>); without (a library entry, a mod save) a folder that can't get the saved face gets none. The folders
    /// <paramref name="made"/> holds a face for (an All races library save's) take it as it is. Each one's Havok work on the framework thread as
    /// the face builders do it; <paramref name="status"/> says how far. Logs what each got, as <paramref name="logName"/>. With
    /// <paramref name="expressionOnly"/> (Use for without All races) each folder takes the expression's own face as it is, nothing else.
    /// </summary>
    private async Task<FolderFaces> FolderFacesAsync(AnimationCapture capture, TimelineDocument document, string name, string status, string logName,
        FaceCopySource copy, byte[] saved, (ushort Race, string Face) own, (string Motion, string? Pack)? played, bool fallback, FolderFaces? made,
        string workDirectory, CancellationToken token, bool expressionOnly = false)
    {
        var collection = capture.CollectionId;
        var clock = Stopwatch.StartNew();
        var (folders, players, _, _, _) = made ?? await FaceFoldersAsync(collection, own, token);
        var taken = made?.Faces.ToDictionary(face => face.Folder) ?? new Dictionary<(ushort Race, string Face), FolderFace>();

        var sourcePack = ExpressionUse.SourcePack(copy.GamePath);
        var edited = copy.Built != null && !expressionOnly;
        var frames = document.Face!.Frames;
        // Each folder still to make: its resident faces and own copy of the face, as the collection gives them.
        var pending = Enumerable.Range(1, folders.Length - 1).Where(i => !taken.ContainsKey(folders[i])).ToList();
        // Layers on the game's own face: each folder's game copy takes them, never the collection's, which may hold them already.
        var fromGame = false;
        if (edited && pending.Count > 0 && copy.Built!.Loaded is { } loaded)
            try { fromGame = await resources.ReadGameAsync(copy.GamePath, token) is { } game && game.AsSpan().SequenceEqual(loaded); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.Debug(e, $"{logName}: the game's {copy.GamePath} couldn't be read, so the edit is carried to other faces.");
            }
        var moved = pending.Count == 0 || expressionOnly ? null
            : await MovedFaceAsync(capture, copy, saved, own, played, fallback ? null : name, Path.Combine(workDirectory, "transfer"), token);
        var faces = new List<FolderFace>(folders.Length - 1);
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
        // library entry, a mod save) a face not edited takes no other copy, so it is asked also with nothing to carry; there a face the game gives
        // counts as its own copy in each folder the game gives too. An edited face never takes a folder's copy as it is.
        var fromSaved = new bool[folders.Length];
        if (!expressionOnly && !edited && (moved != null || !fallback && pending.Count > 0))
        {
            var asked = pending.Where(i => sourcePaths[i] != null).ToList();
            try
            {
                var gameFace = !fallback && await resources.ReadGameAsync(copy.GamePath, token) is { } vanilla && vanilla.AsSpan().SequenceEqual(saved);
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
            var folderName = $"c{race:D4} {face}";
            Status = $"{status} ({i} of {folders.Length - 1})";
            if (taken.TryGetValue(folders[i], out var ready))
            {
                faces.Add(ready);
                continue;
            }
            var resident = residents[i];
            var key = new TimelineCatalogKey(race, face);
            // The faces as the game has them there, which the edit is baked on or the saved face's motion carried onto: never a mod's.
            IReadOnlySet<string>? gameResident = null;
            if (moved != null || fromGame)
                try { gameResident = await GameResidentMotionsAsync(race, face, token); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.Debug(e, $"{logName}: {folderName}'s game faces couldn't be read.");
                }
            (string Path, string Motion)? transfer = moved != null && gameResident != null &&
                TimelineFace.FacePath(key, moved.Motion, moved.Pack, gameResident) is { } onto ? (onto, moved.Motion) : null;
            var gameBake = fromGame && gameResident != null ? TimelineFace.FacePath(key, copy.Motion, sourcePack, gameResident) : null;
            var attempts = ExpressionUse.FolderAttempts(expressionOnly ? null : sourcePaths[i], copy.Motion, edited,
                played is { } game ? TimelineFace.FacePath(key, game.Motion, game.Pack, resident) : null, played?.Motion, transfer, fromSaved[i], fallback,
                gameBake);
            var folderPath = ExpressionUse.FolderPath(copy.GamePath, race, face);
            var work = Path.Combine(workDirectory, $"c{race:D4}{face}");
            var done = false;
            foreach (var attempt in attempts)
            {
                try
                {
                    var (pap, entry, seconds) = await FolderFaceAsync(capture, document, race, face, attempt, moved, work, token);
                    faces.Add(new FolderFace((race, face), pap, entry, seconds,
                        attempt.Transfer ? FolderMade.Transferred : attempt.Bake ? FolderMade.Baked : attempt.Fallback ? FolderMade.Expression : FolderMade.Copied,
                        ExpressionUse.WholeFile(attempt, folderPath, copy.Motion)));
                    done = true;
                    break;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.Debug(e, $"{logName}: {folderName} couldn't take {attempt.Motion} from {attempt.Path}.");
                }
            }
            try { if (Directory.Exists(work)) Directory.Delete(work, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Debug(e, $"{logName}: could not remove {folderName}'s work folder."); }
            if (!done)
                none.Add(folderName);
        }
        foreach (var face in faces)
            if (TimelineDocument.MotionFrames(face.Seconds) is { } length && length != frames)
                lengths.Add($"c{face.Folder.Race:D4} {face.Folder.Face} {length}");
        string List(FolderMade how) => Names(faces.Where(face => face.Made == how).Select(face => $"c{face.Folder.Race:D4} {face.Folder.Face}").ToList());
        static string Names(List<string> names) => names.Count == 0 ? "0" : $"{names.Count} ({string.Join(", ", names)})";
        var unknown = RaceInfo.PlayableCodes.Where(race => players[race] == null).Select(race => $"c{race:D4}").ToList();
        log.Information($"{logName} {name}: {folders.Length} face folders in {clock.Elapsed.TotalSeconds:0.0} s; yours, transferred {List(FolderMade.Transferred)}, " +
                        $"baked {List(FolderMade.Baked)}{(fromGame ? " (on the game's copies)" : "")}, copied {List(FolderMade.Copied)}, " +
                        $"the expression's own face {List(FolderMade.Expression)}, none {Names(none)}; " +
                        $"another length than {frames} frames: {Names(lengths)}; player faces unknown {Names(unknown)}" +
                        (taken.Count == 0 ? "." : $"; {taken.Count} taken from the library save."));
        // A race whose player faces are unknown got no folder: the game's own face folders say whether it has any besides the saver's.
        var problem = ExpressionUse.FacelessProblem(none.Count, RaceInfo.PlayableCodes, race => players[race], race => GameFaceFolders.Any(face =>
            !(race == own.Race && string.Equals(face, own.Face, StringComparison.OrdinalIgnoreCase)) && resources.GameFileExists(ExpressionUse.ResidentPath(race, face))));
        var result = new FolderFaces(folders, players, faces, none, problem);
        // The packs a library save built already, which Use for takes as they are.
        foreach (var (at, pack) in made?.Packs ?? [])
            result.Packs[at] = pack;
        return result;
    }

    /// <summary>
    /// The pack holding <paramref name="made"/>'s face alone under <paramref name="name"/> (a library entry, a Use for mod's pack), built once per
    /// folder and name and kept in <paramref name="faces"/>. Ends off the game thread.
    /// </summary>
    private async Task<byte[]> FolderPackAsync(FolderFaces faces, FolderFace made, string name, string workDirectory, CancellationToken token)
    {
        if (faces.Packs.TryGetValue((made.Folder, name), out var pack))
            return pack;
        var (race, face) = made.Folder;
        pack = await BuildFacesAsync(race, [(made.Pap, made.Entry, name)], Path.Combine(workDirectory, $"c{race:D4}{face}", "pack"), token);
        faces.Packs[(made.Folder, name)] = pack;
        // The next folder starts off the game thread.
        return await Task.Run(() => pack, token);
    }

    /// <summary>
    /// What a face save into a mod for every race writes besides its own folder's face (<see cref="FaceRaceCopiesAsync"/>): files written over the
    /// edited option's own (<paramref name="Outputs"/>, each with its option's file in <paramref name="Owners"/> and its current file and bytes in
    /// <paramref name="Read"/>), files added beside the edited file (<paramref name="Added"/>), how many other face folders got the face, and why
    /// some races play none with it, or null.
    /// </summary>
    private sealed record FaceRaceCopies(ImmutableDictionary<string, byte[]> Outputs, ImmutableDictionary<string, byte[]> Added,
        ImmutableDictionary<string, (string GamePath, string File)> Owners, ImmutableArray<(AnimationResource Resource, byte[] Bytes)> Read, int Others,
        string? Problem)
    {
        public static readonly FaceRaceCopies None = new(ImmutableDictionary<string, byte[]>.Empty, ImmutableDictionary<string, byte[]>.Empty,
            ImmutableDictionary<string, (string, string)>.Empty, [], 0, null);

        /// <summary>Every game path these files go to.</summary>
        public IEnumerable<string> Paths => Outputs.Keys.Concat(Added.Keys);
    }

    /// <summary>
    /// A face session's save into a mod (New mod, New option, In place) with All races: the face of <paramref name="source"/> as this save writes
    /// it (<paramref name="final"/>, <paramref name="edited"/> or not; <paramref name="loaded"/> is the file its edit was baked on) made for every
    /// other player race and face folder (<see cref="FolderFacesAsync"/>, never the expression's own face), each at the saved face's path in that
    /// folder (<see cref="ExpressionUse.FolderPath"/>): the file the collection gives there with the face put in, every other face kept, when it was
    /// made at that path, else the face alone under its motion's name where nothing has a file (<see cref="ExpressionUse.FolderFileBase"/>). Where each goes is <see cref="ExpressionUse.FolderRoute"/>'s, the face's own option judged as a race
    /// copy's is. A face not edited that is the game's own file needs nothing: every folder has it already. Nothing is written. The save goes on
    /// on the thread it was on.
    /// </summary>
    private async Task<FaceRaceCopies> FaceRaceCopiesAsync(AnimationTimelineSource source, TimelineDocument document, AnimationDestination destination,
        byte[] final, byte[] loaded, bool edited, string workDirectory, CancellationToken token)
    {
        var onFramework = framework.IsInFrameworkUpdateThread;
        var copies = await FaceRaceCopiesCoreAsync(source, document, destination, final, loaded, edited, workDirectory, token);
        if (onFramework)
            await framework.RunOnFrameworkThread(() => { });
        return copies;
    }

    private async Task<FaceRaceCopies> FaceRaceCopiesCoreAsync(AnimationTimelineSource source, TimelineDocument document, AnimationDestination destination,
        byte[] final, byte[] loaded, bool edited, string workDirectory, CancellationToken token)
    {
        var capture = source.Capture;
        var face = source.MotionTarget;
        var gamePath = face.Resource.GamePath;
        var motion = face.Clip.Name;
        var parts = gamePath.Replace('\\', '/').ToLowerInvariant().Split('/');
        if (parts.Length < 6 || parts[0] != "chara" || parts[1] != "human" || parts[3] != "animation" || !parts[4].StartsWith('f') ||
            !ushort.TryParse(parts[2].AsSpan(1), out var ownRace))
            throw new InvalidDataException("This face is not in a face folder.");
        if (!edited && await resources.ReadGameAsync(gamePath, token) is { } vanilla && vanilla.AsSpan().SequenceEqual(final))
        {
            log.Information($"All races {motion}: the face is the game's own file, which every face folder has already.");
            return FaceRaceCopies.None;
        }
        var copy = new FaceCopySource(gamePath, motion, motion, edited ? new FaceCopyBuilt(final, face.Resource, loaded) : null);
        var faces = await FolderFacesAsync(capture, document, motion, "Saving the face for every race", "All races", copy, final, (ownRace, parts[4]), null,
            false, null, workDirectory, token);
        var outputs = ImmutableDictionary<string, byte[]>.Empty;
        var added = ImmutableDictionary<string, byte[]>.Empty;
        var owners = ImmutableDictionary<string, (string GamePath, string File)>.Empty;
        var read = ImmutableArray.CreateBuilder<(AnimationResource Resource, byte[] Bytes)>();
        var (whole, already, skipped) = (0, 0, new List<string>());
        var step = 0;
        foreach (var made in faces.Faces)
        {
            token.ThrowIfCancellationRequested();
            var (race, folder) = made.Folder;
            Status = $"Saving the face for every race ({++step} of {faces.Faces.Count})";
            if (ExpressionUse.FolderPath(gamePath, race, folder) is not { } path || !AnimationDependencies.SafeGamePath(path))
            {
                skipped.Add($"c{race:D4} {folder}");
                continue;
            }
            // The file the collection gives there now, whatever gives it: the face goes into it, so every other face it holds stays.
            AnimationResource? given = null;
            byte[]? givenBytes = null;
            try { (given, givenBytes) = await resources.ReadAsync(capture.CollectionId, path, token); }
            catch (FileNotFoundException) { }
            bool? collectionIsGame = givenBytes == null ? null
                : !made.Whole || made.Made == FolderMade.Copied || await resources.ReadGameAsync(path, token) is { } gameFile && gameFile.AsSpan().SequenceEqual(givenBytes);
            byte[] bytes;
            switch (ExpressionUse.FolderFileBase(made.Whole, made.Made == FolderMade.Copied, collectionIsGame, resources.GameFileExists(path)))
            {
                case ExpressionUse.FolderBase.AsMade:
                    bytes = made.Pap;
                    break;
                case ExpressionUse.FolderBase.IntoCollection:
                    try { bytes = await IntoFolderFileAsync(capture, path, motion, givenBytes!, made, Path.Combine(workDirectory, $"c{race:D4}{folder}", "into"), token); }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        log.Debug(e, $"All races {motion}: c{race:D4} {folder}'s file at {path} couldn't take the face.");
                        skipped.Add($"c{race:D4} {folder}");
                        continue;
                    }
                    break;
                case ExpressionUse.FolderBase.Alone:
                    // The face alone, as a pack holds it, under its own name, where nothing has a file.
                    bytes = await BuildFacesAsync(race, [(made.Pap, made.Entry, motion)], Path.Combine(workDirectory, $"c{race:D4}{folder}", "alone"), token);
                    break;
                default:
                    skipped.Add($"c{race:D4} {folder}");
                    continue;
            }
            if (made.Whole)
                whole++;
            var route = ExpressionUse.FolderRouting.Added;
            if (destination == AnimationDestination.InPlace)
            {
                var option = OptionMappedFiles(face.Resource, path);
                var gives = given is { ModDirectory: { } mod, RelativePath: { } relative } && mod == face.Resource.ModDirectory &&
                            option.Contains(relative.Replace('\\', '/').TrimStart('/'), StringComparer.OrdinalIgnoreCase);
                route = ExpressionUse.FolderRoute(destination, option.Count > 0, gives);
                // One the same as the option's own needs no write: that folder has the face.
                if (route == ExpressionUse.FolderRouting.Output && bytes.AsSpan().SequenceEqual(givenBytes))
                {
                    already++;
                    continue;
                }
            }
            switch (route)
            {
                case ExpressionUse.FolderRouting.Output:
                    outputs = outputs.SetItem(path, bytes);
                    owners = owners.SetItem(path, (face.Resource.GamePath, face.Resource.RelativePath!));
                    read.Add((given!, givenBytes!));
                    break;
                case ExpressionUse.FolderRouting.Added:
                    added = added.SetItem(path, bytes);
                    break;
                default:
                    // The face's option maps the path there, but another mod plays it.
                    skipped.Add($"c{race:D4} {folder}");
                    break;
            }
        }
        log.Information($"All races {motion} into a mod: {outputs.Count} written over the option's own, {added.Count} added, {already} the same already, {whole} whole files; " +
                        $"left out {(skipped.Count == 0 ? "0" : $"{skipped.Count} ({string.Join(", ", skipped)})")}.");
        return new FaceRaceCopies(outputs, added, owners, read.ToImmutable(), outputs.Count + added.Count + already,
            faces.Problem ?? (skipped.Count > 0 ? ExpressionUse.FacelessText : null));
    }

    /// <summary>
    /// <paramref name="into"/>, the file the collection gives at <paramref name="path"/>, with face <paramref name="motion"/> replaced by
    /// <paramref name="made"/>'s (made on the game's file there) and every other entry kept: both decoded on the folder's face skeleton, the motion
    /// rebuilt into that file and its timeline taken as made. Throws when that file lacks the motion or the two don't match one face skeleton.
    /// Ends off the game thread.
    /// </summary>
    private async Task<byte[]> IntoFolderFileAsync(AnimationCapture capture, string path, string motion, byte[] into, FolderFace made, string workDirectory,
        CancellationToken token)
    {
        Directory.CreateDirectory(workDirectory);
        var face = (await DecodeFaceFileAsync(capture, path, motion, made.Pap, workDirectory, token)).Motion;
        var (clip, skeleton, current) = await DecodeFaceFileAsync(capture, path, motion, into, workDirectory, token);
        if (face.Skeleton.Fingerprint != current.Skeleton.Fingerprint)
            throw new InvalidDataException($"{path} plays {motion} on another face skeleton.");
        var replaced = (await baker.ReplaceAsync(into, skeleton, clip, capture, face, workDirectory, _ => { }, token)).Bytes;
        // Off the game thread the build may have ended on.
        return await Task.Run(() =>
        {
            var file = new AnimationPap(replaced);
            return file.WithTimeline(file.EntryIndex(motion, clip.BindingIndex), new AnimationPap(made.Pap).TimelineBytes(made.Entry));
        }, token);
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
    /// One face folder's face (<see cref="FolderFacesAsync"/>): <paramref name="attempt"/>'s face in that folder, its file as the game has it baked
    /// with <paramref name="document"/>'s layers on the folder's own face skeleton (<see cref="BuildFaceAsync"/>), or with <paramref name="moved"/>'s
    /// motion carried onto it (<see cref="FaceTransfer"/>), or as the collection gives it; the file, its entry there and its length in seconds.
    /// Throws when the folder can't give it. Ends off the game thread.
    /// </summary>
    private async Task<(byte[] Pap, int Entry, float Seconds)> FolderFaceAsync(AnimationCapture capture, TimelineDocument document, ushort race, string face,
        ExpressionUse.FolderAttempt attempt, MovedFace? moved, string workDirectory, CancellationToken token)
    {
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
            var frames = document.Face!.Frames;
            pap = await Task.Run(() =>
            {
                var file = new AnimationPap(replaced);
                var entry = file.EntryIndex(attempt.Motion, clip.BindingIndex);
                return file.WithTimeline(entry, FaceTimeline(file.TimelineBytes(entry), TimelineDocument.MotionFrames(still.Duration) ?? 1, frames));
            }, token);
        }
        else if (attempt.Bake)
        {
            // The folder's own face as the game has it, read and matched to its face skeleton as Edit face opens one, baked as the save baked the edit.
            var source = await LoadGameFaceAsync(capture, attempt.Path, attempt.Motion, token);
            var session = document.Face!;
            if (source.Document?.Face is { } folder && folder.SourceFrames != session.SourceFrames)
                throw new InvalidDataException($"{attempt.Motion} is {folder.SourceFrames} frames long there, not {session.SourceFrames}.");
            var request = TimelineRequest(source, document, AnimationDestination.Library, "");
            CheckBones(request, source);
            pap = (await BuildFaceAsync(request, source, source.Pap, document, Path.Combine(workDirectory, "bake"), token)).Bytes;
        }
        else
            pap = (await resources.ReadAsync(capture.CollectionId, attempt.Path, token)).Bytes;
        // The PAPs are parsed off the game thread a bake or a read may have ended on, as the lip sync's folders are.
        var (found, binding) = await Task.Run(() =>
        {
            var entries = new AnimationPap(pap).Entries;
            var at = Enumerable.Range(0, entries.Length).Where(i => entries[i].Name == attempt.Motion && entries[i].Type is 17 or 18 or 19).ToArray();
            return at.Length == 1 ? (at[0], (int)entries[at[0]].Binding) : (-1, -1);
        }, token);
        if (found < 0) throw new InvalidDataException($"{attempt.Motion} is not in that file once.");
        var seconds = await framework.RunOnFrameworkThread(() => AnimationRuntime.InspectPapDurations(pap).TryGetValue(binding, out var length) ? length : 0f);
        // The next folder starts off the game thread.
        return await Task.Run(() => (pap, found, seconds), token);
    }

    /// <summary>
    /// A saved face carried to other face folders (<see cref="MovedFaceAsync"/>): <paramref name="Face"/> made from <paramref name="Base"/>,
    /// both on the saver's face skeleton; <paramref name="Base"/> is face <paramref name="Motion"/> as the game has it, from the pack
    /// <paramref name="Pack"/> unless resident, and each other folder's game copy of it takes the motion.
    /// </summary>
    private sealed record MovedFace(MotionClip Face, MotionClip Base, string Motion, string? Pack);

    /// <summary>
    /// For Use for or an All races save of a face (<paramref name="copy"/>, its file's bytes as the save writes it <paramref name="saved"/>): its motion and the face it was made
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
