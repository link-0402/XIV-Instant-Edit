using System.Collections.Immutable;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Models;

namespace InstantEdit.Services.Animations;

/// <summary>An expression library Instant Edit made: its mod folder name, its folder on disk and its marker.</summary>
internal sealed record InstantEditLibrary(string ModDirectory, string ModRoot, FaceLibraryMarker Marker);

/// <summary>Where copied faces go: one of the Instant Edit libraries, or a new one named <paramref name="NewName"/>.</summary>
internal sealed record FaceCopyTarget(InstantEditLibrary? Library, string? NewName);

/// <summary>
/// A face, blink or lip shape to copy: the PAP it plays from, its motion name there, and its name in the library. With
/// <paramref name="Built"/> it is a face session's edit, taken from that build instead of the file.
/// </summary>
internal sealed record FaceCopySource(string GamePath, string Motion, string Name, FaceCopyBuilt? Built = null);

/// <summary>
/// A face's file with a face session's edit baked in, and the file as the collection gave it; <paramref name="Loaded"/> is the file the edit was
/// baked on (its motion from before an earlier save, else the file as read), which an All races save compares with the game's.
/// </summary>
internal sealed record FaceCopyBuilt(byte[] Pap, AnimationResource Resource, byte[]? Loaded = null);

/// <summary>
/// Copying <paramref name="Faces"/> into <paramref name="Target"/>'s file for <paramref name="Race"/>'s face folder
/// <paramref name="Face"/>, as <paramref name="Capture"/>'s collection gives them. <paramref name="Replace"/> lets a copy
/// replace a face of the same name the library has for another motion. An edited face, or one under a new name, can't
/// take a name of <paramref name="GameNames"/>, the faces the game has for the folder.
/// </summary>
internal sealed record FaceCopyRequest(AnimationCapture Capture, string Race, string Face, FaceCopyTarget Target,
    ImmutableArray<FaceCopySource> Faces, bool Replace, AnimationOperation Operation = AnimationOperation.CopyFaces,
    IReadOnlySet<string>? GameNames = null);

/// <summary>
/// A face session saved into a library: <paramref name="Source"/>'s face with <paramref name="Document"/>'s edits, or unchanged
/// when it has none, under <paramref name="Name"/> (cfxf_ and its stem). <paramref name="GameNames"/> and
/// <paramref name="Replace"/> as in <see cref="FaceCopyRequest"/>. With <paramref name="Expression"/> (Use for), that expression then
/// plays the face from a new mod. With <paramref name="AllRaces"/> the library gets the face for every other player race and face folder too.
/// </summary>
internal sealed record FaceLibrarySave(AnimationTimelineSource Source, TimelineDocument Document, FaceCopyTarget Target, string Name,
    IReadOnlySet<string> GameNames, bool Replace, ExpressionUseTarget? Expression = null, bool AllRaces = false);

/// <summary>
/// What a copy did, by face name in the library. <paramref name="JournalId"/> is the save's, null when nothing was written:
/// every face was there already, or <paramref name="Asks"/> lists the names that need a yes to replace. <paramref name="Pack"/> is
/// the pack the library plays as.
/// </summary>
internal sealed record FaceCopyOutcome(Guid? JournalId, string LibraryName, ImmutableArray<string> Added, ImmutableArray<string> Already,
    ImmutableArray<string> Replaced, ImmutableArray<string> Asks, string Pack)
{
    /// <summary>Use for: what the expression's new mod did ("Smile plays it from Smile my_face."); null without Use for or when it failed.</summary>
    public string? Expression { get; init; }

    /// <summary>Use for: why the expression's new mod wasn't made, or why its face doesn't play; the library save stands either way.</summary>
    public string? ExpressionError { get; init; }

    /// <summary>Use for was cancelled: the library save stands, but the face session stays open (no Back, no event switch).</summary>
    public bool Cancelled { get; init; }

    /// <summary>All races: how many other face folders' library files the save wrote the face into; null without All races or before its folders were made.</summary>
    public int? RaceFaces { get; init; }

    /// <summary>All races: some races got no face (a folder couldn't get the saved face or its library file, or a race's faces are unknown).</summary>
    public bool RacesMissing { get; init; }
}

/// <summary>
/// The face sets a clip's timeline names that its collection gives from one of your Instant Edit libraries (<paramref name="Sets"/>), which a
/// save with Expressions to This mod copies into the mod; and whether a save in place (<paramref name="InPlaceOff"/>) or into a new option of
/// <paramref name="OptionMod"/> (<paramref name="OptionOff"/>) leaves them in their library instead, that mod's Expressions and lip sync being Off.
/// </summary>
internal sealed record OwnLibraryFaces(IReadOnlySet<string> Sets, bool InPlaceOff, string? OptionMod, bool OptionOff)
{
    /// <summary>
    /// The sets a save to <paramref name="d"/> copies into the mod as from your libraries; a new option's into <paramref name="optionMod"/>, Off
    /// only when that is the mod read (a later row of a New mod batch goes into the new mod instead).
    /// </summary>
    public IReadOnlySet<string> For(AnimationDestination d, string? optionMod) =>
        d == AnimationDestination.InPlace && InPlaceOff ||
        d == AnimationDestination.NewOption && OptionOff && string.Equals(optionMod, OptionMod, StringComparison.Ordinal) ? new HashSet<string>() : Sets;
}

/// <summary>
/// A mixed timeline's faces copied into the automatic library (<see cref="MixedFaces"/>): <paramref name="Document"/> plays them all
/// from it, <paramref name="Library"/> is its new file (null when it holds them all already), <paramref name="Copied"/> counts the
/// faces that went in, and <paramref name="Renamed"/> the copies that took another name there.
/// </summary>
/// <param name="PlaysFrom">The library file the faces play from when it holds them all already (<c>Library</c> null).</param>
/// <param name="LibraryRoot">The library's folder, for the lips' records (<paramref name="LipRecords"/>) a save notes in its marker once committed.</param>
/// <param name="PackFiles">
/// Into the saved mod (<see cref="ModPackTarget"/>): the pack file it gets, by game path, instead of <paramref name="Library"/>; empty when the
/// pack holds them all already or the faces go into a library.
/// </param>
internal sealed record MixedFacesBuild(TimelineDocument Document, AnimationCommitService.LibraryFile? Library, string LibraryName, int Copied,
    ImmutableArray<(string From, string To)> Renamed, string? PlaysFrom = null, string? LibraryRoot = null,
    ImmutableArray<GeneratedLip> LipRecords = default, ImmutableArray<(string GamePath, byte[] Bytes)> PackFiles = default)
{
    public ImmutableArray<(string GamePath, byte[] Bytes)> PackFiles { get; init; } = PackFiles.IsDefault ? [] : PackFiles;
}

/// <summary>
/// Where a save's copied faces and lips go with Expressions to on This mod: the mod (<paramref name="ModDirectory"/>, in
/// <paramref name="ModRoot"/>, "" for a new mod until its commit makes it), the pack the timeline plays them from, whether that is the mod's
/// own (<paramref name="OwnPack"/>: written over where the mod maps it, else the Expressions and lip sync group's), and the old lips to leave
/// out of the pack (<see cref="ModLipRecords.Drops"/>; a lip the save plays stays whatever it says). <paramref name="Unplayed"/>, set while
/// the mod is off in the collection (the save turns it on), is what its group maps, game path to file: the current pack is read from there.
/// </summary>
internal sealed record ModPackTarget(string ModDirectory, string ModRoot, string Pack, bool OwnPack, IReadOnlySet<string> DropLips,
    IReadOnlyDictionary<string, string>? Unplayed = null);

/// <summary>The mod a game path comes from in a collection and its file there, mod-relative.</summary>
internal sealed record PackSource(string ModDirectory, string RelativePath);

/// <summary>Instant Edit's own expression libraries, and copying faces into them unchanged.</summary>
internal sealed partial class AnimationEditService
{
    // The face folders a game pack may sit in, for every race: f0001-f0010, f0101-f0110 and f0201-f0210.
    private static readonly string[] GameFaceFolders =
        [.. Enumerable.Range(1, 10).Concat(Enumerable.Range(101, 10)).Concat(Enumerable.Range(201, 10)).Select(n => $"f{n:D4}")];

    /// <summary>The installed mods that are Instant Edit expression libraries (a valid marker in their root), by name.</summary>
    public async Task<ImmutableArray<InstantEditLibrary>> InstantEditLibrariesAsync()
    {
        var mods = await animationMods.FaceLibraryRootsAsync().ConfigureAwait(false);
        var result = ImmutableArray.CreateBuilder<InstantEditLibrary>();
        foreach (var (directory, _, root) in mods)
            if (directory.Length > 0 && root.Length > 0 && FaceLibraryMod.TryRead(root, out var marker))
                result.Add(new InstantEditLibrary(directory, root, marker));
        return [.. result.OrderBy(l => l.Marker.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Why a new library can't be named <paramref name="name"/>, or null: it must make a valid mod folder name and a pack
    /// no game face folder of any race and no installed expression set (<paramref name="libraries"/> included) uses.
    /// </summary>
    internal string? NewLibraryProblem(string name, IEnumerable<InstantEditLibrary> libraries)
    {
        if (!ModPaths.IsSafeNewModName(name)) return "Choose a valid library name.";
        if (FaceLibraryMod.PackName(name) is not { } pack) return "Use letters or numbers in the name.";
        return FaceLibraryMod.PackProblem(pack, GamePackAnywhere,
            FaceLibraries.Libraries.Select(l => l.Pack).Concat(libraries.Select(l => l.Marker.Pack)));
    }

    private bool GamePackAnywhere(string pack) => RaceInfo.PlayableCodes.Any(code =>
        GameFaceFolders.Any(face => resources.GameFileExists(FacePackPath($"c{code:D4}", face, pack))));

    /// <summary>
    /// Copies faces into an Instant Edit library unchanged, as a save of its own with its own undo (<see cref="Undo"/>).
    /// Fails at once while another edit runs.
    /// </summary>
    public Task<FaceCopyOutcome> CopyFacesAsync(FaceCopyRequest request) => LaunchLibraryJob(token => CopyFacesCoreAsync(request, token));

    /// <summary>
    /// Saves a face session's face into an Instant Edit library: an edited face is baked as a save in place bakes it and goes
    /// in under its new name; an unedited one is copied as it is. The library's file is the only one written, as a save of
    /// its own with its own undo. Fails at once while another edit runs.
    /// </summary>
    public Task<FaceCopyOutcome> SaveFaceToLibraryAsync(FaceLibrarySave save) => LaunchLibraryJob(token => SaveFaceToLibraryCoreAsync(save, token));

    private Task<FaceCopyOutcome> LaunchLibraryJob(Func<CancellationToken, Task<FaceCopyOutcome>> work)
    {
        var done = new TaskCompletionSource<FaceCopyOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (launchLock)
        {
            if (Busy || disposed)
            {
                done.SetException(new InvalidOperationException("Another edit is running. Wait for it to finish."));
                return done.Task;
            }
            LaunchLocked(async token =>
            {
                try
                {
                    RequireRecovery();
                    done.TrySetResult(await work(token));
                }
                catch (OperationCanceledException) { done.TrySetCanceled(); throw; }
                catch (Exception e) { done.TrySetException(e); throw; }
            }, null, null);
        }
        return done.Task;
    }

    private async Task<FaceCopyOutcome> SaveFaceToLibraryCoreAsync(FaceLibrarySave save, CancellationToken token)
    {
        var source = save.Source;
        if (save.Document.Face == null || source.Document == null) throw new InvalidOperationException("Only faces can be saved to a library.");
        var face = source.MotionTarget;
        var gamePath = face.Resource.GamePath;
        var parts = gamePath.Replace('\\', '/').ToLowerInvariant().Split('/');
        if (parts.Length < 6 || parts[0] != "chara" || parts[1] != "human" || parts[3] != "animation" || !parts[4].StartsWith('f'))
            throw new InvalidDataException("This face is not in a face folder.");
        var id = Guid.NewGuid();
        var edited = FaceChanged(save.Document);
        FaceCopySource copy;
        if (edited)
        {
            await CheckActorAsync(source.Capture, false);
            Status = "Reading the face";
            // The face must still be the file the session loaded, or the bake would drop newer work.
            var (resource, bytes) = await resources.ReadAsync(source.Capture.CollectionId, gamePath, token);
            if (resource.Hash != face.Resource.Hash) throw new IOException("The face file changed while saving. Open the timeline again.");
            var request = TimelineRequest(source, save.Document, AnimationDestination.Library, "") with { Id = id };
            CheckBones(request, source);
            var built = await BuildFaceAsync(request, face, bytes, save.Document, Path.Combine(journals.DirectoryFor(id), "bake"), token);
            copy = new FaceCopySource(gamePath, face.Clip.Name, save.Name, new FaceCopyBuilt(built.Bytes, resource, face.BaseMotion ?? bytes));
        }
        else
            copy = new FaceCopySource(gamePath, face.Clip.Name, save.Name);
        // All races: every other face folder's library file goes into the same save, made once the own folder's needs no yes.
        RaceFaceFiles? raceFaces = null;
        Func<LibrarySide, Task<RaceFaceFiles>>? races = null;
        if (save.AllRaces)
        {
            if (!ushort.TryParse(parts[2].AsSpan(1), out var ownRace)) throw new InvalidDataException("This face is not in a face folder.");
            // With Use for, the face its expression plays is a base the saved face's motion is carried from, as Use for carries it.
            (string Motion, string? Pack)? played = null;
            if (save.Expression is { } use)
                try { played = ExpressionUse.PlayedFace((await ExpressionTimelineAsync(use, token)).Vanilla); }
                catch (Exception e) when (e is not OperationCanceledException) { log.Debug(e, $"All races: {use.Name}'s face couldn't be read."); }
            races = async library => raceFaces = await RaceFaceFilesAsync(save, copy, (ownRace, parts[4]), played, library,
                Path.Combine(journals.DirectoryFor(id), "races"), token);
        }
        var outcome = await CopyFacesCoreAsync(new FaceCopyRequest(source.Capture, parts[2], parts[4], save.Target, [copy], save.Replace,
            edited ? AnimationOperation.EditTimeline : AnimationOperation.CopyFaces, save.GameNames), token, id, races);
        // Use for, once the library holds the face (not while a face of the same name waits for a yes): the library save stands whatever happens.
        if (save.Expression is not { } expression || !outcome.Asks.IsEmpty)
            return outcome;
        try
        {
            var (mod, problem) = await UseForExpressionAsync(save, expression, copy, parts[2], parts[4], token, raceFaces?.Faces);
            return outcome with { Expression = $"{expression.Name} plays it from {mod}.", ExpressionError = problem };
        }
        catch (OperationCanceledException)
        {
            // Cancel (or the service shutting down) during Use for: the library save stays a save, and the face stays open.
            log.Information($"Use for {expression.Name} was cancelled; the library save stands.");
            Status = $"{expression.Name}'s mod wasn't made.";
            return outcome with { ExpressionError = $"{expression.Name}'s mod wasn't made.", Cancelled = true };
        }
        catch (Exception e)
        {
            log.Warning(e, $"Could not make {expression.Name}'s mod.");
            Status = $"{expression.Name}'s mod wasn't made.";
            return outcome with { ExpressionError = $"{expression.Name}'s mod wasn't made. {e.Message}" };
        }
    }

    /// <summary>
    /// <see cref="CopyFacesAsync"/>'s work. <paramref name="races"/> (an All races library save) makes the other face folders' library files once
    /// the own folder's plan needs no yes: they are staged with the library's own file, in one journal, or their names are asked about first.
    /// </summary>
    private async Task<FaceCopyOutcome> CopyFacesCoreAsync(FaceCopyRequest request, CancellationToken token, Guid? journalId = null,
        Func<LibrarySide, Task<RaceFaceFiles>>? races = null)
    {
        native.EnsureAvailable();
        var capture = request.Capture;
        if (request.Faces.IsDefaultOrEmpty) throw new InvalidDataException("Choose a face to copy.");
        if (!ushort.TryParse(request.Race.AsSpan(1), out var modelId) || request.Race.Length != 5 || request.Race[0] != 'c' ||
            request.Face.Length != 5 || request.Face[0] != 'f' || !ushort.TryParse(request.Face.AsSpan(1), out _))
            throw new InvalidDataException("Faces must be copied for a single race and face.");
        await CheckActorAsync(capture, false);
        Status = "Reading the faces";

        var (modDirectory, root, marker, created, gamePath, current, currentBytes) =
            await LibraryTargetAsync(capture, request.Target, request.Race, request.Face, false, false, token);

        // The faces, each read once per file as the collection gives it.
        var folder = $"chara/human/{request.Race}/animation/{request.Face}/";
        var reads = new Dictionary<string, (AnimationResource Resource, byte[] Bytes)>(StringComparer.OrdinalIgnoreCase);
        foreach (var face in request.Faces)
        {
            var path = face.GamePath;
            token.ThrowIfCancellationRequested();
            if (!path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || !path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) ||
                !AnimationDependencies.SafeGamePath(path))
                throw new InvalidDataException("Faces can only be copied from files belonging to this race and face.");
            // A new name, or an edit under one, can't hide a face the game has: the pickers would leave it out.
            if ((face.Built != null || face.Name != face.Motion) && request.GameNames?.Contains(face.Name) == true)
                throw new InvalidDataException("The game already has a face with that name.");
            if (face.Built == null && !reads.ContainsKey(path))
                reads[path] = await resources.ReadAsync(capture.CollectionId, path, token);
        }
        var resident = await ResidentMotionsAsync(capture.CollectionId, folder + "resident/face.pap", token);
        byte[] Bytes(FaceCopySource face) => face.Built?.Pap ?? reads[face.GamePath].Bytes;
        var files = request.Faces.Select(Bytes).Append(currentBytes).OfType<byte[]>().Distinct<byte[]>(ReferenceEqualityComparer.Instance).ToList();
        var prints = await framework.RunOnFrameworkThread(() =>
            files.ToDictionary(bytes => bytes, AnimationRuntime.InspectPap, (IEqualityComparer<byte[]>)ReferenceEqualityComparer.Instance));

        var copies = request.Faces.Select(face => new FaceCopy(FaceEntry(Bytes(face), face.Motion, prints), face.Name, face.Built != null)).ToList();
        var held = CopyTargets(currentBytes, prints);
        var plan = FaceLibraryCopy.Plan(held, copies, resident, request.Replace);
        var others = races != null && plan.Asks.IsEmpty ? await races(new LibrarySide(modDirectory, root, marker, created)) : null;
        if (others is { Asks.IsEmpty: false })
        {
            Status = $"{marker.Name} already has a different face with that name.";
            return new FaceCopyOutcome(null, marker.Name, plan.Added, plan.Already, plan.Replaced, others.Asks, marker.Pack);
        }
        if (plan.Build == null && others is not { Files.Count: > 0 })
        {
            Status = plan.Asks.IsEmpty ? $"{marker.Name} already has these faces." : $"{marker.Name} already has a different face with that name.";
            return new FaceCopyOutcome(null, marker.Name, plan.Added, plan.Already, plan.Replaced, plan.Asks, marker.Pack)
                { RaceFaces = others?.Written, RacesMissing = others?.Missing == true };
        }

        Status = "Building the library";
        var id = journalId ?? Guid.NewGuid();
        byte[] built;
        if (plan.Build == null)
            // The own folder holds the face already: its file goes into the save as it is, with the other folders' files.
            built = currentBytes!;
        else
        {
            var mergeDirectory = Path.Combine(journals.DirectoryFor(id), "merge");
            Directory.CreateDirectory(mergeDirectory);
            built = await FacePapBuilder.BuildAsync(framework, modelId, new AnimationPap(copies[0].Source.Pap).ModelType, plan.Build, mergeDirectory, token);
            if (!new AnimationPap(built).Entries.Select(e => e.Name).SequenceEqual(plan.Build.Select(b => b.Name)))
                throw new InvalidDataException("The built library file did not match the expected faces.");
        }

        var manifest = new AnimationDependencyManifest([.. reads.Values.Select(r => r.Resource),
                .. request.Faces.Select(f => f.Built?.Resource).OfType<AnimationResource>(), .. current is { } file ? [file] : Array.Empty<AnimationResource>()],
            ImmutableDictionary<string, byte[]>.Empty);
        // An edited face's save keeps no layers to open again: the library holds the face, not the session.
        var bake = new AnimationBakeRequest(id, capture, AnimationDestination.Library, marker.Name, false, request.Operation);
        var journal = await commits.PrepareAsync(bake, manifest, ImmutableDictionary<string, byte[]>.Empty, token,
            library: new AnimationCommitService.LibraryFile(gamePath, built, modDirectory, root, marker, created, current),
            raceLibraries: others?.Files, shareSameRaceFiles: true);
        recovery = recovery.Insert(0, journal);
        await commits.CommitAsync(journal, manifest, () => CheckActorAsync(capture, false), message =>
        {
            Status = message;
            if (message.StartsWith("Committing", StringComparison.Ordinal)) CanCancel = false;
        }, token);
        // Every library file the save wrote: the own folder's, and an All races save's file for each other face folder.
        await FaceLibraries.UpdateAsync(modDirectory, marker.Name, root, LibraryPaths(journal));
        journal.State = "Completed";
        journal.Message = request.Operation == AnimationOperation.EditTimeline ? $"Face saved to {marker.Name}." : $"Faces copied to {marker.Name}.";
        journals.Save(journal);
        Status = journal.Message;
        return new FaceCopyOutcome(id, marker.Name, plan.Added, plan.Already, plan.Replaced, [], marker.Pack)
            { RaceFaces = others?.Written, RacesMissing = others?.Missing == true };
    }

    /// <summary>The library a copy writes into, as <see cref="LibraryTargetAsync"/> found it: its folder name, root, marker and whether the copy makes it.</summary>
    private sealed record LibrarySide(string ModDirectory, string Root, FaceLibraryMarker Marker, bool Created);

    /// <summary>
    /// An All races library save's other face folders (<see cref="RaceFaceFilesAsync"/>): each one's library file to write, the faces made for
    /// them (which Use for takes as made), how many folders it writes the face into, and whether some races got none; or the names to ask about
    /// before anything is written.
    /// </summary>
    private sealed record RaceFaceFiles(List<AnimationCommitService.LibraryFile> Files, FolderFaces? Faces, int Written, bool Missing, ImmutableArray<string> Asks);

    /// <summary>
    /// An All races library save (<paramref name="save"/>, the saved face <paramref name="copy"/>): <paramref name="library"/>'s file for every
    /// other player race and face folder (<see cref="FolderFacesAsync"/>, never the expression's plain face), each that folder's file as the
    /// collection gives it with the face added under the save's name. A folder holding that very face (same fingerprint) is left as it is; one
    /// holding another face of that name has it replaced with <see cref="FaceLibrarySave.Replace"/>, else the save asks once the faces are made,
    /// with nothing written (the yes makes them again). A folder whose library file can't be read (another mod gives it, the library maps it twice), whose faces always have that name loaded, or
    /// that can't get the saved face gets nothing and is noted. Nothing is written.
    /// </summary>
    private async Task<RaceFaceFiles> RaceFaceFilesAsync(FaceLibrarySave save, FaceCopySource copy, (ushort Race, string Face) own,
        (string Motion, string? Pack)? played, LibrarySide library, string workDirectory, CancellationToken token)
    {
        var capture = save.Source.Capture;
        var marker = library.Marker;
        var plan = await FaceFoldersAsync(capture.CollectionId, own, token);
        // Each other folder's library file as the collection gives it; one that can't be read gets nothing.
        var currents = new Dictionary<(ushort Race, string Face), (AnimationResource? Current, byte[]? Bytes)>();
        var none = new List<string>();
        Status = "Reading the library";
        foreach (var (race, face) in plan.Folders.Skip(1))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                currents[(race, face)] = library.Created ? (null, null)
                    : await LibraryCurrentAsync(capture, library.ModDirectory, library.Root, marker, FacePackPath($"c{race:D4}", face, marker.Pack), false, token);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                log.Debug(e, $"All races: no library file for c{race:D4} {face}.");
                none.Add($"c{race:D4} {face}");
            }
        }
        var saved = copy.Built?.Pap ?? (await resources.ReadAsync(capture.CollectionId, copy.GamePath, token)).Bytes;
        var faces = await FolderFacesAsync(capture, save.Document, save.Name, "Making the faces", "All races", copy, saved, own, played, false, plan,
            workDirectory, token);
        var files = new List<AnimationCommitService.LibraryFile>();
        var (holding, already, step, asked) = (0, 0, 0, false);
        none.AddRange(faces.None.Where(name => !none.Contains(name)));
        foreach (var made in faces.Faces)
        {
            token.ThrowIfCancellationRequested();
            var (race, face) = made.Folder;
            var name = $"c{race:D4} {face}";
            Status = $"Adding the faces to the library ({++step} of {faces.Faces.Count})";
            if (!currents.TryGetValue((race, face), out var current))
                continue;
            try
            {
                // The face alone under the save's name, as the library holds it.
                var pack = await FolderPackAsync(faces, made, save.Name, workDirectory, token);
                var resident = await ResidentMotionsAsync(capture.CollectionId, ExpressionUse.ResidentPath(race, face), token);
                byte[][] paps = current.Bytes == null ? [pack] : [pack, current.Bytes];
                var prints = await framework.RunOnFrameworkThread(() =>
                    paps.ToDictionary(bytes => bytes, AnimationRuntime.InspectPap, (IEqualityComparer<byte[]>)ReferenceEqualityComparer.Instance));
                // The PAPs are parsed off the game thread the prints were read on.
                // A face of the save's name there unlike the one made for it is asked about (FaceLibraryCopy.Plan), as the own folder's is.
                var merged = await Task.Run(() => FaceLibraryCopy.Plan(CopyTargets(current.Bytes, prints),
                    [new FaceCopy(FaceEntry(pack, save.Name, prints), save.Name, copy.Built != null)], resident, save.Replace), token);
                if (merged.Asks.Length > 0)
                {
                    asked = true;
                    break;
                }
                if (merged.Build == null)
                {
                    already++;
                    holding++;
                    continue;
                }
                var built = await BuildFacesAsync(race, merged.Build, Path.Combine(workDirectory, $"c{race:D4}{face}", "library"), token);
                files.Add(new AnimationCommitService.LibraryFile(FacePackPath($"c{race:D4}", face, marker.Pack), built, library.ModDirectory, library.Root,
                    marker, false, current.Current));
                holding++;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
            {
                log.Debug(e, $"All races: {name}'s library file couldn't take the face.");
                none.Add(name);
            }
        }
        if (asked)
        {
            log.Information($"All races {save.Name} into {marker.Name}: other face folders hold another face of that name; asking before writing.");
            return new RaceFaceFiles([], null, 0, false, [save.Name]);
        }
        // Hashed off the game thread the last build may have ended on.
        var writers = await Task.Run(() => AnimationCommitService.SameBytesWriters([.. files.Select(file => file.Bytes)]), token);
        log.Information($"All races {save.Name} into {marker.Name}: {holding} of {plan.Folders.Length - 1} other face folders hold it, {already} had it already; " +
                        $"{files.Count} paths written as {writers.Where((writer, i) => writer == i).Count()} files; " +
                        $"none {(none.Count == 0 ? "0" : $"{none.Count} ({string.Join(", ", none)})")}.");
        return new RaceFaceFiles(files, faces, files.Count, faces.Problem != null || none.Count > 0, []);
    }

    /// <summary>
    /// Where faces copied into <paramref name="target"/> go: the library's folder and marker, whether the copy makes it
    /// (<paramref name="automatic"/> marks a new one as the timelines' own, <see cref="FaceLibraryMod.AutoLibraryName"/>), its file for
    /// <paramref name="race"/>'s face folder <paramref name="face"/>, and that file as the collection gives it when the library has one.
    /// A <paramref name="preview"/> plays the faces from its own mod: a library off in the collection, or one whose file it doesn't
    /// give, counts as having no file instead of being refused.
    /// </summary>
    private async Task<(string ModDirectory, string Root, FaceLibraryMarker Marker, bool Created, string GamePath, AnimationResource? Current,
        byte[]? CurrentBytes)> LibraryTargetAsync(AnimationCapture capture, FaceCopyTarget target, string race, string face, bool automatic,
        bool preview, CancellationToken token)
    {
        string modDirectory, root;
        FaceLibraryMarker marker;
        var created = target.Library == null;
        if (target.Library is { } chosen)
        {
            if (!FaceLibraryMod.TryRead(chosen.ModRoot, out marker) || marker != chosen.Marker)
                throw new IOException("That mod is no longer the expected expression library.");
            (modDirectory, root) = (chosen.ModDirectory, chosen.ModRoot);
        }
        else
        {
            var name = (target.NewName ?? "").Trim();
            if (NewLibraryProblem(name, await InstantEditLibrariesAsync()) is { } problem) throw new InvalidDataException(problem);
            modDirectory = name;
            root = Path.GetFullPath(Path.Combine(await animationMods.AnimationModRootAsync(), name));
            marker = new FaceLibraryMarker(FaceLibraryMod.Version, name, FaceLibraryMod.PackName(name)!, automatic);
        }
        var gamePath = FacePackPath(race, face, marker.Pack);
        var (current, currentBytes) = created ? (null, null) : await LibraryCurrentAsync(capture, modDirectory, root, marker, gamePath, preview, token);
        await CheckLibraryOn(marker.Name, created, current, () => animationMods.ModEnabledAsync(capture.CollectionId, modDirectory), preview);
        return (modDirectory, root, marker, created, gamePath, current, currentBytes);
    }

    /// <summary>
    /// The file an installed library (<paramref name="modDirectory"/> in <paramref name="root"/>) has at <paramref name="gamePath"/>, as
    /// the capture's collection gives it; none when the library doesn't map it. A <paramref name="preview"/> counts a file the
    /// collection doesn't give as none instead of refusing it, as <see cref="LibraryTargetAsync"/> does.
    /// </summary>
    private async Task<(AnimationResource? Current, byte[]? CurrentBytes)> LibraryCurrentAsync(AnimationCapture capture, string modDirectory, string root,
        FaceLibraryMarker marker, string gamePath, bool preview, CancellationToken token)
    {
        AnimationResource? current = null;
        byte[]? currentBytes = null;
        // The library's option files are read off the game thread: an All races save reads them once per face folder.
        var mapped = await Task.Run(() => ModMetadata.AnimationMappedFiles(root, gamePath), token);
        if (mapped.Count > 1) throw new IOException($"{marker.Name} maps this face's file more than once.");
        if (mapped.Count == 1)
        {
            try { (current, currentBytes) = await resources.ReadAsync(capture.CollectionId, gamePath, token); }
            catch (FileNotFoundException) { }
            if (current != null && (!string.Equals(current.ModDirectory, modDirectory, StringComparison.Ordinal) || !AnimationResources.CanReplace(current)))
                (current, currentBytes) = (null, null);
            if (current == null && !preview)
                throw new IOException($"{marker.Name} isn't on in this collection, or another mod overrides its faces. Turn it on first.");
        }
        return (current, currentBytes);
    }

    /// <summary>
    /// Refuses a library that is there but not on in the collection: a save turns on only a library it makes (<paramref name="created"/>),
    /// so one turned off would leave the copied faces unplayed. One whose file the collection gives (<paramref name="current"/>) is on.
    /// A <paramref name="preview"/> is never refused: it plays the faces from its own mod.
    /// </summary>
    internal static async Task CheckLibraryOn(string name, bool created, AnimationResource? current, Func<Task<bool>> enabled, bool preview = false)
    {
        if (!preview && !created && current == null && !await enabled())
            throw new IOException($"{name} isn't on in this collection. Turn it on first.");
    }

    // The expression library Settings chooses for faces from several sets.
    private readonly Func<ExpressionLibrarySetting> expressionLibrary;

    /// <summary>
    /// The pack the expression library Settings chooses plays as: the chosen one, without a choice the automatic one; null while it isn't
    /// installed. Reads the libraries' markers: off the framework thread.
    /// </summary>
    public async Task<string?> ExpressionLibraryPackAsync()
    {
        var libraries = await InstantEditLibrariesAsync().ConfigureAwait(false);
        var library = expressionLibrary() is { ModDirectory.Length: > 0 } chosen
            ? libraries.FirstOrDefault(l => string.Equals(l.ModDirectory, chosen.ModDirectory, StringComparison.OrdinalIgnoreCase))
            : libraries.FirstOrDefault(l => l.Marker.Automatic);
        return library?.Marker.Pack;
    }

    /// <summary>The library timelines copy faces from several sets into (<see cref="ChooseMixedLibrary"/>), with whether a new one is the automatic one.</summary>
    private async Task<(FaceCopyTarget Target, bool Automatic)> MixedLibraryAsync()
    {
        var libraries = await InstantEditLibrariesAsync();
        var modRoot = await animationMods.AnimationModRootAsync();
        return ChooseMixedLibrary(expressionLibrary(), libraries, name => NewLibraryProblem(name, libraries),
            name => Directory.Exists(Path.Combine(modRoot, name)));
    }

    /// <summary>
    /// The library <paramref name="setting"/> chooses for faces from several sets: one of <paramref name="libraries"/>, or a new one
    /// under its name when it says so. Refused when the chosen one isn't installed, or a new name is a taken folder
    /// (<paramref name="folderTaken"/>) or has a <paramref name="newProblem"/>. Without a choice, the automatic library there is,
    /// else a new automatic one under the first free name.
    /// </summary>
    internal static (FaceCopyTarget Target, bool Automatic) ChooseMixedLibrary(ExpressionLibrarySetting? setting, IReadOnlyList<InstantEditLibrary> libraries,
        Func<string, string?> newProblem, Func<string, bool> folderTaken)
    {
        if (setting is { ModDirectory.Length: > 0 } chosen)
        {
            if (libraries.FirstOrDefault(l => string.Equals(l.ModDirectory, chosen.ModDirectory, StringComparison.OrdinalIgnoreCase)) is { } installed)
                return (new FaceCopyTarget(installed, null), false);
            if (!chosen.New)
                throw new IOException($"{FaceLibraryMod.LibraryName(chosen)} isn't installed. Choose another expression library in Settings.");
            if (folderTaken(chosen.ModDirectory))
                throw new IOException($"Another mod already uses the folder {chosen.ModDirectory}. Choose another expression library name in Settings.");
            if (newProblem(chosen.ModDirectory) is { } problem)
                throw new InvalidDataException($"{problem} Choose another expression library name in Settings.");
            return (new FaceCopyTarget(null, chosen.ModDirectory), false);
        }
        if (libraries.FirstOrDefault(l => l.Marker.Automatic) is { } auto)
            return (new FaceCopyTarget(auto, null), true);
        for (var n = 1; n < 10; n++)
        {
            var name = n == 1 ? FaceLibraryMod.AutoLibraryName : $"{FaceLibraryMod.AutoLibraryName} {n}";
            if (newProblem(name) == null && !folderTaken(name))
                return (new FaceCopyTarget(null, name), true);
        }
        throw new IOException($"No available name for {FaceLibraryMod.AutoLibraryName}.");
    }

    /// <summary>A face, blink or lip shape's entry in <paramref name="pap"/> by its motion name, with its binding's fingerprint.</summary>
    private static FaceCopyEntry FaceEntry(byte[] pap, string motion, IReadOnlyDictionary<byte[], ImmutableDictionary<int, string>> prints)
    {
        var entries = new AnimationPap(pap).Entries;
        var found = Enumerable.Range(0, entries.Length).Where(i => entries[i].Name == motion && entries[i].Type is 17 or 18 or 19).ToArray();
        if (found.Length != 1) throw new InvalidDataException(found.Length == 0 ? $"{motion} is not in that file." : $"That file contains {motion} more than once.");
        var print = prints[pap].GetValueOrDefault(entries[found[0]].Binding, "");
        if (print.Length == 0) throw new InvalidDataException($"{motion} could not be read.");
        return new FaceCopyEntry(motion, found[0], print, pap);
    }

    /// <summary>The faces a library's file holds, each name once; none without a file.</summary>
    private static List<FaceCopyEntry> HeldEntries(byte[]? pap, IReadOnlyDictionary<byte[], ImmutableDictionary<int, string>> prints)
    {
        var held = new List<FaceCopyEntry>();
        if (pap == null)
            return held;
        var entries = new AnimationPap(pap).Entries;
        for (var i = 0; i < entries.Length; i++)
            if (entries[i].Type is 17 or 18 or 19 && entries[i].Name.Length > 0 && held.All(h => h.Name != entries[i].Name))
                held.Add(new FaceCopyEntry(entries[i].Name, i,
                    prints[pap].GetValueOrDefault(entries[i].Binding) is { Length: > 0 } print ? print : $"unread:{i}", pap));
        return held;
    }

    /// <summary>
    /// <see cref="HeldEntries"/> for copying faces in: an entry that plays another motion than its own
    /// (<see cref="FacePapBuilder.PlaysOther"/>) never counts as the face a copy brings, so a copy of its name replaces it
    /// once asked, and no copy is used from it.
    /// </summary>
    private static List<FaceCopyEntry> CopyTargets(byte[]? pap, IReadOnlyDictionary<byte[], ImmutableDictionary<int, string>> prints)
    {
        var held = HeldEntries(pap, prints);
        if (pap == null)
            return held;
        var file = new AnimationPap(pap);
        return held.Select(h => FacePapBuilder.PlaysOther(file, h.EntryIndex) ? h with { Fingerprint = $"plays-other:{h.EntryIndex}" } : h).ToList();
    }

    /// <summary>
    /// A timeline whose faces come from several sets (<see cref="MixedFaces"/>), for <paramref name="race"/>'s face folder
    /// <paramref name="face"/>: every face from a set copied into the library Settings chooses (<see cref="ChooseMixedLibrary"/>),
    /// one it holds already used from there, a name it has for another motion taken as name_2; the document then plays them all
    /// from it. Lips made from sounds (<paramref name="lips"/>, whose document <paramref name="document"/> is) go in too, and then
    /// every face from a set does, even from one set. Null when the faces come from one set and there are no such lips. Nothing is
    /// written: a save commits <see cref="MixedFacesBuild.Library"/>, a <paramref name="preview"/> plays it from its own mod, so the
    /// library needn't be on in the collection. With <paramref name="intoMod"/> they go into that mod's pack instead
    /// (<see cref="MixedFacesBuild.PackFiles"/>), merged with the file the collection gives from that mod, without the old lips it drops, and
    /// so do faces from one set that is one of your Instant Edit libraries (<see cref="MixedFaces.Copies"/>); with only old lips to drop (no
    /// lips, one set that stays) the pack loses them and the document stays as it is.
    /// </summary>
    private async Task<MixedFacesBuild?> MixFacesAsync(AnimationCapture capture, string race, string face, TimelineDocument document,
        string workDirectory, bool preview, CancellationToken token, LipSyncBuild? lips = null, ModPackTarget? intoMod = null)
    {
        if (!ushort.TryParse(race.AsSpan(1), out var modelId) || race.Length != 5 || race[0] != 'c' ||
            face.Length != 5 || face[0] != 'f' || !ushort.TryParse(face.AsSpan(1), out _))
            return lips == null ? null : throw new InvalidDataException("Lip sync requires a single race and face.");
        var folder = $"chara/human/{race}/animation/{face}/";
        var resident = await ResidentMotionsAsync(capture.CollectionId, folder + "resident/face.pap", token);
        // Without the faces it always has, the copy can't tell which to leave out; saving without it would lose the other set's faces.
        if (resident.Count == 0)
            return lips == null && (document.Events.IsDefault || !document.Events.Any(ev => !string.IsNullOrEmpty(ev.Pack))) ? null
                : throw new IOException("Your character's face files could not be read.");
        var needs = MixedFaces.Needs(document, resident);
        var drop = DropsFor(intoMod, lips == null ? [] : lips.Records.Select(lip => lip.Name));
        var dropOnly = !await CopiesFacesAsync(capture.CollectionId, race, face, needs, intoMod != null) && lips == null;
        if (dropOnly && drop.Count == 0)
            return null;
        native.EnsureAvailable();
        Status = "Copying the faces";
        string modDirectory, root, name, pack, gamePath;
        FaceLibraryMarker? marker = null;
        var created = false;
        AnimationResource? current;
        byte[]? currentBytes;
        if (intoMod is { } into)
        {
            (modDirectory, root, name, pack) = (into.ModDirectory, into.ModRoot, ThisModName, into.Pack);
            gamePath = FacePackPath(race, face, pack);
            (current, currentBytes) = await ModPackCurrentAsync(capture, into, gamePath, token);
        }
        else
        {
            var (target, automatic) = await MixedLibraryAsync();
            FaceLibraryMarker library;
            (modDirectory, root, library, created, gamePath, current, currentBytes) =
                await LibraryTargetAsync(capture, target, race, face, automatic, preview, token);
            (marker, name, pack) = (library, library.Name, library.Pack);
        }
        if (dropOnly)
        {
            // The old lips leave the pack; the timeline plays it, or another set, as it is. A pack they would leave empty stays.
            if (currentBytes == null)
                return null;
            var unread = new Dictionary<byte[], ImmutableDictionary<int, string>>((IEqualityComparer<byte[]>)ReferenceEqualityComparer.Instance)
                { [currentBytes] = ImmutableDictionary<int, string>.Empty };
            if (LipLibraryMerge.Build(null, HeldEntries(currentBytes, unread), [], drop) is not { Count: > 0 } kept)
                return null;
            return new MixedFacesBuild(document, null, name, 0, [], LibraryRoot: root,
                PackFiles: [(gamePath, await BuildFacesAsync(modelId, kept, workDirectory, token))]);
        }

        var reads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var needed in needs.Faces)
        {
            token.ThrowIfCancellationRequested();
            var path = FacePackPath(race, face, needed.Set);
            if (!AnimationDependencies.SafeGamePath(path))
                throw new InvalidDataException($"'{needed.Set}' is not a valid face pack name.");
            if (!reads.ContainsKey(path))
            {
                try { reads[path] = (await resources.ReadAsync(capture.CollectionId, path, token)).Bytes; }
                catch (FileNotFoundException) { throw new IOException($"Your character has no {needed.Set} expressions. Turn on the mod that adds them."); }
            }
        }
        // Each lip carries its bake's fingerprint: its whole face.pap isn't read again.
        var files = reads.Values.Append(currentBytes).OfType<byte[]>().Distinct<byte[]>(ReferenceEqualityComparer.Instance).ToList();
        var prints = await framework.RunOnFrameworkThread(() =>
            files.ToDictionary(bytes => bytes, AnimationRuntime.InspectPap, (IEqualityComparer<byte[]>)ReferenceEqualityComparer.Instance));
        var copies = needs.Faces.Select(needed =>
            new FaceCopy(FaceEntry(reads[FacePackPath(race, face, needed.Set)], needed.Motion, prints), needed.Motion)).ToList();
        var held = CopyTargets(currentBytes, prints);
        // Lips alone copy no face: the library takes only their clips.
        var plan = copies.Count > 0 ? FaceLibraryCopy.PlanRenaming(held, copies, resident) : new FaceCopyPlan(null, [], [], [], [], []);

        var names = new Dictionary<(string Motion, string Set), string>();
        var renamed = ImmutableArray.CreateBuilder<(string From, string To)>();
        for (var i = 0; i < needs.Faces.Length; i++)
        {
            var needed = needs.Faces[i];
            names[(needed.Motion, needed.Set.ToLowerInvariant())] = plan.Names[i];
            if (plan.Names[i] != needed.Motion) renamed.Add((needed.Motion, plan.Names[i]));
        }
        var mixed = MixedFaces.Into(document, pack, names, resident);
        // A lip clip's name says only which audio and Mouth open made it: the library's clip by that name is the same clip
        // when its fingerprint matches this face's bake, and is replaced in place when it doesn't.
        var build = lips == null && drop.Count == 0 ? plan.Build?.ToList() : LipLibraryMerge.Build(plan.Build, held, lips == null ? [] : lips.Entries, drop);
        var records = lips?.Records ?? [];
        if (build == null)
        {
            // The library holds them all already: the timeline only has to load it.
            if (current == null) throw new IOException(intoMod != null ? ModFacePackMeta.RefuseOff : $"{name} isn't on in this collection. Turn it on first.");
            return new MixedFacesBuild(mixed, null, name, 0, renamed.ToImmutable(), gamePath, root, records);
        }
        var built = await BuildFacesAsync(modelId, build, workDirectory, token);
        if (intoMod != null)
            return new MixedFacesBuild(mixed, null, name, plan.Added.Length, renamed.ToImmutable(), LibraryRoot: root, LipRecords: records,
                PackFiles: [(gamePath, built)]);
        return new MixedFacesBuild(mixed, new AnimationCommitService.LibraryFile(gamePath, built, modDirectory, root, marker!, created, current, Mixed: true),
            name, plan.Added.Length, renamed.ToImmutable(), LibraryRoot: root, LipRecords: records);
    }

    /// <summary>A face folder's library or pack file built from <paramref name="build"/>, checked to hold its faces in that order.</summary>
    private async Task<byte[]> BuildFacesAsync(ushort modelId, IReadOnlyList<(byte[] Pap, int EntryIndex, string Name)> build, string workDirectory,
        CancellationToken token)
    {
        var mergeDirectory = Path.Combine(workDirectory, "faces");
        Directory.CreateDirectory(mergeDirectory);
        var built = await FacePapBuilder.BuildAsync(framework, modelId, new AnimationPap(build[0].Pap).ModelType, build, mergeDirectory, token);
        if (!new AnimationPap(built).Entries.Select(e => e.Name).SequenceEqual(build.Select(b => b.Name)))
            throw new InvalidDataException("The built library file did not match the expected faces.");
        return built;
    }

    /// <summary>What texts call the saved mod when the copied faces go into it (<see cref="ModPackTarget"/>).</summary>
    internal const string ThisModName = "this mod";

    private static readonly IReadOnlySet<string> NoDrops = new HashSet<string>(StringComparer.Ordinal);

    /// <summary><paramref name="intoMod"/>'s old lips to leave out of the pack, without those the save plays (<paramref name="playing"/>).</summary>
    internal static IReadOnlySet<string> DropsFor(ModPackTarget? intoMod, IEnumerable<string> playing) =>
        intoMod is not { DropLips.Count: > 0 } into ? NoDrops : into.DropLips.Except(playing, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The pack file at <paramref name="gamePath"/> as the collection gives it from <paramref name="into"/>'s mod; none when another mod, the game
    /// or nothing gives it. While the mod is off in the collection (<see cref="ModPackTarget.Unplayed"/>), a file the collection doesn't give
    /// from the mod is the one its group maps there.
    /// </summary>
    private async Task<(AnimationResource? Current, byte[]? Bytes)> ModPackCurrentAsync(AnimationCapture capture, ModPackTarget into, string gamePath,
        CancellationToken token)
    {
        try
        {
            var (resource, bytes) = await resources.ReadAsync(capture.CollectionId, gamePath, token);
            if (string.Equals(resource.ModDirectory, into.ModDirectory, StringComparison.Ordinal) && AnimationResources.CanReplace(resource))
                return (resource, bytes);
        }
        catch (FileNotFoundException)
        {
        }
        if (into.Unplayed is { } unplayed)
        {
            if (unplayed.FirstOrDefault(pair => ModPaths.SameGamePath(pair.Key, gamePath)).Value is not { } relative)
                return (null, null);
            relative = relative.Trim().Replace('\\', '/').TrimStart('/');
            var file = Path.GetFullPath(Path.Combine(into.ModRoot, relative));
            if (!PathRules.IsPathWithin(file, into.ModRoot) || !File.Exists(file))
                return (null, null);
            var bytes = await File.ReadAllBytesAsync(file, token);
            return (new AnimationResource(gamePath, file, AnimationPap.Hash(bytes), into.ModDirectory, into.ModRoot, relative), bytes);
        }
        return (null, null);
    }

    /// <summary>Where the collection gives <paramref name="gamePath"/> from: a mod and its file there, or null (the game, a swap, nothing). A <paramref name="preview"/> takes a file it can't read as none.</summary>
    private async Task<PackSource?> PackSourceAsync(Guid collection, string gamePath, bool preview, CancellationToken token)
    {
        try
        {
            var (resource, _) = await resources.ReadAsync(collection, gamePath, token);
            return resource is { ModDirectory: { } mod, RelativePath: { } relative } ? new PackSource(mod, relative) : null;
        }
        catch (Exception e) when (e is FileNotFoundException || preview && e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a save with Expressions to This mod copies <paramref name="document"/>'s faces into the mod for <paramref name="race"/>'s face folder
    /// <paramref name="face"/> (<see cref="MixedFaces.Copies"/>): faces from several sets, or from one of your Instant Edit libraries; and whether
    /// only for that (OwnOnly: one set, which is one of your libraries).
    /// </summary>
    private async Task<(bool Copies, bool OwnOnly)> FacesCopyIntoModAsync(Guid collection, string race, string face, TimelineDocument document,
        CancellationToken token)
    {
        if (document.Events.IsDefault || !document.Events.Any(ev => ev.Lane is TimelineLane.Expression or TimelineLane.LipSync))
            return (false, false);
        // Without an event from a set of its own every face is from the timeline's set: it is asked whether that is one of your libraries
        // before the resident faces are read.
        var oneSet = !document.Events.Any(ev => !string.IsNullOrEmpty(ev.Pack));
        if (oneSet && (string.IsNullOrEmpty(document.FacePack) || !await OwnLibraryPackAsync(collection, race, face, document.FacePack)))
            return (false, false);
        var needs = MixedFaces.Needs(document, await ResidentMotionsAsync(collection, $"chara/human/{race}/animation/{face}/resident/face.pap", token));
        var copies = oneSet ? MixedFaces.Copies(needs, true, true) : await CopiesFacesAsync(collection, race, face, needs, true);
        return (copies, copies && !needs.Mixed);
    }

    /// <summary>
    /// For the save popup, off the framework thread: which of <paramref name="sets"/> (the face sets a timeline names) <paramref name="source"/>'s
    /// collection gives for <paramref name="race"/>'s face folder <paramref name="face"/> from one of your Instant Edit libraries, as a save reads
    /// them (<see cref="OwnLibraryPackAsync"/>); and whether a save in place, or into a new option of <paramref name="optionMod"/>, leaves them
    /// there instead (<see cref="FacesGroupOffAsync"/>).
    /// </summary>
    public async Task<OwnLibraryFaces> OwnLibraryFacesAsync(AnimationTimelineSource source, string race, string face, IReadOnlyCollection<string> sets,
        string? optionMod)
    {
        var collection = source.Capture.CollectionId;
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var set in sets.Distinct(StringComparer.OrdinalIgnoreCase))
            if (await OwnLibraryPackAsync(collection, race, face, set))
                own.Add(set);
        if (own.Count == 0)
            return new(own, false, optionMod, false);
        var inPlaceOff = AnimationResources.CanReplace(source.Resource) && source.Resource.ModDirectory is { } mod && await FacesGroupOffAsync(collection, mod, true);
        var optionOff = optionMod != null && await FacesGroupOffAsync(collection, optionMod, false);
        return new(own, inPlaceOff, optionMod, optionOff);
    }

    /// <summary>
    /// Whether a save putting faces into <paramref name="mod"/>'s pack finds its Expressions and lip sync group Off where <paramref name="collection"/>
    /// plays (<see cref="FacesOff"/>), as <see cref="ModPackTargetAsync"/> judges it: in place the mod plays, a new option's mod when it is on there.
    /// A meta.json that can't be read says no: the save reads it again.
    /// </summary>
    private async Task<bool> FacesGroupOffAsync(Guid collection, string mod, bool inPlace)
    {
        if (!ModPaths.IsSafeModName(mod))
            return false;
        var root = Path.GetFullPath(Path.Combine(await animationMods.AnimationModRootAsync(), mod));
        JsonObject meta;
        try
        {
            meta = await Task.Run(() =>
            {
                lock (Studio.Services.Project.ModFiles.Gate)
                    return ModMetadata.LoadV4ModMetadata(root);
            });
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
        var modOn = inPlace || await animationMods.ModPlaysAsync(collection, mod);
        var files = ModFacePackMeta.PackFiles(meta);
        var given = modOn && files.Count > 0 ? await GroupPackGivenAsync(collection, root, files) : null;
        return FacesOff(meta, modOn, path => given != null && ModPaths.SameGamePath(path, given));
    }

    /// <summary>
    /// The game path of the first pack of the mod's Expressions and lip sync group (<paramref name="groupFiles"/>, game path to file in
    /// <paramref name="root"/>) that <paramref name="collection"/> gives from that file, any face folder's; null for none (the group is Off there).
    /// </summary>
    private async Task<string?> GroupPackGivenAsync(Guid collection, string root, IReadOnlyDictionary<string, string> groupFiles)
    {
        foreach (var (path, relative) in groupFiles)
        {
            var file = Path.GetFullPath(Path.Combine(root, relative.Trim().Replace('\\', '/').TrimStart('/')));
            var resolved = await animationMods.ResolveAnimationPathAsync(collection, path);
            if (Path.IsPathFullyQualified(resolved) && PathRules.SamePhysicalPath(Path.GetFullPath(resolved), file))
                return path;
        }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="needs"/>' faces are copied (<see cref="MixedFaces.Copies"/>, into the saved mod with <paramref name="intoMod"/>): faces
    /// from one set count as from your library by <see cref="OwnLibraryPackAsync"/>.
    /// </summary>
    private async Task<bool> CopiesFacesAsync(Guid collection, string race, string face, MixedFaceNeeds needs, bool intoMod) =>
        MixedFaces.Copies(needs, intoMod, !needs.Mixed && intoMod && MixedFaces.OnlySet(needs) is { } set && await OwnLibraryPackAsync(collection, race, face, set));

    /// <summary>
    /// Whether the collection gives <paramref name="set"/>'s pack for <paramref name="race"/>'s face folder <paramref name="face"/> from one of your
    /// Instant Edit libraries (<see cref="FaceLibraryMod.PlaysAs"/>). The game's own pack, another mod's and a pack nothing gives aren't.
    /// </summary>
    private async Task<bool> OwnLibraryPackAsync(Guid collection, string race, string face, string set)
    {
        var path = FacePackPath(race, face, set);
        if (!AnimationDependencies.SafeGamePath(path))
            return false;
        var root = await resources.ModRootAsync(collection, path);
        return await Task.Run(() => FaceLibraryMod.PlaysAs(root, set));
    }

    /// <summary>
    /// Where a save (or a <paramref name="preview"/>) with Expressions to on This mod puts the copied faces and lips for <paramref name="folder"/>
    /// (<see cref="ModPackFor"/>): the new mod for New mod, the option's mod for New option (a preview's: the clip's), the edited file's mod in
    /// place. <paramref name="copies"/> says whether it copies faces or has lips from sounds; without, in place still gets a target when the mod's
    /// lip records name old lips of <paramref name="timelines"/> (the files the save writes) that it no longer plays (<paramref name="playing"/>
    /// are the lips it does): they leave the pack. Also the mod's lip records as read, false when they couldn't be read (then nothing is
    /// dropped and the save writes no records), and whether the save's records join those the mod has for its timelines instead of replacing
    /// them: a New option, or a timeline the mod maps from several files (options sharing a game path, whose records can't be told apart; in
    /// place nothing is dropped then either). Refused while the mod's group is Off (<see cref="ModPackChoice"/>), except when the faces are copied
    /// only because they come from one of your libraries (<paramref name="ownOnly"/>) and no old lips leave the pack: then there is no target,
    /// and they play from that library as before.
    /// </summary>
    private async Task<(ModPackTarget? Target, bool RecordsRead, ImmutableArray<ModLipRecord> Held, bool MergeRecords)> ModPackTargetAsync(AnimationTimelineSource source,
        AnimationDestination d, string modName, AnimationOptionTarget? option, (string Race, string Face) folder, string? timelinePack,
        IReadOnlyCollection<string> timelines, IEnumerable<string> playing, bool copies, bool preview, CancellationToken token, bool ownOnly = false)
    {
        var fromMod = AnimationResources.CanReplace(source.Resource);
        // A preview plays what the save would write; one into a new mod, or of a clip from no mod, plays a new pack.
        if (preview && (d is not (AnimationDestination.InPlace or AnimationDestination.NewOption) || !fromMod))
            d = AnimationDestination.NewMod;
        string mod, root;
        if (d == AnimationDestination.NewMod)
            (mod, root) = (modName, "");
        else if (d == AnimationDestination.NewOption && !preview)
        {
            mod = option?.ModDirectory ?? throw new InvalidDataException("No target option was specified.");
            if (!ModPaths.IsSafeModName(mod)) throw new InvalidDataException("Invalid animation recovery target.");
            root = Path.GetFullPath(Path.Combine(await animationMods.AnimationModRootAsync(), mod));
        }
        else if (fromMod)
            (mod, root) = (source.Resource.ModDirectory!, source.Resource.ModRoot!);
        else
            throw new InvalidDataException("This clip isn't from a mod.");
        JsonObject? meta = null;
        if (d != AnimationDestination.NewMod)
        {
            try
            {
                meta = await Task.Run(() =>
                {
                    lock (Studio.Services.Project.ModFiles.Gate)
                        return ModMetadata.LoadV4ModMetadata(root);
                }, token);
            }
            catch (Exception e) when (preview && e is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        ImmutableArray<ModLipRecord> held = [];
        var read = true;
        if (!preview && d != AnimationDestination.NewMod)
            (read, held) = await Task.Run(() => (ModLipRecords.TryRead(root, out var records), records), token);
        if (!read)
            log.Warning($"Could not read the lip sync records of {mod}: its old lips stay and its records are left as they are.");
        var shared = d == AnimationDestination.InPlace && meta != null && timelines.Any(timeline => ModFacePackMeta.SharedGamePath(meta, timeline));
        var merge = d == AnimationDestination.NewOption || shared;
        var drop = d == AnimationDestination.InPlace && read && !shared ? ModLipRecords.Drops(held, timelines, playing.ToHashSet(StringComparer.Ordinal)) : NoDrops;
        if (!copies && drop.Count == 0)
            return (null, read, held, merge);
        var collection = source.Capture.CollectionId;
        // A mod off in the collection is turned on by the save: its group's setting there says nothing, and its pack is read from its folder.
        // In place the mod gives the edited file, so it plays there; temporary settings count.
        var modOn = preview || d is AnimationDestination.NewMod or AnimationDestination.InPlace || await animationMods.ModPlaysAsync(collection, mod);
        IReadOnlyDictionary<string, string> groupFiles = meta == null ? new Dictionary<string, string>() : ModFacePackMeta.PackFiles(meta);
        // Where the collection gives the timeline's pack for this face: the mod's own when from a file of this mod the group doesn't map.
        var (race, face) = folder;
        var given = new Dictionary<string, PackSource?>(StringComparer.OrdinalIgnoreCase);
        if (d == AnimationDestination.InPlace && !string.IsNullOrEmpty(timelinePack) && TmbFile.IsSafePackName(timelinePack))
            given[FacePackPath(race, face, timelinePack)] = await PackSourceAsync(collection, FacePackPath(race, face, timelinePack), preview, token);
        // The group is on where the actor plays when one of the files its On option maps, any face folder's, plays there.
        if (modOn && !preview && await GroupPackGivenAsync(collection, root, groupFiles) is { } givenPath)
            given[givenPath] = new PackSource(mod, groupFiles[givenPath]);
        var taken = (await InstantEditLibrariesAsync()).Select(l => l.Marker.Pack).Concat(FaceLibraries.Libraries.Select(l => l.Pack))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (chosen, own, off) = ModPackChoice(d, meta, mod, race, face, timelinePack, path => given.GetValueOrDefault(path),
            () => ModFacePackMeta.NewPack(pack => taken.Contains(pack) || GamePackAnywhere(pack), () => (uint)Random.Shared.NextInt64(1L << 32)), preview, modOn);
        if (off)
        {
            // Faces from one of your libraries alone, with no old lips to drop, stay in that library while the group is Off (review ruling 2026-12-10).
            if (ownOnly && drop.Count == 0)
                return (null, read, held, merge);
            throw new InvalidOperationException(ModFacePackMeta.RefuseOff);
        }
        return (new ModPackTarget(mod, root, chosen, own, drop, modOn || own ? null : groupFiles), read, held, merge);
    }

    /// <summary>
    /// The pack a save into the mod <paramref name="modDirectory"/> (<paramref name="meta"/> as it is now, null for a new mod) writes for
    /// <paramref name="race"/>'s face folder <paramref name="face"/>, and whether it is the mod's own (<see cref="ModFacePackMeta.Choose"/>).
    /// <paramref name="given"/> says where the collection gives a game path from: in place the timeline's pack (<paramref name="timelinePack"/>) is
    /// the mod's own when it comes from a file of this mod the group doesn't map. Refused (<see cref="ModFacePackMeta.RefuseOff"/>) for the group's
    /// or a new pack while the group has no On option, or maps packs and the collection gives none of them, for any face folder, from the
    /// group's own file (the group is Off where the actor plays); a <paramref name="preview"/> never is, nor a save into a mod off in the
    /// collection (not <paramref name="modOn"/>), which the save turns on with its group as it is.
    /// </summary>
    internal static (string Pack, bool OwnPack) ModPackFor(AnimationDestination d, JsonObject? meta, string modDirectory, string race, string face,
        string? timelinePack, Func<string, PackSource?> given, Func<string> newPack, bool preview = false, bool modOn = true)
    {
        var (pack, own, off) = ModPackChoice(d, meta, modDirectory, race, face, timelinePack, given, newPack, preview, modOn);
        return off ? throw new InvalidOperationException(ModFacePackMeta.RefuseOff) : (pack, own);
    }

    /// <summary>
    /// <see cref="ModPackFor"/>'s pack, with whether it is refused (Off: <see cref="FacesOff"/>, for a pack that isn't the mod's own and not a
    /// <paramref name="preview"/>) instead of throwing.
    /// </summary>
    internal static (string Pack, bool OwnPack, bool Off) ModPackChoice(AnimationDestination d, JsonObject? meta, string modDirectory, string race, string face,
        string? timelinePack, Func<string, PackSource?> given, Func<string> newPack, bool preview = false, bool modOn = true)
    {
        IReadOnlyDictionary<string, string> mapped = meta == null ? new Dictionary<string, string>() : ModFacePackMeta.PackFiles(meta);
        bool FromMod(PackSource? from) => from != null && string.Equals(from.ModDirectory, modDirectory, StringComparison.Ordinal);
        bool FromGroup(string path, PackSource? from) => FromMod(from) &&
            mapped.FirstOrDefault(pair => ModPaths.SameGamePath(pair.Key, path)).Value is { } relative && SameModFile(relative, from!.RelativePath);
        var timelinePath = d == AnimationDestination.InPlace && !string.IsNullOrEmpty(timelinePack) && TmbFile.IsSafePackName(timelinePack)
            ? FacePackPath(race, face, timelinePack) : null;
        var modsOwn = timelinePath != null && given(timelinePath) is var source && FromMod(source) && !FromGroup(timelinePath, source);
        var (pack, own) = ModFacePackMeta.Choose(d, meta, timelinePack, modsOwn, newPack);
        return (pack, own, !preview && !own && FacesOff(meta, modOn, key => FromGroup(key, given(key))));

        static bool SameModFile(string a, string b) =>
            string.Equals(a.Trim().Replace('\\', '/').TrimStart('/'), b.Trim().Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a mod's Expressions and lip sync group (in <paramref name="meta"/>; null for a new mod, which has none) is Off for a save putting
    /// faces into its pack: it has no On option, or the mod plays where the actor does (<paramref name="modOn"/>) and the group maps packs none
    /// of which the collection gives from the group's own file (<paramref name="fromGroup"/>, by game path).
    /// </summary>
    internal static bool FacesOff(JsonObject? meta, bool modOn, Func<string, bool> fromGroup) =>
        meta != null && (ModFacePackMeta.OnMissing(meta) || modOn && ModFacePackMeta.PackFiles(meta) is { Count: > 0 } mapped && !mapped.Keys.Any(fromGroup));

    /// <summary>
    /// Where each of a save's pack files goes: into its outputs, written over where the mod maps it as the edited file is, when the pack is the
    /// mod's own (<paramref name="ownPack"/>) and the mod gives that file itself (<paramref name="modsOwn"/>); else into the Expressions and lip sync group.
    /// </summary>
    internal static (List<(string GamePath, byte[] Bytes)> Outputs, List<(string GamePath, byte[] Bytes)> Group) RoutePacks(
        ImmutableArray<(string GamePath, byte[] Bytes)> files, bool ownPack, Func<string, bool> modsOwn)
    {
        var (outputs, group) = (new List<(string, byte[])>(), new List<(string, byte[])>());
        foreach (var file in files)
            (ownPack && modsOwn(file.GamePath) ? outputs : group).Add(file);
        return (outputs, group);
    }

    /// <summary>The note a save of a mixed timeline adds: how many faces went into the library, and those that took another name.</summary>
    internal static string MixedMessage(MixedFacesBuild mixed)
    {
        var renamed = string.Join(", ", mixed.Renamed.Select(r => $"{r.From} as {r.To}"));
        if (mixed.Copied == 0)
            return renamed.Length == 0 ? "" : $" Faces from {mixed.LibraryName}: {renamed}.";
        return (mixed.Copied == 1 ? $" 1 face copied to {mixed.LibraryName}" : $" {mixed.Copied} faces copied to {mixed.LibraryName}") +
               (renamed.Length == 0 ? "." : ", " + renamed + ".");
    }

    /// <summary><paramref name="frames"/> with each renamed copy's length under its new name too, so a moving face keeps its length.</summary>
    internal static IReadOnlyDictionary<string, int>? RenamedFrames(IReadOnlyDictionary<string, int>? frames, ImmutableArray<(string From, string To)> renamed)
    {
        if (frames == null || renamed.IsDefaultOrEmpty || !renamed.Any(r => frames.ContainsKey(r.From)))
            return frames;
        var result = frames.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        foreach (var (from, to) in renamed)
            if (frames.TryGetValue(from, out var length))
                result[to] = length;
        return result;
    }

    /// <summary>The motions a face always has loaded, from its resident face.pap as the collection gives it; none when it can't be read.</summary>
    private async Task<IReadOnlySet<string>> ResidentMotionsAsync(Guid collection, string gamePath, CancellationToken token)
    {
        try
        {
            var (_, bytes) = await resources.ReadAsync(collection, gamePath, token);
            return new AnimationPap(bytes).Entries.Select(e => e.Name).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }
}
