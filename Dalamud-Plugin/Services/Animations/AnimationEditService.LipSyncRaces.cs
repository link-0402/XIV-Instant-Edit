using System.Collections.Concurrent;
using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations;

/// <summary>
/// An All races save's lips on every race (<see cref="LipSyncRaces"/>): <paramref name="Documents"/> is each written file's timeline,
/// by game path, playing its faces and lips from the library; <paramref name="Files"/> are the library's files for every face folder
/// but the saving character's; <paramref name="Records"/> say which sound made each lip; <paramref name="Renamed"/> are the copies that
/// took another name; <paramref name="Note"/> is what the save message adds (<see cref="LipSyncRaces.Note"/>).
/// </summary>
/// <param name="Own">
/// The saving character's own face folder, as a save without races mixes it: the library's own file the save commits (never null while
/// <paramref name="Files"/> has any), its name and folder, and the faces copied there.
/// </param>
/// <param name="PlaysFrom">The other face folders' library files that hold everything already: the copies play them as an earlier save left them.</param>
/// <param name="PackFiles">
/// Into the saved mod (<see cref="ModPackTarget"/>): the pack file of every face folder that gets one, the saving character's included, by game
/// path; <paramref name="Files"/> is then empty and <paramref name="Own"/> has no library file.
/// </param>
internal sealed record RaceLipBuild(ImmutableDictionary<string, TimelineDocument> Documents, ImmutableArray<AnimationCommitService.LibraryFile> Files,
    ImmutableArray<GeneratedLip> Records, ImmutableArray<(string From, string To)> Renamed, string Note, MixedFacesBuild Own,
    ImmutableArray<string> PlaysFrom, ImmutableArray<(string GamePath, byte[] Bytes)> PackFiles = default)
{
    public ImmutableArray<(string GamePath, byte[] Bytes)> PackFiles { get; init; } = PackFiles.IsDefault ? [] : PackFiles;
}

/// <summary>Lips made from sounds on every race an All races save writes a file for, each face folder baked from its own lip.</summary>
internal sealed partial class AnimationEditService
{
    /// <summary>
    /// One face folder of a written file, planned before any lip is baked: its library file's game path and that file as the collection
    /// gives it, the faces it holds, each placed face's source there, and the copy it gets (<see cref="LipSyncRaces.PlanShared"/>).
    /// A <paramref name="Skipped"/> folder's library file can't be written: it gets nothing.
    /// </summary>
    private sealed record LipFolderPlan(ushort RaceId, string Race, string Face, bool Own, string GamePath, AnimationResource? Current,
        List<FaceCopyEntry> Held, IReadOnlyDictionary<(string Motion, string Set), FaceCopyEntry> Sources, bool Skipped = false)
    {
        public FaceCopyPlan Copy { get; init; } = new(null, [], [], [], [], []);
    }

    /// <summary>
    /// <paramref name="document"/>'s faces and lips for every face folder of <paramref name="groups"/>, the files an All races save writes:
    /// each folder's library file holds the placed faces some folder of its file doesn't have resident, and the lips baked from that
    /// folder's own nor1 lip and shapes, under names every folder of the file shares. The saving character's folder (<paramref name="own"/>)
    /// is the library's own file and fails the save as a save without races does. Another folder whose lip can't be baked plays its
    /// resident nor1 lip under the lips' names; one whose library file can't be written gets nothing; a face whose set another folder lacks
    /// is left out there; each is noted. Null when the document has no lips made from sounds. Nothing is written. Every renaming is
    /// planned before the first bake. With <paramref name="intoMod"/> every folder's file is that mod's pack instead
    /// (<see cref="RaceLipBuild.PackFiles"/>), merged with what the collection gives from that mod, without the old lips it drops.
    /// </summary>
    /// <exception cref="InvalidDataException">The library names a face differently across face folders.</exception>
    private async Task<RaceLipBuild?> MixRacesAsync(AnimationCapture capture, (string Race, string Face) own, TimelineDocument document,
        ImmutableArray<LipFileGroup> groups, IReadOnlyDictionary<string, byte[]>? lipSounds, string workDirectory, CancellationToken token,
        ModPackTarget? intoMod = null)
    {
        if (document.Events.IsDefault || !document.Events.Any(ev => ev.LipsOf != null))
            return null;
        if (!ushort.TryParse(own.Race.AsSpan(1), out var ownRace) || own.Race.Length != 5 || own.Race[0] != 'c' ||
            own.Face.Length != 5 || own.Face[0] != 'f' || !ushort.TryParse(own.Face.AsSpan(1), out _) || groups.IsDefault ||
            groups.Count(group => group.Edited) != 1)
            throw new InvalidDataException("Lip sync requires a single race and face.");
        native.EnsureAvailable();
        Status = "Making the lip sync";
        var (lipped, sounds, records) = await ReadLipSoundsAsync(capture, document, lipSounds, token);

        // The saving character's folder goes first, in its file's group (the edited file's when no group has it): it fails the save early.
        bool IsOwn((ushort Race, string Face) folder) => folder.Race == ownRace && string.Equals(folder.Face, own.Face, StringComparison.OrdinalIgnoreCase);
        var ownGroup = groups.FirstOrDefault(group => group.Folders.Any(IsOwn)) ?? groups.Single(group => group.Edited);
        List<(string GamePath, List<(ushort Race, string Face)> Folders)> ordered = [(ownGroup.GamePath, [(ownRace, own.Face), .. ownGroup.Folders.Where(f => !IsOwn(f))])];
        foreach (var group in groups)
            if (!ReferenceEquals(group, ownGroup))
                ordered.Add((group.GamePath, [.. group.Folders]));

        Status = "Copying the faces";
        string modDirectory, root, name, pack, ownPath;
        FaceLibraryMarker? marker = null;
        var created = false;
        AnimationResource? ownCurrent;
        byte[]? ownBytes;
        Func<string, Task<(AnimationResource? Current, byte[]? Bytes)>> readCurrent;
        if (intoMod is { } into)
        {
            (modDirectory, root, name, pack) = (into.ModDirectory, into.ModRoot, ThisModName, into.Pack);
            ownPath = FacePackPath(own.Race, own.Face, pack);
            readCurrent = path => ModPackCurrentAsync(capture, into, path, token);
            (ownCurrent, ownBytes) = await readCurrent(ownPath);
        }
        else
        {
            var (target, automatic) = await MixedLibraryAsync();
            FaceLibraryMarker library;
            (modDirectory, root, library, created, ownPath, ownCurrent, ownBytes) =
                await LibraryTargetAsync(capture, target, own.Race, own.Face, automatic, false, token);
            (marker, name, pack) = (library, library.Name, library.Pack);
            var (libraryDirectory, libraryRoot, made) = (modDirectory, root, created);
            readCurrent = path => made ? Task.FromResult<(AnimationResource?, byte[]?)>((null, null))
                : LibraryCurrentAsync(capture, libraryDirectory, libraryRoot, library, path, false, token);
        }
        // The old lips the pack drops, without those the save plays.
        var drop = DropsFor(intoMod, sounds.Select(sound => sound.Name));
        // Every face from a set: those some folder of a file doesn't have resident are copied into each of its folders.
        var placed = MixedFaces.Needs(lipped, new HashSet<string>(StringComparer.Ordinal)).Faces;
        var documents = ImmutableDictionary.CreateBuilder<string, TimelineDocument>(StringComparer.OrdinalIgnoreCase);
        var renamed = new List<(string From, string To)>();
        var leftOut = new HashSet<(string Motion, string Set)>();
        var plans = new List<LipFolderPlan>();
        foreach (var (gamePath, folders) in ordered)
        {
            var residents = new List<IReadOnlySet<string>>(folders.Count);
            foreach (var (race, face) in folders)
                residents.Add(await ResidentMotionsAsync(capture.CollectionId, $"chara/human/c{race:D4}/animation/{face}/resident/face.pap", token));
            if (plans.Count == 0 && residents[0].Count == 0)
                throw new IOException("Your character's face files could not be read.");
            // A folder whose resident faces can't be read says nothing about which faces the others need.
            var nonResident = LipSyncRaces.NonResident(residents.Where(resident => resident.Count > 0), placed.Select(face => face.Motion));
            var copied = placed.Where(face => nonResident.Contains(face.Motion)).ToList();
            var read = new List<LipFolderPlan>(folders.Count);
            for (var i = 0; i < folders.Count; i++)
            {
                // The saving character's folder is the first one planned.
                var isOwn = plans.Count == 0 && i == 0;
                read.Add(await ReadLipFolderAsync(capture, folders[i], isOwn, copied, residents[i], pack, readCurrent,
                    isOwn ? (ownCurrent, ownBytes) : null, leftOut, token));
            }
            // One name per face for every folder of the file: a name one folder holds for another motion is taken in all of them.
            var faces = copied.Select(face => (face.Motion, face.Set.ToLowerInvariant())).Distinct().ToList();
            var (_, copies) = LipSyncRaces.PlanShared(faces, [.. read.Where(folder => !folder.Skipped).Select(folder => new LipFolderFaces(folder.Held, folder.Sources))]);
            var maps = new List<IReadOnlyDictionary<(string Motion, string Set), string>>(read.Count);
            var next = 0;
            foreach (var folder in read)
            {
                if (folder.Skipped)
                {
                    plans.Add(folder);
                    continue;
                }
                var plan = folder with { Copy = copies[next++] };
                plans.Add(plan);
                // Each folder's names, checked to agree below.
                var held = faces.Where(plan.Sources.ContainsKey).ToList();
                maps.Add(Enumerable.Range(0, held.Count).ToDictionary(n => held[n], n => plan.Copy.Names[n]));
            }
            var shared = LipSyncRaces.SameNames(maps);
            documents[gamePath] = MixedFaces.Into(lipped, pack, shared,
                placed.Select(face => face.Motion).Where(motion => !nonResident.Contains(motion)).ToHashSet(StringComparer.Ordinal));
            foreach (var ((motion, _), sharedName) in shared)
                if (sharedName != motion && !renamed.Contains((motion, sharedName)))
                    renamed.Add((motion, sharedName));
        }

        // Each folder's lips, baked from its own lip and shapes, then its library file; a folder's bakes are let go once its file is built.
        var bakeDirectory = Path.Combine(workDirectory, "lips");
        Directory.CreateDirectory(bakeDirectory);
        var poses = await MouthPosesAsync(capture.CollectionId, token);
        var (kept, baked) = (0, 0);
        // Trimmed between saves only: a save's own notes stay for the next one.
        if (bakedPrints.Count >= MaxBakedPrints)
            bakedPrints.Clear();
        var totals = plans.GroupBy(plan => plan.RaceId).ToDictionary(race => race.Key, race => race.Count());
        var done = new Dictionary<ushort, int>();
        var files = ImmutableArray.CreateBuilder<AnimationCommitService.LibraryFile>();
        var packFiles = ImmutableArray.CreateBuilder<(string GamePath, byte[] Bytes)>();
        var playsFrom = ImmutableArray.CreateBuilder<string>();
        AnimationCommitService.LibraryFile? ownFile = null;
        var withoutLips = 0;
        foreach (var plan in plans)
        {
            done[plan.RaceId] = done.GetValueOrDefault(plan.RaceId) + 1;
            Status = $"Making lip sync for {AnimationBones.RaceName(plan.Race)} ({done[plan.RaceId]} of {totals[plan.RaceId]} faces)";
            if (plan.Skipped)
            {
                withoutLips++;
                continue;
            }
            var lips = new List<(byte[] Pap, int EntryIndex, string Name, string Print)>(sounds.Count);
            // The saving character's bakes are kept for its previews; the other faces' would only push them out, so each keeps its own for
            // this save: the same audio under another file name is one bake.
            var bakes = plan.Own ? null : new Dictionary<string, LipBake>(StringComparer.Ordinal);
            var failed = false;
            // The lips baked here by bake key, noted with the print the built file gives them.
            var bakedHere = new List<(string Key, string Name)>();
            try
            {
                // A lip an earlier save baked from the same files, which the library holds as baked, is kept without baking it again.
                var faceKey = await LipFaceKeyOrNullAsync(capture.CollectionId, plan, poses, token);
                var toBake = new List<LipSound>(sounds.Count);
                foreach (var sound in sounds)
                {
                    if (faceKey != null && LipBakeReuse.Held(bakedPrints, LipBakeReuse.Key(faceKey, sound.AudioHash), plan.Held, sound.Name) is { } held)
                        lips.Add((held.Pap, held.EntryIndex, held.Name, held.Fingerprint));
                    else
                        toBake.Add(sound);
                }
                kept += sounds.Count - toBake.Count;
                if (toBake.Count > 0)
                {
                    var lipFace = await LipFaceAsync(capture, plan.Race, plan.Face, token);
                    foreach (var sound in toBake)
                    {
                        token.ThrowIfCancellationRequested();
                        var lip = await BakeLipAsync(lipFace, sound, bakes, null, bakeDirectory, token);
                        lips.Add(lip);
                        baked++;
                        if (faceKey == null)
                            continue;
                        var key = LipBakeReuse.Key(faceKey, sound.AudioHash);
                        NoteBakedPrint(key, lip.Print);
                        bakedHere.Add((key, lip.Name));
                    }
                }
            }
            catch (Exception e) when (!plan.Own && e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
            {
                // The bakes made so far stay, and so do the lips the library holds already (other clips may play them): only the names
                // with neither play the game's own lip, so the mouth moves instead of going still.
                log.Debug(e, $"No lip sync for {plan.Race} {plan.Face}.");
                var missing = sounds.Select(sound => sound.Name)
                    .Where(name => !lips.Any(lip => lip.Name == name) && !plan.Held.Any(held => held.Name == name)).ToList();
                if (missing.Count > 0)
                    lips.AddRange(await ResidentLipsAsync(capture, plan, missing, token));
                withoutLips++;
                failed = true;
            }
            var build = LipLibraryMerge.Build(plan.Copy.Build, plan.Held, lips, drop);
            if (build == null)
            {
                // The file holds them all already: the copies only have to load it.
                if (plan.Own && plan.Current == null)
                    throw new IOException(intoMod != null ? ModFacePackMeta.RefuseOff : $"{name} isn't on in this collection. Turn it on first.");
                if (!plan.Own && plan.Current != null) playsFrom.Add(plan.GamePath);
                continue;
            }
            byte[] built;
            try { built = await BuildLipLibraryAsync(plan, build, workDirectory, token); }
            catch (Exception e) when (!plan.Own && e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
            {
                // The folder keeps the file it had, which its copy still plays: its new faces and lips are noted.
                log.Debug(e, $"No library file for {plan.Race} {plan.Face}.");
                if (plan.Current != null)
                    playsFrom.Add(plan.GamePath);
                foreach (var face in plan.Sources.Keys)
                    leftOut.Add(face);
                if (!failed)
                    withoutLips++;
                continue;
            }
            await NoteBuiltPrintsAsync(built, bakedHere);
            // Into the mod: each folder's pack is a file of its own, the saving character's too.
            if (intoMod != null)
            {
                packFiles.Add((plan.GamePath, built));
                continue;
            }
            var file = new AnimationCommitService.LibraryFile(plan.GamePath, built, modDirectory, root,
                marker!, plan.Own && created, plan.Current, Mixed: true);
            if (plan.Own)
                ownFile = file;
            else
                files.Add(file);
        }
        log.Debug($"Lip sync on every race: {kept} lips kept from the libraries, {baked} baked.");
        var ownPlan = plans[0];
        // The other folders' files go into the library with its own file: one that holds everything already is written as it is.
        if (ownFile == null && files.Count > 0)
            ownFile = new AnimationCommitService.LibraryFile(ownPath, await BuildLipLibraryAsync(ownPlan,
                [.. ownPlan.Held.Select(held => (held.Pap, held.EntryIndex, held.Name))], workDirectory, token), modDirectory, root, marker!, created,
                ownPlan.Current, Mixed: true);
        var renames = renamed.ToImmutableArray();
        var ownWritten = ownFile != null || packFiles.Any(file => string.Equals(file.GamePath, ownPath, StringComparison.OrdinalIgnoreCase));
        var ownBuild = new MixedFacesBuild(documents[ordered[0].GamePath], ownFile, name, ownPlan.Copy.Added.Length, renames,
            ownWritten ? null : ownPath, root, records);
        return new RaceLipBuild(documents.ToImmutable(), files.ToImmutable(), records, renames, LipSyncRaces.Note(withoutLips, leftOut.Count), ownBuild,
            playsFrom.ToImmutable(), packFiles.ToImmutable());
    }

    /// <summary>
    /// One face folder's library file and the sources of <paramref name="copied"/> there, by motion and set. A face resident in the folder
    /// comes from its resident face.pap, any other from its set. A set the folder can't give, or one without the face, leaves the face out of
    /// another race's folder (<paramref name="leftOut"/>) and fails the saving character's (<paramref name="own"/>); another race's folder whose
    /// library file can't be written is skipped. The folder's file is <paramref name="pack"/>'s, read with <paramref name="readCurrent"/>;
    /// <paramref name="ownCurrent"/> is the saving character's as read already.
    /// </summary>
    private async Task<LipFolderPlan> ReadLipFolderAsync(AnimationCapture capture, (ushort Race, string Face) folder, bool own,
        IReadOnlyList<MixedFace> copied, IReadOnlySet<string> resident, string pack, Func<string, Task<(AnimationResource? Current, byte[]? Bytes)>> readCurrent,
        (AnimationResource? Current, byte[]? Bytes)? ownCurrent, HashSet<(string Motion, string Set)> leftOut, CancellationToken token)
    {
        var race = $"c{folder.Race:D4}";
        var gamePath = FacePackPath(race, folder.Face, pack);
        AnimationResource? current;
        byte[]? currentBytes;
        LipFolderPlan Skip(Exception e)
        {
            // The folder gets nothing, and its faces are noted.
            log.Debug(e, $"No library file for {race} {folder.Face}.");
            foreach (var needed in copied)
                leftOut.Add((needed.Motion, needed.Set.ToLowerInvariant()));
            return new LipFolderPlan(folder.Race, race, folder.Face, own, gamePath, null, [], ImmutableDictionary<(string, string), FaceCopyEntry>.Empty, true);
        }
        // Another mod plays the library's file there, the library maps it twice, or its file can't be read.
        try { (current, currentBytes) = ownCurrent ?? await readCurrent(gamePath); }
        catch (Exception e) when (!own && e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Skip(e);
        }
        var reads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var available = new List<(MixedFace Face, string Path)>();
        foreach (var needed in copied)
        {
            token.ThrowIfCancellationRequested();
            var path = resident.Contains(needed.Motion) ? $"chara/human/{race}/animation/{folder.Face}/resident/face.pap" : FacePackPath(race, folder.Face, needed.Set);
            if (!AnimationDependencies.SafeGamePath(path))
                throw new InvalidDataException($"'{needed.Set}' is not a valid face pack name.");
            if (!reads.ContainsKey(path) && !missing.Contains(path))
            {
                try { reads[path] = (await resources.ReadAsync(capture.CollectionId, path, token)).Bytes; }
                catch (Exception e) when (!own && e is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    log.Debug(e, $"Could not read {path}.");
                    missing.Add(path);
                }
                catch (FileNotFoundException) { throw new IOException($"Your character has no {needed.Set} expressions. Turn on the mod that adds them."); }
            }
            if (missing.Contains(path))
                leftOut.Add((needed.Motion, needed.Set.ToLowerInvariant()));
            else
                available.Add((needed, path));
        }
        var files = reads.Values.Append(currentBytes).OfType<byte[]>().Distinct<byte[]>(ReferenceEqualityComparer.Instance).ToList();
        try
        {
            var prints = await framework.RunOnFrameworkThread(() =>
                files.ToDictionary(bytes => bytes, AnimationRuntime.InspectPap, (IEqualityComparer<byte[]>)ReferenceEqualityComparer.Instance));
            // The PAPs are parsed off the game thread the prints were read on.
            return await Task.Run(() =>
            {
                // Faces copied for another folder of the file are copied here too, resident or not, so every folder names them alike.
                var sources = new Dictionary<(string Motion, string Set), FaceCopyEntry>();
                foreach (var (needed, path) in available)
                {
                    try { sources[(needed.Motion, needed.Set.ToLowerInvariant())] = FaceEntry(reads[path], needed.Motion, prints); }
                    catch (InvalidDataException) when (!own)
                    {
                        leftOut.Add((needed.Motion, needed.Set.ToLowerInvariant()));
                    }
                }
                return new LipFolderPlan(folder.Race, race, folder.Face, own, gamePath, current, HeldEntries(currentBytes, prints), sources);
            }, token);
        }
        catch (Exception e) when (!own && e is InvalidDataException or InvalidOperationException)
        {
            // A broken PAP in another race's folder (its library file or a face it reads) doesn't stop the save.
            return Skip(e);
        }
    }

    /// <summary>
    /// The lips a folder whose own can't be baked plays (<see cref="LipSyncRaces.ResidentLips"/>): its resident nor1 lip under each of
    /// <paramref name="names"/>, as the capture's collection gives it; none when that can't be read.
    /// </summary>
    private async Task<List<(byte[] Pap, int EntryIndex, string Name, string Print)>> ResidentLipsAsync(AnimationCapture capture, LipFolderPlan plan,
        IEnumerable<string> names, CancellationToken token)
    {
        try
        {
            var (_, bytes) = await resources.ReadAsync(capture.CollectionId, $"chara/human/{plan.Race}/animation/{plan.Face}/resident/face.pap", token);
            var prints = await framework.RunOnFrameworkThread(() => AnimationRuntime.InspectPap(bytes));
            return await Task.Run(() => LipSyncRaces.ResidentLips(bytes, prints, names), token);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log.Debug(e, $"No resident lip for {plan.Race} {plan.Face}.");
            return [];
        }
    }

    // Each lip bake's print by its key (LipBakeReuse.Key), for this session: a save keeps a lip whose library entry still prints so.
    private const int MaxBakedPrints = 16384;
    private readonly ConcurrentDictionary<string, string> bakedPrints = new(StringComparer.Ordinal);

    private void NoteBakedPrint(string key, string print)
    {
        if (print.Length > 0)
            bakedPrints[key] = print;
    }

    /// <summary>
    /// The prints <paramref name="built"/> gives the lips baked into it (<paramref name="bakedHere"/>): what the next save finds there.
    /// One that can't be read is left as the bake printed it.
    /// </summary>
    private async Task NoteBuiltPrintsAsync(byte[] built, List<(string Key, string Name)> bakedHere)
    {
        if (bakedHere.Count == 0)
            return;
        try
        {
            var prints = await framework.RunOnFrameworkThread(() => AnimationRuntime.InspectPap(built));
            var held = HeldEntries(built, new Dictionary<byte[], ImmutableDictionary<int, string>>(ReferenceEqualityComparer.Instance) { [built] = prints });
            foreach (var (key, name) in bakedHere)
                if (held.FirstOrDefault(entry => entry.Name == name) is { } entry && !entry.Fingerprint.StartsWith("unread:", StringComparison.Ordinal))
                    NoteBakedPrint(key, entry.Fingerprint);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Debug(e, "Could not read the lip sync's prints from a built library file.");
        }
    }

    /// <summary>
    /// <see cref="LipFaceKeyAsync"/> for <paramref name="plan"/>'s face folder; null when it can't be read, and the folder's lips are all baked.
    /// </summary>
    private async Task<string?> LipFaceKeyOrNullAsync(Guid collection, LipFolderPlan plan,
        ImmutableArray<(string Hash, string? Motion, string? Pack)> poses, CancellationToken token)
    {
        try
        {
            return await LipFaceKeyAsync(collection, plan.RaceId, plan.Race, plan.Face, poses, token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Debug(e, $"Could not key the lip sync of {plan.Race} {plan.Face}.");
            return null;
        }
    }

    /// <summary>
    /// The Mouth shapes expressions' timelines (<see cref="MouthShapeExpressions"/>) through <paramref name="collection"/>, read once a save:
    /// each one's hash and the face it plays, "" and none for one that can't be read.
    /// </summary>
    private async Task<ImmutableArray<(string Hash, string? Motion, string? Pack)>> MouthPosesAsync(Guid collection, CancellationToken token)
    {
        var poses = ImmutableArray.CreateBuilder<(string Hash, string? Motion, string? Pack)>(MouthShapeExpressions.Length);
        foreach (var (key, _) in MouthShapeExpressions)
        {
            try
            {
                var (resource, bytes) = await resources.ReadAsync(collection, $"chara/action/{key}.tmb", token);
                var file = TmbFile.Parse(bytes);
                var picked = ExpressionFaces.Pick(TimelineConvert.Read(file, TimelineDocument.ExpressionFrames(file.Length)));
                poses.Add((resource.Hash, picked?.Motion, picked?.Pack));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                poses.Add(("", null, null));
            }
        }
        return poses.MoveToImmutable();
    }

    /// <summary>
    /// What <paramref name="race"/>'s face folder <paramref name="face"/> bakes lips from (<see cref="LipBakeReuse.FaceKey"/>), read through
    /// <paramref name="collection"/> without decoding: its resident face.pap, its face skeleton, the skeleton library's revision, and the
    /// face each of <paramref name="poses"/> plays there, as <see cref="LipFaceAsync"/> reads them.
    /// </summary>
    private async Task<string> LipFaceKeyAsync(Guid collection, ushort raceId, string race, string face,
        ImmutableArray<(string Hash, string? Motion, string? Pack)> poses, CancellationToken token)
    {
        var reads = new Dictionary<string, (string Hash, byte[]? Bytes)>(StringComparer.OrdinalIgnoreCase);
        async Task<(string Hash, byte[]? Bytes)> Read(string path)
        {
            if (reads.TryGetValue(path, out var read))
                return read;
            try { var (resource, bytes) = await resources.ReadAsync(collection, path, token); read = (resource.Hash, bytes); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { read = ("", null); }
            return reads[path] = read;
        }
        var residentPath = $"chara/human/{race}/animation/{face}/resident/face.pap";
        var (residentHash, residentBytes) = await Read(residentPath);
        IReadOnlySet<string> resident;
        try { resident = residentBytes == null ? new HashSet<string>() : new AnimationPap(residentBytes).Entries.Select(e => e.Name).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal); }
        catch (InvalidDataException) { resident = new HashSet<string>(); }
        var skeletonPath = FaceSkeletonPath(residentPath);
        List<string> inputs = [$"{residentPath}={residentHash}", $"{skeletonPath}={(await Read(skeletonPath)).Hash}", $"skeletons={skeletons.Revision}"];
        var folder = new TimelineCatalogKey(raceId, face);
        foreach (var pose in poses)
        {
            var path = pose.Motion == null ? null : TimelineFace.FacePath(folder, pose.Motion, pose.Pack, resident);
            inputs.Add($"pose={pose.Hash};{(path == null ? "-" : $"{path}={(await Read(path)).Hash}")}");
        }
        return LipBakeReuse.FaceKey(race, face, inputs);
    }

    /// <summary>One face folder's library file built from <paramref name="build"/>, for its race.</summary>
    private async Task<byte[]> BuildLipLibraryAsync(LipFolderPlan plan, IReadOnlyList<(byte[] Pap, int EntryIndex, string Name)> build, string workDirectory,
        CancellationToken token)
    {
        var mergeDirectory = Path.Combine(workDirectory, "faces", plan.Race + plan.Face);
        Directory.CreateDirectory(mergeDirectory);
        var built = await FacePapBuilder.BuildAsync(framework, plan.RaceId, new AnimationPap(build[0].Pap).ModelType, build, mergeDirectory, token);
        if (!new AnimationPap(built).Entries.Select(e => e.Name).SequenceEqual(build.Select(b => b.Name)))
            throw new InvalidDataException("The built library file did not match the expected faces.");
        return built;
    }
}
