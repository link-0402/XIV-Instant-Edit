using System.Collections.Immutable;
using System.Text.Json;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.CharacterSend;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Physics;

namespace InstantEdit.Services.Skeletons;

/// <summary>A model's game skeleton, or why there is none.</summary>
internal sealed record ModelSkeletonResult(ModelSkeleton? Skeleton, string? Problem);

/// <summary>
/// Finds the game skeleton a model is bound to, for the armature Blender builds: the live skeleton
/// of the on-screen character the model belongs to, when the character is of the model's race, else
/// the skeleton files the game would load for it: the race's body and the face, hair, headgear or top
/// skeleton its EST table picks, each resolved through the character's Penumbra collection, so
/// skeleton mods apply. A custom hair skeleton an export made comes with its hair rig, read from the
/// hair physics beside it and the chain kinds <paramref name="hairSkeletons"/> recorded.
/// </summary>
internal sealed class ModelSkeletonResolver(PenumbraIpc penumbra, AnimationModService animationMods, IDataManager data, IFramework framework,
    IObjectTable objects, IPluginLog log, HairSkeletonStore? hairSkeletons = null)
{
    private const int MaximumPartials = 16;
    private const int MaximumCachedSkeletons = 64;
    private readonly object sync = new();
    private readonly Dictionary<string, SkeletonDescription> descriptions = new(StringComparer.Ordinal);
    private readonly Dictionary<EstSlot, EstTable> estTables = [];

    /// <summary>
    /// The skeleton of the model at <paramref name="modelPath"/> (a game path or file name), for the
    /// game object at <paramref name="objectIndex"/>, whose collection and EST edits apply. With the
    /// object's address, its live skeleton is used when it can be.
    /// </summary>
    public async Task<ModelSkeletonResult> ResolveAsync(string modelPath, int objectIndex, nint characterAddress,
        CancellationToken token)
    {
        var key = ModelSkeletonPaths.Parse(modelPath);
        if (key == null) return new(null, "No game skeleton is known for this kind of model.");
        var warnings = new List<string>();
        try
        {
            if (characterAddress != 0 && key.Human)
            {
                var live = await framework.RunOnFrameworkThread(() => ReadCharacter(key.GenderRace, objectIndex, characterAddress, warnings));
                if (live != null) return new(await WithHairRigAsync(live, objectIndex, token), null);
                warnings.Clear();
            }
            return new(await ReadFilesAsync(key, objectIndex, warnings, token), null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            log.Warning(e, $"Could not read the game skeleton of {modelPath}.");
            return new(null, $"The game skeleton could not be read: {e.Message}");
        }
    }

    /// <summary>
    /// The whole skeleton of the human character at <paramref name="objectIndex"/>, for one armature
    /// that every model the character shows binds to: all of its partial skeletons (body, face,
    /// hair, headgear and top) read live and merged by bone name. When the live skeleton can't be
    /// read, the race's body skeleton from the files, with a warning.
    /// </summary>
    public async Task<ModelSkeletonResult> ResolveCharacterAsync(int objectIndex, nint characterAddress, CancellationToken token)
    {
        var warnings = new List<string>();
        try
        {
            var live = await framework.RunOnFrameworkThread(() => ReadCharacter(null, objectIndex, characterAddress, warnings));
            if (live != null) return new(await WithHairRigAsync(live, objectIndex, token), null);
            var race = await framework.RunOnFrameworkThread(() => CharacterRace(objectIndex, characterAddress));
            if (race is null) return new(null, "The character has no human skeleton to read.");
            warnings.Clear();
            warnings.Add("The live skeleton couldn't be read, so the armature has the body's bones only.");
            return new(await ReadFilesAsync(new ModelSkeletonKey($"c{race:D4}", 'b', 1, ""), objectIndex, warnings, token), null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            log.Warning(e, "Could not read the character's game skeleton.");
            return new(null, $"The game skeleton could not be read: {e.Message}");
        }
    }

    /// <summary>The skeleton of a model file for the local player's collection, from the skeleton files.</summary>
    public async Task<ModelSkeletonResult> ResolveForPlayerAsync(string modelPath, CancellationToken token)
    {
        var objectIndex = await framework.RunOnFrameworkThread(() => objects.LocalPlayer is { } player ? player.ObjectIndex : -1);
        return await ResolveAsync(modelPath, objectIndex, 0, token);
    }

    /// <summary>
    /// What reshapes other races' models for the human character at <paramref name="objectIndex"/>,
    /// as the game does when it wears them: the character's race and the <c>human.pbd</c> its
    /// collection loads, so skeleton mods' deformers apply. With the object's address, only that
    /// character counts. A problem instead when it isn't a human character or the file can't be read.
    /// </summary>
    public async Task<(RacialScalingSource? Source, string? Problem)> RacialScalingAsync(int objectIndex, nint characterAddress,
        CancellationToken token)
    {
        var race = await framework.RunOnFrameworkThread(() => CharacterRace(objectIndex, characterAddress));
        if (race is null)
            return (null, "the character has no human race to scale for");
        try
        {
            var collection = objectIndex is >= 0 and <= ushort.MaxValue ? await penumbra.GetCollectionTargetAsync(objectIndex) : null;
            return (new RacialScalingSource(race.Value, await ReadAsync(collection?.Id, RacialDeformer.GamePath, token)), null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            log.Warning(e, "Could not read the racial deformer file.");
            return (null, $"the racial deformer file could not be read: {e.Message}");
        }
    }

    /// <summary>
    /// The deformer that reshapes a model of <paramref name="modelRace"/> for <paramref name="race"/>
    /// (the local player's race when null), from the <c>human.pbd</c> the local player's collection
    /// loads, so skeleton mods' deformers apply. The game's file without a local player. Races on
    /// other branches of the race tree go through the race both descend from, as TexTools converts
    /// them. A problem instead when the race is unknown or the file can't reshape the model's race for it.
    /// </summary>
    public async Task<(RacialDeformer? Deformer, ushort Race, string? Problem)> RacialDeformerForPlayerAsync(ushort modelRace, ushort? race,
        CancellationToken token)
    {
        var objectIndex = await framework.RunOnFrameworkThread(() => objects.LocalPlayer is { } player ? player.ObjectIndex : -1);
        if (race is null)
        {
            race = objectIndex >= 0 ? await framework.RunOnFrameworkThread(() => CharacterRace(objectIndex, 0)) : null;
            if (race is null)
                return (null, 0, "your character isn't on screen as a human race");
        }
        try
        {
            var collection = objectIndex >= 0 ? await penumbra.GetCollectionTargetAsync(objectIndex) : null;
            var pbd = await ReadAsync(collection?.Id, RacialDeformer.GamePath, token);
            return (RacialDeformer.Create(pbd, race.Value, modelRace, throughCommonAncestor: true), race.Value, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            log.Warning(e, "Could not read the racial deformer file.");
            return (null, race.Value, e.Message);
        }
    }

    /// <summary>
    /// The character at <paramref name="objectIndex"/> as a character send needs it: the key of its name and
    /// home world and, with <paramref name="weapons"/>, where its weapons hang on its skeleton. Null when
    /// the object changed or isn't a character.
    /// </summary>
    public Task<CharacterSnapshot?> CharacterSnapshotAsync(int objectIndex, nint characterAddress, bool weapons)
        => framework.RunOnFrameworkThread(() =>
        {
            if (objectIndex is < 0 or > ushort.MaxValue || objects[objectIndex] is not ICharacter character ||
                character.Address != characterAddress || characterAddress == 0)
                return null;
            var world = character is IPlayerCharacter player ? player.HomeWorld.RowId : 0;
            // Only the key's hash leaves here: the name stays in the game.
            return new CharacterSnapshot(CharacterSendPlan.Key(character.Name.TextValue, world),
                weapons ? CharacterWeaponReader.Read(characterAddress) : []);
        });

    /// <summary> The gender-race code (801 for c0801) of a human character, or null. </summary>
    private unsafe ushort? CharacterRace(int objectIndex, nint address)
    {
        if (objectIndex is < 0 or > ushort.MaxValue || objects[objectIndex] is not ICharacter character ||
            character.Address == 0 || (address != 0 && character.Address != address))
            return null;
        var drawObject = ((Character*)character.Address)->GetCharacterBase();
        if (drawObject == null || drawObject->GetModelType() != CharacterBase.ModelType.Human)
            return null;
        var race = ((Human*)drawObject)->RaceSexId;
        return GameFiles.GameRaces.Find(race) is null ? null : race;
    }

    /// <summary>
    /// The live skeleton of a character of <paramref name="race"/> (any race when null): all its
    /// partial skeletons, with each Havok skeleton's reference pose (the bind pose, not the animated
    /// pose). Null when the object changed, isn't a human character of that race, or has no
    /// readable skeleton.
    /// </summary>
    private unsafe ModelSkeleton? ReadCharacter(ushort? race, int objectIndex, nint address, List<string> warnings)
    {
        if (objectIndex is < 0 or > ushort.MaxValue || objects[objectIndex] is not ICharacter character ||
            character.Address != address || address == 0)
            return null;
        var drawObject = ((Character*)address)->GetCharacterBase();
        if (drawObject == null || drawObject->GetModelType() != CharacterBase.ModelType.Human)
            return null;
        var liveRace = ((Human*)drawObject)->RaceSexId;
        if (race is { } wanted && liveRace != wanted)
            return null;
        var skeleton = drawObject->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount is 0 or > MaximumPartials)
            return null;
        var parts = new List<SkeletonPart>();
        for (var p = 0; p < skeleton->PartialSkeletonCount; p++)
        {
            var partial = &skeleton->PartialSkeletons[p];
            var pose = partial->GetHavokPose(0);
            hkaSkeleton* havok = pose != null ? pose->Skeleton : null;
            if (havok == null && partial->SkeletonResourceHandle != null)
                havok = partial->SkeletonResourceHandle->HavokSkeleton;
            var path = partial->SkeletonResourceHandle != null
                ? GamePathOf(partial->SkeletonResourceHandle->FileName.Utf8())
                : $"partial skeleton {p}";
            if (havok == null)
            {
                if (p == 0) return null;
                // A partial without a file is an empty slot; one with a file is a skeleton the armature lacks.
                if (partial->SkeletonResourceHandle != null)
                    warnings.Add($"{Path.GetFileName(path)} was left out: the game has not loaded its bones yet.");
                continue;
            }
            SkeletonDescription description;
            try { description = AnimationSkeleton.Describe(havok); }
            catch (InvalidDataException e)
            {
                if (p == 0) return null;
                warnings.Add($"{Path.GetFileName(path)} was left out: {e.Message}");
                continue;
            }
            parts.Add(new SkeletonPart(path, description, p == 0 ? -1 : partial->ConnectedParentBoneIndex));
        }
        return new ModelSkeleton(ModelSkeleton.CharacterSource, $"c{liveRace:D4}", parts.Select(part => part.Path).ToImmutableArray(),
            ModelSkeletonMerge.Merge(parts, warnings), warnings.ToImmutableArray());
    }

    // Penumbra loads redirected files under their mod path; keep the game path part for display.
    private static string GamePathOf(string resource)
    {
        var normalized = resource.Replace('\\', '/');
        var index = normalized.IndexOf("chara/", StringComparison.OrdinalIgnoreCase);
        return index >= 0 ? normalized[index..] : Path.GetFileName(normalized);
    }

    private async Task<ModelSkeleton> ReadFilesAsync(ModelSkeletonKey key, int objectIndex, List<string> warnings,
        CancellationToken token)
    {
        var validObject = objectIndex is >= 0 and <= ushort.MaxValue;
        var collection = validObject ? await penumbra.GetCollectionTargetAsync(objectIndex) : null;
        var extra = ModelSkeletonPaths.Extra(key);
        var entry = extra != null ? await EstEntryAsync(extra, key.GenderRace, validObject ? objectIndex : -1, token) : 0;
        var files = ModelSkeletonPaths.Files(key, (ushort)entry);
        warnings.AddRange(files.Warnings);
        var parts = new List<SkeletonPart>();
        foreach (var path in files.Files)
        {
            token.ThrowIfCancellationRequested();
            byte[] bytes;
            SkeletonDescription description;
            try
            {
                bytes = await ReadAsync(collection?.Id, path, token);
                description = await DescribeAsync(bytes, token);
            }
            catch (Exception e) when (parts.Count > 0 && e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                warnings.Add($"{Path.GetFileName(path)} was left out: {e.Message}");
                continue;
            }
            parts.Add(new SkeletonPart(path, description, parts.Count == 0 ? -1 : SkeletonFileHeader.ConnectBone(bytes) ?? -1));
        }
        var skeleton = new ModelSkeleton(ModelSkeleton.FilesSource, key.Id, parts.Select(part => part.Path).ToImmutableArray(),
            ModelSkeletonMerge.Merge(parts, warnings), warnings.ToImmutableArray());
        return await WithHairRigAsync(skeleton, collection?.Id, token);
    }

    private async Task<ModelSkeleton> WithHairRigAsync(ModelSkeleton skeleton, int objectIndex, CancellationToken token)
    {
        if (HairSkeletonRigs.Custom(skeleton) is null)
            return skeleton;
        var collection = objectIndex is >= 0 and <= ushort.MaxValue ? await penumbra.GetCollectionTargetAsync(objectIndex) : null;
        return await WithHairRigAsync(skeleton, collection?.Id, token);
    }

    /// <summary>
    /// <paramref name="skeleton"/> with the hair rig of a custom hair skeleton among its files, so Blender can
    /// export the hair with it again. The rig's chains come from the hair physics the collection loads beside
    /// the skeleton; without that file there is no rig, with a warning, since exporting the hair without its
    /// chains would turn its physics off.
    /// </summary>
    private async Task<ModelSkeleton> WithHairRigAsync(ModelSkeleton skeleton, Guid? collection, CancellationToken token)
    {
        if (HairSkeletonRigs.Custom(skeleton) is not { } custom)
            return skeleton;
        var warnings = skeleton.Warnings.ToList();
        try
        {
            var physics = PhybFile.Parse(await ReadAsync(collection, custom.PhysicsPath, token));
            var rig = HairSkeletonRigs.Read(skeleton, custom.Race, physics, ChainKinds(custom.Id), warnings);
            return skeleton with { HairRig = rig, Warnings = [.. warnings] };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            log.Warning(e, $"Could not read the hair physics {custom.PhysicsPath}.");
            warnings.Add($"{Path.GetFileName(custom.PhysicsPath)} could not be read, so the hair rig wasn't restored: {e.Message}");
            return skeleton with { Warnings = [.. warnings] };
        }
    }

    // Every skeleton ID belongs to one (mod, model), so the ID finds the chain kinds its last export recorded.
    private IReadOnlyDictionary<string, string>? ChainKinds(int skeletonId)
    {
        if (hairSkeletons is null)
            return null;
        try { return hairSkeletons.Load().LastOrDefault(record => record.SkeletonId == skeletonId)?.ChainKinds; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Debug(e, "Could not read the hair skeleton records; chain kinds come from the physics groups.");
            return null;
        }
    }

    private async Task<int> EstEntryAsync(EstRequest request, ushort genderRace, int objectIndex, CancellationToken token)
    {
        if (objectIndex >= 0 && await penumbra.MetaManipulationsAsync(objectIndex) is { } encoded)
        {
            try
            {
                if (EstTable.Override(AnimationMetadata.Decode(encoded), request.Slot, genderRace, request.Set) is { } entry)
                    return entry;
            }
            catch (Exception e) when (e is InvalidDataException or FormatException or JsonException or IOException)
            {
                log.Debug(e, "Could not read the collection's EST edits; using the game's tables.");
            }
        }
        EstTable? table;
        lock (sync) estTables.TryGetValue(request.Slot, out table);
        if (table == null)
        {
            var path = EstTable.GamePath(request.Slot);
            var bytes = await Task.Run(() => data.GetFile(path)?.Data ?? throw new FileNotFoundException($"Missing game file: {path}"), token);
            table = EstTable.Parse(bytes);
            lock (sync) estTables[request.Slot] = table;
        }
        return table[genderRace, request.Set];
    }

    private async Task<byte[]> ReadAsync(Guid? collection, string gamePath, CancellationToken token)
    {
        var resolved = gamePath;
        if (collection is { } id && id != Guid.Empty)
        {
            try { resolved = await animationMods.ResolveAnimationPathAsync(id, gamePath); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.Debug(e, $"Penumbra could not resolve {gamePath}; reading the game's file.");
            }
        }
        if (Path.IsPathRooted(resolved))
        {
            TextureFiles.EnsureLocalPath(resolved);
            var info = new FileInfo(resolved);
            if (!info.Exists) throw new FileNotFoundException($"{gamePath} is redirected to a missing file.");
            if (info.Length > AnimationPap.MaxFileSize) throw new InvalidDataException($"{gamePath} is larger than 256 MiB.");
            return await File.ReadAllBytesAsync(resolved, token);
        }
        if (!AnimationDependencies.SafeGamePath(resolved)) throw new InvalidDataException($"Invalid file swap for {gamePath}.");
        return await Task.Run(() => data.GetFile(resolved)?.Data ?? throw new FileNotFoundException($"Missing game file: {resolved}"), token);
    }

    // Havok reads skeleton files on the framework thread only; descriptions are kept by content.
    private async Task<SkeletonDescription> DescribeAsync(byte[] bytes, CancellationToken token)
    {
        var hash = AnimationPap.Hash(bytes);
        lock (sync)
            if (descriptions.TryGetValue(hash, out var cached)) return cached;
        var main = await framework.RunOnTick(() =>
        {
            token.ThrowIfCancellationRequested();
            return AnimationSkeleton.Inspect(bytes);
        }, delayTicks: 1, cancellationToken: token);
        lock (sync)
        {
            if (descriptions.Count >= MaximumCachedSkeletons) descriptions.Clear();
            descriptions[hash] = main;
        }
        return main;
    }
}
