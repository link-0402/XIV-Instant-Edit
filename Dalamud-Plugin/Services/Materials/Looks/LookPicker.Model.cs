using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using InstantEdit.Models;
using InstantEdit.Services.CharacterSend;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Previews;
using InstantEdit.Services.Skeletons;

namespace InstantEdit.Services.Materials;

/// <summary>A model on a character, with its vertices where the pose puts them in the world.</summary>
/// <param name="File">The one of the files asked for that the game has loaded.</param>
/// <param name="Attributes">The attributes the game has enabled, a bit for each of that file's.</param>
/// <param name="Meshes">The posed vertices by <see cref="ModelMeshPart.MeshIndex"/>.</param>
internal sealed record PosedModel(string File, uint Attributes, IReadOnlyDictionary<int, Vector3[]> Meshes);

/// <summary>Poses one known model on a character, light enough to do many times a second.</summary>
internal sealed partial class LookPicker
{
    private sealed record DrawnModel(string File, uint Attributes, nint Address, int Race, bool Person, BoneTransform World, IReadOnlyList<PickSkeleton> Skeletons);

    private const long ScalingRetryMilliseconds = 5000;

    // The racial scaling last used: finding it reads files, and it stays the same while the character does. One that wasn't found is looked for again after a while.
    private volatile ReshapedModel? reshaped;

    private sealed record ReshapedModel(int ObjectIndex, nint Address, int Race, string GamePath, RacialScaling? Scaling, long Until);

    /// <summary>
    /// Poses <paramref name="mesh"/> as the character at <paramref name="objectIndex"/> wears it; null while the game draws none of
    /// <paramref name="files"/> on it. Only reads. Call like <see cref="PickAsync"/>.
    /// </summary>
    /// <param name="files">The files the model may be loaded from: its own, and a preview's copy of it.</param>
    /// <param name="gamePath">The game path it is worn under, which names the race it was made for.</param>
    /// <param name="only">The meshes to pose, by their index; null for all.</param>
    internal async Task<PosedModel?> PoseAsync(int objectIndex, IReadOnlyList<string> files, string gamePath, ModelMesh mesh, IReadOnlySet<int>? only)
    {
        var token = life.Token;
        var drawn = framework.IsInFrameworkUpdateThread
            ? ReadModel(objectIndex, files)
            : await framework.RunOnFrameworkThread(() => ReadModel(objectIndex, files)).ConfigureAwait(false);
        if (drawn is null)
            return null;
        return await Task.Run(async () =>
        {
            var scaling = drawn.Person ? await ScalingAsync(objectIndex, drawn, gamePath, token).ConfigureAwait(false) : null;
            var world = CharacterWeaponPlacer.Matrix(drawn.World, rigid: false);
            var joints = LookTrace.Joints(mesh.Bones, LookTrace.Bones(drawn.Skeletons), world, scaling?.Deformer is { BoneCount: > 0 } reshape ? reshape.For : null);
            return new PosedModel(drawn.File, drawn.Attributes, mesh.Meshes.Where(part => only?.Contains(part.MeshIndex) != false)
                .ToDictionary(part => part.MeshIndex, part => LookTrace.Posed(part, joints, world)));
        }, token).ConfigureAwait(false);
    }

    private async Task<RacialScaling?> ScalingAsync(int objectIndex, DrawnModel drawn, string gamePath, CancellationToken token)
    {
        if (ModelSkeletonPaths.Parse(gamePath) is not { Human: true } key || key.GenderRace == drawn.Race)
            return null;
        if (reshaped is { } known && (known.ObjectIndex, known.Address, known.Race, known.GamePath) == (objectIndex, drawn.Address, drawn.Race, gamePath) && Environment.TickCount64 < known.Until)
            return known.Scaling;
        var (source, problem) = await skeletons.RacialScalingAsync(objectIndex, drawn.Address, token).ConfigureAwait(false);
        // It reads the race on the game thread and may finish there.
        await FrameworkThread.LeaveFrameworkThread();
        RacialScaling? scaling = null;
        try
        {
            scaling = source?.For(gamePath);
        }
        catch (InvalidDataException e)
        {
            problem = e.Message;
        }
        if (problem != null)
            log.Debug($"{gamePath} is posed without racial scaling: {problem}.");
        reshaped = new ReshapedModel(objectIndex, drawn.Address, drawn.Race, gamePath, scaling,
            problem == null ? long.MaxValue : Environment.TickCount64 + ScalingRetryMilliseconds);
        return scaling;
    }

    /// <summary>The first drawn model of the character or its weapons loaded from one of the files, with the skeletons that move it.</summary>
    private unsafe DrawnModel? ReadModel(int objectIndex, IReadOnlyList<string> files)
    {
        if (objectIndex < 0 || objectIndex >= objects.Length || objects[objectIndex] is not ICharacter { Address: not 0 } character)
            return null;
        foreach (var kind in Enum.GetValues<DrawObjectKind>())
        {
            var characterBase = LiveMaterial.DrawObject(objects, objectIndex, kind);
            if (characterBase == null || !characterBase->DrawObject.IsVisible || characterBase->Models == null || characterBase->Skeleton == null)
                continue;
            for (var slot = 0; slot < Math.Min(characterBase->SlotCount, MaximumModels); slot++)
            {
                var model = characterBase->Models[slot];
                if (model == null || model->ModelResourceHandle == null || ModelVisibility.IsHiddenGear(characterBase, slot))
                    continue;
                var loaded = model->ModelResourceHandle->FileName.Utf8();
                if (files.FirstOrDefault(file => MaterialPathMatch.Matches(loaded, file)) is not { } file)
                    continue;
                var person = kind == DrawObjectKind.Character && characterBase->GetModelType() == CharacterBase.ModelType.Human;
                var world = characterBase->Skeleton->Transform;
                return new DrawnModel(file, model->EnabledAttributeIndexMask, character.Address, person ? ((Human*)characterBase)->RaceSexId : 0, person,
                    new BoneTransform(world.Position, world.Rotation, world.Scale), Skeletons(characterBase->Skeleton));
            }
        }
        return null;
    }
}
