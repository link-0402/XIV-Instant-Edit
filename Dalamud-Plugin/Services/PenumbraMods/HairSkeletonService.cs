using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Physics;
using InstantEdit.Services.Skeletons;
using static InstantEdit.Services.PenumbraMods.FrameworkThread;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// <see cref="HairSkeletonFiles"/> with the game's files, the framework thread for Havok and the
/// plugin's records. Everything after the model write turns a failure into a warning.
/// </summary>
internal sealed class HairSkeletonService(
    IFramework framework,
    IPluginLog log,
    IDataManager data,
    PenumbraIpc ipc,
    EstEntryStore estStore,
    HairSkeletonStore store)
{
    /// <summary>Your character's gender-race code, or null when it isn't there; set once the physics builder exists.</summary>
    public Func<Task<int?>>? PlayerRace { get; set; }

    /// <summary>Measures your body, for the chest and butt shapes of your race's hair physics; set with <see cref="PlayerRace"/>.</summary>
    public Func<CancellationToken, Task<PhysicsBodyMeasure>>? MeasureBody { get; set; }

    /// <summary>
    /// Build the model's skeleton files for every race it is used as hair for. Call it off the framework
    /// thread: Havok is marshalled onto it and waited for.
    /// </summary>
    public async Task<(HairSkeletonPlan? Plan, string? Error)> PrepareAsync(
        HairSkeletonRequest rig, string modFolder, string modDirectory, string modelRelativePath)
    {
        try
        {
            var modRoot = await framework.RunOnFrameworkThread(ipc.GetModDirectory).ConfigureAwait(false);
            await LeaveFrameworkThread();
            if (string.IsNullOrWhiteSpace(modRoot))
                throw new InvalidDataException("The Penumbra mod folder is unavailable.");
            var measureNotes = new List<string>();
            var player = await MeasureAsync(modFolder, modelRelativePath, measureNotes).ConfigureAwait(false);
            await LeaveFrameworkThread();
            var sources = new HairSkeletonSources(
                path => data.GetFile(path)?.Data,
                data.FileExists,
                (template, bones) => framework.RunOnFrameworkThread(() => HairSkeletonWriter.Write(template, bones))
                    .GetAwaiter().GetResult(),
                template => framework.RunOnFrameworkThread(() => HairSkeletonWriter.TemplateKao(template))
                    .GetAwaiter().GetResult(),
                // This mod's own skeletons are no clash.
                () => HairSkeletonIds.TakenByOthers(modRoot, modFolder, modDirectory),
                Random.Shared,
                BodyRest);
            var plan = await Task.Run(() => HairSkeletonFiles.Prepare(
                rig, modFolder, modDirectory, modelRelativePath, sources, store, player)).ConfigureAwait(false);
            return (measureNotes.Count > 0 ? plan with { Notes = [.. plan.Notes, .. measureNotes] } : plan, null);
        }
        catch (InvalidDataException e)
        {
            // A refusal of the user's rig or mod, not a fault: no stack trace.
            log.Warning("Could not build the hair skeleton: {Message}", e.Message);
            return (null, $"The hair skeleton could not be built: {e.Message}");
        }
        catch (Exception e)
        {
            log.Error(e, "Could not build the hair skeleton.");
            return (null, $"The hair skeleton could not be built: {e.Message}");
        }
    }

    /// <summary>
    /// Your body, measured once, when your race is one the model is hair for; null otherwise. A measurement that
    /// fails only leaves out the chest and butt shapes, with a note; its own note and warnings go to <paramref name="notes"/>.
    /// </summary>
    private async Task<HairPlayerBody?> MeasureAsync(string modFolder, string modelRelativePath, List<string> notes)
    {
        if (PlayerRace is not { } playerRace || MeasureBody is not { } measure)
            return null;
        int? race = null;
        try
        {
            race = await playerRace().ConfigureAwait(false);
            if (race is null)
            {
                notes.Add("Could not measure the body, so the hair has no chest or butt shapes.");
                return null;
            }
            if (!HairSkeletonFiles.Races(modFolder, modelRelativePath).Contains(race.Value))
                return null;
            var measured = await measure(CancellationToken.None).ConfigureAwait(false);
            if (measured.Note.Length > 0)
                notes.Add(measured.Note);
            notes.AddRange(measured.Warnings);
            return new HairPlayerBody(race.Value, measured.Body, measured.Skeleton, measured.Shape);
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not measure your body for the hair physics.");
            notes.Add(race is { } known
                ? $"Could not measure the body for c{known:D4}, so its hair has no chest or butt shapes."
                : "Could not measure the body, so the hair has no chest or butt shapes.");
            return null;
        }
    }

    /// <summary>
    /// A race's body bones at rest in model space, from the game's base skeleton; null when it can't be read.
    /// Havok reads it on the framework thread, which this waits for.
    /// </summary>
    private IReadOnlyDictionary<string, PhysicsFrame>? BodyRest(int race)
    {
        var path = PhysicsPaths.BodySkeleton((ushort)race);
        try
        {
            if (data.GetFile(path)?.Data is not { } bytes)
                return null;
            var skeleton = framework.RunOnFrameworkThread(() => AnimationSkeleton.Inspect(bytes)).GetAwaiter().GetResult();
            return PhysicsBody.RestPose(PhysicsSkeleton.From(skeleton));
        }
        catch (Exception e)
        {
            // Only the back anchor needs it, so a failure never stops the export.
            log.Warning(e, "Could not read the body skeleton {Path} for the hair physics.", path);
            return null;
        }
    }

    /// <summary>
    /// Why the mod's hair skeleton can't be kept for the rig's weights (<see cref="HairSkeletonFiles.KeptSkeletonIssue"/>),
    /// or null when it fits. Call it off the framework thread: Havok reads the skeletons on it, which this waits for.
    /// </summary>
    public async Task<string?> KeptSkeletonIssueAsync(HairSkeletonRequest rig, string modFolder, string modDirectory, string modelRelativePath)
    {
        try
        {
            return await Task.Run(() => HairSkeletonFiles.KeptSkeletonIssue(
                rig, modFolder, modDirectory, modelRelativePath, store, BoneNames)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            log.Error(e, "Could not check the hair skeleton.");
            return $"The hair skeleton could not be checked: {e.Message}";
        }
    }

    /// <summary>A skeleton file's bone names, read by Havok on the framework thread; null when it can't be read.</summary>
    private IReadOnlyCollection<string>? BoneNames(byte[] bytes)
    {
        try
        {
            return framework.RunOnFrameworkThread(() => AnimationSkeleton.Inspect(bytes).Bones.Select(bone => bone.Name).ToArray())
                .GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not read the bones of a hair skeleton in the mod.");
            return null;
        }
    }

    /// <summary>Write and map a prepared skeleton; returns its notes and warnings, and throws when it isn't written.</summary>
    public List<string> Apply(HairSkeletonPlan plan, string modFolder, string modDirectory, string modelRelativePath)
        => HairSkeletonFiles.Apply(plan, modFolder, modDirectory, modelRelativePath, store, estStore);

    /// <summary>Write and map a prepared skeleton; returns its notes and warnings.</summary>
    public List<string> TryApply(HairSkeletonPlan plan, string modFolder, string modDirectory, string modelRelativePath)
    {
        try
        {
            return Apply(plan, modFolder, modDirectory, modelRelativePath);
        }
        catch (Exception e)
        {
            log.Error(e, "Could not write the hair skeleton.");
            return [$"The hair skeleton could not be written: {e.Message}"];
        }
    }

    /// <summary>Take back the skeleton an earlier export made for the model; nothing without a record.</summary>
    public List<string> TryRemove(string modFolder, string modDirectory, string modelRelativePath)
    {
        try
        {
            return HairSkeletonFiles.Remove(modFolder, modDirectory, modelRelativePath, store, estStore);
        }
        catch (Exception e)
        {
            log.Error(e, "Could not remove the hair skeleton.");
            return [$"The hair skeleton could not be removed: {e.Message}"];
        }
    }

    /// <summary>The model's hair skeleton as a backup carries it; null when it can't be read.</summary>
    public JsonObject? TryCaptureState(string modFolder, string modDirectory, string modelRelativePath)
    {
        try
        {
            return HairSkeletonFiles.CaptureState(modFolder, modDirectory, modelRelativePath, store);
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not read the hair skeleton to keep with the backup.");
            return null;
        }
    }

    /// <summary>Put back the hair skeleton a backup carries; returns the warnings.</summary>
    public List<string> TryRestoreState(string modFolder, string modDirectory, string modelRelativePath, JsonObject state)
    {
        try
        {
            return HairSkeletonFiles.RestoreState(modFolder, modDirectory, modelRelativePath, state, store);
        }
        catch (Exception e)
        {
            log.Error(e, "Could not restore the backup's hair skeleton.");
            return [$"The backup's hair skeleton could not be restored: {e.Message}"];
        }
    }
}
