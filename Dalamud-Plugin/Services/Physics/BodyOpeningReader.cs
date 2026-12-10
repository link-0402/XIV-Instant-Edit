using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Skeletons;

namespace InstantEdit.Services.Physics;

/// <summary>
/// Reads where a GPose actor's drawn body opens its skin, for the Timeline's penetration layers, and where its soft areas' skin is, for
/// its impact layers (<see cref="ReadImpactAsync"/>): its drawn body-slot models, read from the
/// files its collection loads and reshaped for its race, measured on the clip's skeleton with its Customize+ profile baked in
/// (<see cref="OpeningSkin"/>). Opens model files for reading only and writes nothing.
/// </summary>
internal sealed class BodyOpeningReader(PenumbraIpc penumbra, ModelSkeletonResolver skeletons, PhysicsCustomizePlus customizePlus, IFramework framework,
    IObjectTable objects, IClientState clientState, IDataManager data, IPluginLog log)
{
    /// <summary>How often the reader asks Penumbra for a drawn model's file in all, and how long it waits between asks, in ms.</summary>
    private const int ResolveTries = 4, ResolveWait = 500;

    /// <summary>
    /// Reads GPose actor <paramref name="actor"/>'s drawn body-slot models (gear in them too, no accessories) and measures both openings
    /// on <paramref name="skeleton"/> (the clip's skeleton), with the Customize+ profile <paramref name="profile"/> when given (a spawned
    /// partner's, which Customize+ holds as a temporary one), else the one Customize+ reports for the character. A model Penumbra doesn't
    /// list yet, as right after a redraw, is asked for again a few times. Throws <see cref="IOException"/> with the problem when the actor
    /// can't be read, a model stays unlisted, a listed model's file can't be read, or none of the models can.
    /// </summary>
    public async Task<BodyOpenings> ReadAsync(ushort actor, Guid? profile, SkeletonDescription skeleton, CancellationToken token)
    {
        var (meshes, shaped) = await ReadBodyAsync(actor, profile, skeleton, token).ConfigureAwait(false);
        return await Task.Run(() => OpeningSkin.Measure(meshes, skeleton, shaped), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads GPose actor <paramref name="actor"/>'s drawn body as <see cref="ReadAsync"/> does and finds the skin of an impact layer's areas
    /// on it (<see cref="ImpactSkin"/>). Throws <see cref="IOException"/> as <see cref="ReadAsync"/> does.
    /// </summary>
    public async Task<ImpactBody> ReadImpactAsync(ushort actor, Guid? profile, SkeletonDescription skeleton, CancellationToken token)
    {
        var (meshes, shaped) = await ReadBodyAsync(actor, profile, skeleton, token).ConfigureAwait(false);
        return await Task.Run(() => ImpactSkin.Measure(meshes, skeleton, shaped), token).ConfigureAwait(false);
    }

    /// <summary>The meshes of the actor's drawn body-slot models and its rest pose shaped by its Customize+ profile, as <see cref="ReadAsync"/> reads them.</summary>
    private async Task<(List<SkinnedMesh> Meshes, Dictionary<string, MotionTransform>? Shaped)> ReadBodyAsync(ushort actor, Guid? profile, SkeletonDescription skeleton,
        CancellationToken token)
    {
        var (capture, resolved, plus, plusProblem) = await framework.RunOnFrameworkThread(() =>
        {
            var (body, problem) = PhysicsLiveReader.ReadBody(objects, clientState.IsGPosing, actor);
            if (body is null)
                throw new IOException(problem ?? "Couldn't read the character.");
            // Without the actor ReadBody reads your own character instead: that is another body.
            if (body.ObjectIndex != actor)
                throw new IOException("The character isn't visible.");
            // Penumbra's resource tree and Customize+ read the character, so they have to run here. Customize+ reports no profile for a
            // GPose index (measured 2026-11-21): your posed copy's is asked by your own character's index.
            string? why;
            var shape = profile is { } id ? customizePlus.Read(id, out _, out why)
                : customizePlus.Read(objects.LocalPlayer is ICharacter local && PhysicsLiveReader.Shown(objects, local, clientState.IsGPosing).ObjectIndex == actor
                    ? (ushort)local.ObjectIndex : actor, out _, out why);
            return (body, penumbra.GetResourcePaths(actor), shape, why);
        }).ConfigureAwait(false);
        if (plusProblem is not null)
            log.Debug("Reading actor {Actor}'s body without Customize+: {Problem}.", actor, plusProblem);
        var models = capture.Models.Where(model => !PhysicsPaths.IsAccessory(model.Slot)).ToList();
        if (models.Count == 0)
            throw new IOException("The character has no visible body right now.");
        var files = new (string Actual, string GamePath)?[models.Count];
        for (var attempt = 1; ; attempt++)
        {
            for (var i = 0; i < models.Count; i++)
                files[i] ??= PhysicsPaths.ResolveDrawn(resolved, models[i].File, models[i].Slot);
            var missing = Array.FindIndex(files, file => file is null);
            if (missing < 0)
                break;
            if (attempt == ResolveTries)
                throw new IOException($"Penumbra doesn't list the character's {PhysicsPaths.SlotName(models[missing].Slot)} model.");
            await Task.Delay(ResolveWait, token).ConfigureAwait(false);
            resolved = await framework.RunOnFrameworkThread(() => penumbra.GetResourcePaths(actor)).ConfigureAwait(false);
        }
        var (scaling, _) = await skeletons.RacialScalingAsync(capture.ObjectIndex, capture.Address, token).ConfigureAwait(false);
        var meshes = new List<SkinnedMesh>();
        var read = 0;
        for (var i = 0; i < models.Count; i++)
        {
            var drawn = models[i];
            var (actual, gamePath) = files[i]!.Value;
            var bytes = await Task.Run(() => PhysicsBuilderService.ReadModel(data, log, actual), token).ConfigureAwait(false);
            if (bytes is null)
                throw new IOException($"Couldn't read the character's {PhysicsPaths.SlotName(drawn.Slot)} model.");
            RacialDeformer? deformer = null;
            try { deformer = scaling?.For(gamePath.Length > 0 ? gamePath : Path.GetFileName(actual))?.Deformer; }
            catch (InvalidDataException e) { log.Debug(e, "Reading {Path} for a body's openings without racial scaling.", actual); }
            try
            {
                meshes.AddRange(await Task.Run(() => Skinned(bytes, drawn, deformer), token).ConfigureAwait(false));
                read++;
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException)
            {
                log.Debug(e, "Could not read {Path} for a body's openings.", actual);
            }
        }
        if (read == 0)
            throw new IOException("Couldn't read any of the character's body models.");
        return (meshes, plus is null ? null : Shaped(skeleton, plus));
    }

    /// <summary>The meshes of model <paramref name="bytes"/> as <paramref name="drawn"/> draws them, their positions reshaped by <paramref name="deformer"/>.</summary>
    private static IEnumerable<SkinnedMesh> Skinned(byte[] bytes, PhysicsDrawnModel drawn, RacialDeformer? deformer) =>
        SkinModel.Read(bytes, drawn.Attributes, drawn.Shapes).Meshes.Select(mesh => new SkinnedMesh(deformer is null ? mesh.Positions : deformer.Deform(mesh).Positions,
            mesh.Bones, mesh.BlendIndices, mesh.BlendWeights, mesh.Influences, mesh.Triangles)).ToList();

    /// <summary>
    /// Each of <paramref name="skeleton"/>'s bones in model space in its rest pose with the Customize+ profile <paramref name="plus"/>
    /// applied (<see cref="PhysicsPose.Shape"/>), by name; the bust is left out.
    /// </summary>
    private static Dictionary<string, MotionTransform> Shaped(SkeletonDescription skeleton, IReadOnlyDictionary<string, PhysicsPlusBone> plus)
    {
        var rest = MotionEvaluator.ModelSpace(skeleton, [.. skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))]);
        var frames = new Dictionary<string, PhysicsFrame>(StringComparer.Ordinal);
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var b = 0; b < skeleton.Bones.Length; b++)
        {
            var bone = skeleton.Bones[b];
            if (!frames.TryAdd(bone.Name, new PhysicsFrame(rest[b].Position, rest[b].Rotation, rest[b].Scale)))
                continue;
            parents[bone.Name] = bone.Parent >= 0 ? skeleton.Bones[bone.Parent].Name : string.Empty;
        }
        PhysicsPose.Shape(frames, name => parents.GetValueOrDefault(name, string.Empty), plus);
        return frames.ToDictionary(pair => pair.Key, pair => new MotionTransform(pair.Value.Position, pair.Value.Rotation, pair.Value.Scale), StringComparer.Ordinal);
    }
}
