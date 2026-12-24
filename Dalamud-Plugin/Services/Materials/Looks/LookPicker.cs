using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.CharacterSend;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Previews;
using InstantEdit.Services.Skeletons;
using InstantEdit.Studio.Services;
using InstantEdit.Ui.Pose;
using MaterialResourceHandle = FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.MaterialResourceHandle;
using RenderSkeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;

namespace InstantEdit.Services.Materials;

/// <summary>Why a pick copied nothing.</summary>
public enum LookPickFailure
{
    None,
    /// <summary>The ray hit none of the character's drawn models.</summary>
    Missed,
    /// <summary>The hit material has no Dawntrail table, or its shader reads none (skin, hair).</summary>
    NoColourTable,
    /// <summary>The hit material is on characterlegacy.shpk, whose rows mean other things.</summary>
    LegacyShader,
    /// <summary>The hit material or its index texture could not be read.</summary>
    Unreadable,
}

/// <summary>
/// A pick: the row the spot shows most (<paramref name="RowIndex"/>, 2 x pair or 2 x pair + 1) with its dye row, as a
/// row's Copy button copies them, and the gear slot or hand it is on. Without a row, <paramref name="Failure"/> says why.
/// </summary>
public sealed record LookPickResult(DtColorRow Row, DtDyeRow? Dye, string Slot, int RowIndex, LookPickFailure Failure)
{
    internal static LookPickResult Failed(LookPickFailure failure, string slot = "") => new(default, null, slot, -1, failure);
}

/// <summary>One vertex of <see cref="LookPicker.PosedVerticesAsync"/>: where the pose puts it in the world, with and without the racial deformer, and its UV.</summary>
internal sealed record PickVertex(int Mesh, int Vertex, Vector3 Posed, Vector3 WithoutDeformer, Vector2 Uv);

/// <summary>A model's file, the game path that names its race, the racial scaling it was posed with (null for none) and some of its posed vertices.</summary>
internal sealed record PickModelCheck(string File, string GamePath, string? Scaling, IReadOnlyList<PickVertex> Vertices);

/// <summary>
/// Picks the colour row under the mouse on a character: poses the gear the game draws on the CPU, traces the mouse's
/// ray, and copies the row the index texture shows most at the hit, from the material an open Material window holds
/// (unsaved edits count) or else from the file the game loaded. Only reads. The click's part (camera, pose, loaded
/// models) is read on the framework thread; files, posing and the trace run on a worker. Parsed models are kept by
/// file until <see cref="Dispose"/>.
/// </summary>
internal sealed partial class LookPicker : IDisposable
{
    private const int MaximumModels = 64;
    private const int MaximumPartials = 16;
    // A whole outfit with weapons is about 20 models; past this the kept ones go, so gear changes don't pile up.
    private const int MaximumCachedModels = 48;

    private readonly IFramework framework;
    private readonly IObjectTable objects;
    private readonly IDataManager data;
    private readonly PenumbraIpc penumbra;
    private readonly ModelSkeletonResolver skeletons;
    private readonly IPluginLog log;
    private readonly Func<int, IReadOnlyList<OpenMaterial>> openOn;
    private readonly CancellationTokenSource life = new();
    private readonly Dictionary<string, (FileStamp? Stamp, ModelMesh? Mesh)> models = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What a click read on the framework thread: the character, its draw objects and the materials open windows show on it.</summary>
    private sealed record Scene(int ObjectIndex, nint Address, int Race, IReadOnlyList<Body> Bodies, IReadOnlyList<OpenMaterial> Open);

    /// <summary>A drawn draw object (the character, a weapon): where its skeleton stands, its partial skeletons and its drawn models.</summary>
    private sealed record Body(DrawObjectKind Kind, bool Human, BoneTransform World, IReadOnlyList<PickSkeleton> Skeletons, IReadOnlyList<LoadedModel> Models);

    /// <summary>A loaded model: its file, enabled attributes and shapes, and per material its file and its textures (the path the material names, the file loaded for it).</summary>
    private sealed record LoadedModel(int Slot, string File, uint Attributes, uint Shapes, string?[] Materials, (string Path, string File)[][] Textures);

    /// <summary>A model ready to pose: its mesh, its draw object's bones, the game path that names its race, and the racial scaling the game draws it with.</summary>
    private sealed record Prepared(Body Body, Dictionary<string, (Matrix4x4 Bind, Matrix4x4 Pose)> Bones, LoadedModel Model, ModelMesh Mesh, string GamePath,
        RacialScaling? Scaling);

    /// <param name="openOn">The materials open Material windows show on an object (framework thread).</param>
    public LookPicker(IFramework framework, IObjectTable objects, IDataManager data, PenumbraIpc penumbra, ModelSkeletonResolver skeletons, IPluginLog log,
        Func<int, IReadOnlyList<OpenMaterial>> openOn)
    {
        this.framework = framework;
        this.objects = objects;
        this.data = data;
        this.penumbra = penumbra;
        this.skeletons = skeletons;
        this.log = log;
        this.openOn = openOn;
    }

    /// <summary>
    /// The row under <paramref name="mouse"/> (screen pixels) on the character at <paramref name="objectIndex"/>, seen through
    /// the game's camera on a viewport at <paramref name="viewportOrigin"/> of <paramref name="viewportSize"/>. Call on the
    /// framework thread, where the click's part is read at once; from elsewhere it is read on the next frame.
    /// </summary>
    public async Task<LookPickResult> PickAsync(int objectIndex, Vector2 mouse, Vector2 viewportOrigin, Vector2 viewportSize)
    {
        var token = life.Token;
        var click = framework.IsInFrameworkUpdateThread
            ? ReadClick(objectIndex, mouse, viewportOrigin, viewportSize)
            : await framework.RunOnFrameworkThread(() => ReadClick(objectIndex, mouse, viewportOrigin, viewportSize)).ConfigureAwait(false);
        if (click is not { } read)
            return LookPickResult.Failed(LookPickFailure.Missed);
        return await Task.Run(() => TraceAsync(read.Scene, read.Origin, read.Direction, token), token).ConfigureAwait(false);
    }

    /// <summary>
    /// For the in-game check of the posing: where up to <paramref name="count"/> vertices of one model (spread over its
    /// drawn parts) land in the world, with and without the racial deformer. Read-only; null when the model isn't drawn or
    /// can't be read. Call like <see cref="PickAsync"/>.
    /// </summary>
    internal async Task<PickModelCheck?> PosedVerticesAsync(int objectIndex, DrawObjectKind kind, int modelSlot, int count = 20)
    {
        var token = life.Token;
        var scene = framework.IsInFrameworkUpdateThread ? Read(objectIndex) : await framework.RunOnFrameworkThread(() => Read(objectIndex)).ConfigureAwait(false);
        if (scene == null)
            return null;
        var only = scene with
        {
            Bodies = scene.Bodies.Where(body => body.Kind == kind).Select(body => body with { Models = body.Models.Where(model => model.Slot == modelSlot).ToList() }).ToList(),
        };
        return await Task.Run(async () =>
        {
            if ((await PrepareAsync(only, token).ConfigureAwait(false)).FirstOrDefault() is not { } prepared)
                return null;
            var (reshaped, plain) = (Target(prepared, deformer: true), Target(prepared, deformer: false));
            var drawn = prepared.Mesh.Meshes
                .SelectMany(part => part.Submeshes.Where(submesh => (submesh.AttributeMask & ~prepared.Model.Attributes) == 0)
                    .SelectMany(submesh => submesh.Indices).Distinct().Order().Select(vertex => (Part: part, Vertex: vertex)))
                .ToList();
            var vertices = new List<PickVertex>();
            var posed = new Dictionary<ModelMeshPart, (Vector3[] Reshaped, Vector3[] Plain)>();
            for (var i = 0; i < Math.Min(count, drawn.Count); i++)
            {
                var (part, vertex) = drawn[(int)((long)i * drawn.Count / Math.Min(count, drawn.Count))];
                if (!posed.TryGetValue(part, out var places))
                    posed[part] = places = (LookTrace.Posed(part, reshaped.Joints, reshaped.World), LookTrace.Posed(part, plain.Joints, plain.World));
                vertices.Add(new PickVertex(part.MeshIndex, vertex, places.Reshaped[vertex], places.Plain[vertex], part.Uvs[vertex]));
            }
            return new PickModelCheck(prepared.Model.File, prepared.GamePath, prepared.Scaling?.Description, vertices);
        }, token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        life.Cancel();
        lock (models)
            models.Clear();
    }

    // ---- The click, on the framework thread ----

    private (Scene Scene, Vector3 Origin, Vector3 Direction)? ReadClick(int objectIndex, Vector2 mouse, Vector2 viewportOrigin, Vector2 viewportSize)
    {
        if (GameCamera.Read() is not { } camera || Read(objectIndex) is not { } scene)
            return null;
        var (origin, direction) = PickMath.Ray(camera.View, camera.Projection, mouse, viewportOrigin, viewportSize);
        return (scene, origin, direction);
    }

    /// <summary>Copies what the pick needs of the character's visible draw objects: skeletons and pose, loaded models, their materials and textures.</summary>
    private unsafe Scene? Read(int objectIndex)
    {
        if (objectIndex < 0 || objectIndex >= objects.Length || objects[objectIndex] is not ICharacter { Address: not 0 } character)
            return null;
        var bodies = new List<Body>();
        var race = 0;
        foreach (var kind in Enum.GetValues<DrawObjectKind>())
        {
            var characterBase = LiveMaterial.DrawObject(objects, objectIndex, kind);
            if (characterBase == null || !characterBase->DrawObject.IsVisible || characterBase->Models == null || characterBase->Skeleton == null)
                continue;
            var human = characterBase->GetModelType() == CharacterBase.ModelType.Human;
            if (kind == DrawObjectKind.Character && human)
                race = ((Human*)characterBase)->RaceSexId;
            // The skeleton's world transform is what the game draws the models with.
            var world = characterBase->Skeleton->Transform;
            bodies.Add(new Body(kind, human, new BoneTransform(world.Position, world.Rotation, world.Scale), Skeletons(characterBase->Skeleton),
                Models(characterBase)));
        }
        return new Scene(objectIndex, character.Address, race, bodies, openOn(objectIndex));
    }

    /// <summary>Each partial skeleton's bones, reference pose and live model-space pose (body first); a partial that can't be read is left out.</summary>
    private unsafe List<PickSkeleton> Skeletons(RenderSkeleton* skeleton)
    {
        var result = new List<PickSkeleton>();
        if (skeleton->PartialSkeletons == null)
            return result;
        for (var p = 0; p < Math.Min((int)skeleton->PartialSkeletonCount, MaximumPartials); p++)
        {
            var pose = skeleton->PartialSkeletons[p].GetHavokPose(0);
            if (pose == null || pose->Skeleton == null)
                continue;
            var havok = pose->Skeleton;
            var count = havok->Bones.Length;
            try
            {
                if (count is < 1 or > AnimationTake.MaximumBones || havok->ParentIndices.Length != count || havok->ReferencePose.Length != count)
                    continue;
                AnimationNative.ValidateArray(havok->Bones, AnimationTake.MaximumBones, "bones");
                AnimationNative.ValidateArray(havok->ParentIndices, AnimationTake.MaximumBones, "parents");
                AnimationNative.ValidateArray(havok->ReferencePose, AnimationTake.MaximumBones, "reference transforms");
            }
            catch (InvalidDataException e)
            {
                log.Debug(e, "The look pick left out a partial skeleton it couldn't read.");
                continue;
            }
            var model = pose->GetSyncedPoseModelSpace();
            if (model == null || model->Length != count || model->Data == null)
                continue;
            var names = new string[count];
            var parents = new short[count];
            var reference = new BoneTransform[count];
            var posed = new BoneTransform[count];
            for (var i = 0; i < count; i++)
            {
                names[i] = havok->Bones[i].Name.String ?? string.Empty;
                parents[i] = havok->ParentIndices[i];
                reference[i] = AnimationSkeleton.Transform(havok->ReferencePose[i]);
                posed[i] = AnimationSkeleton.Transform(model->Data[i]);
            }
            result.Add(new PickSkeleton(names, parents, reference, posed));
        }
        return result;
    }

    /// <summary>The draw object's loaded models the game draws: a person's gear that other gear hides stays loaded and is left out.</summary>
    private static unsafe List<LoadedModel> Models(CharacterBase* characterBase)
    {
        var loaded = new List<LoadedModel>();
        for (var slot = 0; slot < Math.Min(characterBase->SlotCount, MaximumModels); slot++)
        {
            var model = characterBase->Models[slot];
            if (model == null || model->ModelResourceHandle == null || ModelVisibility.IsHiddenGear(characterBase, slot))
                continue;
            var file = model->ModelResourceHandle->FileName.Utf8();
            if (file.Length == 0)
                continue;
            var count = model->Materials == null ? 0 : Math.Min(model->MaterialCount, CharacterBase.MaterialsPerSlot);
            var materials = new string?[count];
            var textures = new (string, string)[count][];
            for (var i = 0; i < count; i++)
            {
                var handle = model->Materials[i] == null ? null : model->Materials[i]->MaterialResourceHandle;
                materials[i] = handle == null ? null : handle->FileName.Utf8();
                textures[i] = handle == null ? [] : Textures(handle);
            }
            loaded.Add(new LoadedModel(slot, file, model->EnabledAttributeIndexMask, model->EnabledShapeKeyIndexMask, materials, textures));
        }
        return loaded;
    }

    /// <summary>A loaded material's textures: the path the material file names and the file the game loaded for it.</summary>
    private static unsafe (string Path, string File)[] Textures(MaterialResourceHandle* handle)
    {
        if (handle->Textures == null)
            return [];
        var textures = new (string, string)[handle->TextureCount];
        for (var i = 0; i < textures.Length; i++)
        {
            var entry = handle->Textures[i];
            var path = handle->Strings == null ? null : Marshal.PtrToStringUTF8((nint)(handle->Strings + entry.PathOffset));
            textures[i] = (path ?? string.Empty, entry.TextureResourceHandle == null ? string.Empty : entry.TextureResourceHandle->FileName.Utf8());
        }
        return textures;
    }

    // ---- The trace, on a worker ----

    private async Task<LookPickResult> TraceAsync(Scene scene, Vector3 origin, Vector3 direction, CancellationToken token)
    {
        var prepared = await PrepareAsync(scene, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (LookTrace.Nearest(prepared.Select(model => Target(model, deformer: true)).ToList(), origin, direction) is not { } hit)
            return LookPickResult.Failed(LookPickFailure.Missed);
        var picked = prepared[hit.Target];
        var slot = LookTrace.SlotName(picked.Body.Kind, picked.Model.Slot, picked.Body.Human);
        var material = hit.Part.MaterialIndex;
        if (material >= picked.Model.Materials.Length || picked.Model.Materials[material] is not { Length: > 0 } file)
            return LookPickResult.Failed(LookPickFailure.Unreadable, slot);
        var doc = scene.Open.FirstOrDefault(open => MaterialPathMatch.MatchesAny(file, open.Paths))?.Document
                  ?? await ReadDocumentAsync(file, token).ConfigureAwait(false);
        if (doc == null)
            return LookPickResult.Failed(LookPickFailure.Unreadable, slot);
        if (LookTrace.Usable(doc.ShaderPackage, doc.Editable, doc.Table) is var usable and not LookPickFailure.None)
            return LookPickResult.Failed(usable, slot);
        var indexPath = doc.Slots.FirstOrDefault(sampler => sampler.SamplerId == LegacyConversion.IndexSampler && sampler.Path.Length > 0)?.Path;
        if (indexPath == null || await ReadIndexAsync(scene.ObjectIndex, picked.Model.Textures[material], indexPath, token).ConfigureAwait(false) is not { } index)
            return LookPickResult.Failed(LookPickFailure.Unreadable, slot);
        var row = LookTrace.RowAt(index, hit.Uv);
        var table = doc.Table!;
        return new LookPickResult(table.Rows[row], table.Dye?[row], slot, row, LookPickFailure.None);
    }

    /// <summary>
    /// Every readable model of the scene with its draw object's bones and, for a person's model of another race, the
    /// racial scaling the game draws it with: the race comes from the game path the character loaded it under.
    /// </summary>
    private async Task<List<Prepared>> PrepareAsync(Scene scene, CancellationToken token)
    {
        var person = scene.Bodies.FirstOrDefault(body => body.Kind == DrawObjectKind.Character && body.Human);
        Dictionary<string, HashSet<string>>? resolved = null;
        if (person != null && person.Models.Any(model => Path.IsPathRooted(MaterialPathMatch.Normalize(model.File))))
        {
            resolved = await penumbra.GetResourcePathsAsync((ushort)scene.ObjectIndex).ConfigureAwait(false);
            // Penumbra answers on the game thread and the await carries on there; the posing and the trace must not.
            await FrameworkThread.LeaveFrameworkThread();
        }
        RacialScalingSource? scaling = null;
        var scalingRead = false;
        var prepared = new List<Prepared>();
        foreach (var body in scene.Bodies)
        {
            var bones = LookTrace.Bones(body.Skeletons);
            foreach (var model in body.Models)
            {
                token.ThrowIfCancellationRequested();
                if (await MeshAsync(model.File, token).ConfigureAwait(false) is not { } mesh)
                    continue;
                var own = ReferenceEquals(body, person);
                var gamePath = own ? LookTrace.ModelGamePath(model.File, resolved, scene.Race) : MaterialPathMatch.Normalize(model.File);
                RacialScaling? reshape = null;
                if (own && ModelSkeletonPaths.Parse(gamePath) is { Human: true } key && key.GenderRace != scene.Race)
                {
                    if (!scalingRead)
                    {
                        scalingRead = true;
                        (scaling, var problem) = await skeletons.RacialScalingAsync(scene.ObjectIndex, scene.Address, token).ConfigureAwait(false);
                        // It reads the race on the game thread and may finish there.
                        await FrameworkThread.LeaveFrameworkThread();
                        if (problem != null)
                            log.Debug($"The look pick poses other races' gear without racial scaling: {problem}.");
                    }
                    try
                    {
                        reshape = scaling?.For(gamePath);
                    }
                    catch (InvalidDataException e)
                    {
                        log.Debug(e, "The look pick poses {Path} without racial scaling.", gamePath);
                    }
                }
                prepared.Add(new Prepared(body, bones, model, mesh, gamePath, reshape));
            }
        }
        return prepared;
    }

    private static PickTarget Target(Prepared prepared, bool deformer)
    {
        var world = CharacterWeaponPlacer.Matrix(prepared.Body.World, rigid: false);
        var joints = LookTrace.Joints(prepared.Mesh.Bones, prepared.Bones, world,
            deformer && prepared.Scaling?.Deformer is { BoneCount: > 0 } reshape ? reshape.For : null);
        return new PickTarget(prepared.Mesh, joints, world, prepared.Model.Attributes, prepared.Model.Shapes);
    }

    /// <summary>A model's mesh with shapes and skin weights, kept by file (and, for a mod file, its size and write time); null when it can't be read.</summary>
    private async Task<ModelMesh?> MeshAsync(string handleFile, CancellationToken token)
    {
        var key = MaterialPathMatch.Normalize(handleFile);
        var stamp = FileStamp.Of(key);
        lock (models)
            if (models.TryGetValue(key, out var kept) && kept.Stamp == stamp)
                return kept.Mesh;
        ModelMesh? mesh = null;
        if (await ReadAsync(handleFile, token).ConfigureAwait(false) is { } bytes)
        {
            try
            {
                mesh = ModelMeshReader.Read(bytes, shapes: true, skin: true);
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentException or OverflowException)
            {
                log.Debug(e, "The look pick couldn't read the model {File}.", key);
            }
        }
        lock (models)
        {
            if (models.Count >= MaximumCachedModels)
                models.Clear();
            models[key] = (stamp, mesh);
        }
        return mesh;
    }

    private async Task<MaterialDocument?> ReadDocumentAsync(string handleFile, CancellationToken token)
    {
        if (await ReadAsync(handleFile, token).ConfigureAwait(false) is not { } bytes || !MtrlReader.LooksLikeMtrl(bytes))
            return null;
        try
        {
            return MaterialDocument.From(MtrlReader.Read(bytes));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            log.Debug(e, "The look pick couldn't read the material {File}.", handleFile);
            return null;
        }
    }

    /// <summary>
    /// The material's index texture, decoded at full size: the file the game loaded for the path the document names, else
    /// that path resolved through the character's collection.
    /// </summary>
    private async Task<DecodedTexture?> ReadIndexAsync(int objectIndex, (string Path, string File)[] loaded, string indexPath, CancellationToken token)
    {
        var wanted = PathRules.NormalizeGamePath(indexPath);
        var file = loaded.FirstOrDefault(texture => texture.File.Length > 0
                                                    && string.Equals(PathRules.NormalizeGamePath(texture.Path), wanted, StringComparison.OrdinalIgnoreCase)).File;
        if (string.IsNullOrEmpty(file))
        {
            var collection = await penumbra.GetCollectionTargetAsync(objectIndex).ConfigureAwait(false);
            file = (collection == null ? null : (await penumbra.ResolveCollectionPathsAsync(collection.Id, [wanted]).ConfigureAwait(false))[0]) ?? wanted;
            // Both answer on the game thread; the read and the decode must not run there.
            await FrameworkThread.LeaveFrameworkThread();
        }
        if (await ReadAsync(file, token).ConfigureAwait(false) is not { } bytes)
            return null;
        try
        {
            return TextureDecoder.Decode(bytes, int.MaxValue);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentException)
        {
            log.Debug(e, "The look pick couldn't read the index texture {File}.", file);
            return null;
        }
    }

    /// <summary>A loaded file's bytes: a mod's file from disk, a game file from the game's data; null when there is none.</summary>
    private async Task<byte[]?> ReadAsync(string handleFile, CancellationToken token)
    {
        var file = MaterialPathMatch.Normalize(handleFile);
        try
        {
            if (Path.IsPathRooted(file))
                return File.Exists(file) ? await File.ReadAllBytesAsync(file, token).ConfigureAwait(false) : null;
            return (await data.GetFileAsync<Lumina.Data.FileResource>(file, token).ConfigureAwait(false))?.Data;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            log.Debug(e, "The look pick couldn't read {File}.", file);
            return null;
        }
    }
}
