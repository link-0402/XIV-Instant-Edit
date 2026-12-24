using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Actors;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// Saves the Timeline scene to a save state file and loads one back: You and every Partner, the game animation each plays,
/// the open clips with their unsaved edits and the playhead. A load checks the presets and the clips of You and the Partners
/// already there first, changing nothing when that fails, then spawns, checks the clips of the Partners it spawned (Penumbra
/// resolves only through a collection some actor uses), places and restores over several frames.
/// </summary>
/// <param name="workspace">The workspace of an actor, made when it has none yet.</param>
/// <param name="moved">A Partner was placed: its playback forgets the draw offset it found.</param>
/// <param name="retarget">Points a restored clip at the actor its workspace has now.</param>
/// <param name="settings">The plugin's settings and how to save them, which keep the folder last used; null until attached.</param>
internal sealed class SaveStateLoad(PartnerService partners, Func<WorkspaceKey, TimelineWorkspace> workspace,
    Func<IEnumerable<TimelineWorkspace>> workspaces, Func<TimelineWorkspace> shown, Func<AnimationEditService?> animations,
    TimelinePlayGroup group, Action<Guid> moved, Action<TimelineWorkspace> retarget, Action<Exception, string> warn,
    Func<(Configuration Config, Action Save)?> settings)
{
    internal enum Stage : byte { Idle, Asking, Checking, Spawning, CheckingSpawned, Restoring }

    private const string Filter = "Save states{" + TimelineSaveStateFile.Extension + "}";
    private Stage stage;
    private TimelineSaveState? state;
    private Task<(string? Problem, Guid Own, IReadOnlyList<(SaveStateActor Actor, string Problem)> Skips)>? check;
    private Task<(string? Problem, IReadOnlyList<(SaveStateActor Actor, string Problem)> Skips)>? spawnedCheck;
    // Kept edits restored (RestoreKept): told how it went instead of Error, with the actors left without their clip and why.
    private Action<string?, IReadOnlyList<(Guid? Preset, string Text)>>? keptDone;
    private readonly List<(Guid? Preset, string Text)> skipped = [];
    private Guid own;
    // The Partners the load spawns: their clips are checked once they are there.
    private HashSet<Guid> spawning = [];
    private DateTime checkStarted, spawnStarted, spawnedCheckStarted, restoreStarted;
    private bool settled;
    // The workspaces whose clips a load restores, their actor's name, and the emote it plays over its base once its clip is back.
    private readonly List<(TimelineWorkspace Workspace, string Name, ushort Overlay)> restoring = [];

    // The file Save picked that already exists, until Replace or Keep it is pressed.
    private string? replacing;

    public bool Busy => stage != Stage.Idle;

    public string? Error { get; private set; }

    /// <summary>The two dock buttons, after the actor list's + button.</summary>
    public void DrawButtons()
    {
        if (Lu.IconButton("##save-state", FontAwesomeIcon.Save, "Save state", !Busy))
            Save();
        ImGui.SameLine();
        var inGPose = partners.Actors.InGPose;
        if (Lu.IconButton("##load-state", FontAwesomeIcon.FolderOpen, inGPose ? "Load state" : "Load state (GPose only)", !Busy && inGPose))
            Load();
    }

    /// <summary>The error of the last save or load, a running load's progress with Cancel, and the question before unsaved edits are lost.</summary>
    public void Draw()
    {
        if (Error is { } error)
        {
            Lu.Banner("##save-state-error", LinkUi.Severity.Error, error);
            ImGui.Spacing();
        }
        if (replacing is { } file)
        {
            Lu.Banner("##save-state-exists", LinkUi.Severity.Warning, $"{Path.GetFileName(file)} already exists");
            using (ImRaii.Disabled(Busy))
            {
                if (ImGui.Button("Replace##save-state"))
                {
                    replacing = null;
                    Write(file);
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Keep##save-state"))
                replacing = null;
            ImGui.Spacing();
        }
        if (SaveStateSteps.Progress(stage) is { } progress)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, progress);
            if (SaveStateSteps.Cancelled(stage) is { } cancelled)
            {
                ImGui.SameLine(0, Theme.Gap);
                if (ImGui.SmallButton("Cancel##save-state"))
                    Fail(cancelled);
            }
            ImGui.Spacing();
        }
        if (stage != Stage.Asking)
            return;
        Lu.Banner("##save-state-unsaved", LinkUi.Severity.Warning, "Your current unsaved edits will be lost.");
        if (ImGui.Button("Load##save-state"))
            StartCheck();
        ImGui.SameLine();
        if (ImGui.Button("Keep editing##save-state"))
            Stop();
        ImGui.Spacing();
    }

    public void Save()
    {
        if (Busy)
            return;
        Error = null;
        replacing = null;
        shown().Session.FileDialog.SaveFileDialog("Save state", Filter, "Scene", TimelineSaveStateFile.Extension, (success, path) =>
        {
            if (!success || string.IsNullOrEmpty(path) || Busy)
                return;
            Remember(path);
            if (File.Exists(path))
                replacing = path;
            else
                Write(path);
        }, StartFolder());
    }

    private void Write(string path)
    {
        try
        {
            if (Snapshot() is { } scene)
                TimelineSaveStateFile.Write(path, scene);
        }
        catch (Exception e)
        {
            warn(e, "Could not write the save state.");
            Error = "Saving failed";
        }
    }

    // The folder last saved to or loaded from, while it exists; null leaves the dialog's own.
    private string? StartFolder() =>
        settings() is { Config.SaveStateFolder: { Length: > 0 } folder } && Directory.Exists(folder) ? folder : null;

    private void Remember(string file)
    {
        if (settings() is not { } kept || Path.GetDirectoryName(file) is not { Length: > 0 } folder || folder == kept.Config.SaveStateFolder)
            return;
        kept.Config.SaveStateFolder = folder;
        kept.Save();
    }

    public void Load()
    {
        if (Busy || !partners.Actors.InGPose)
            return;
        Error = null;
        replacing = null;
        shown().Session.FileDialog.OpenFileDialog("Load state", Filter, (success, files) =>
        {
            if (!success || files.Count == 0 || Busy || !partners.Actors.InGPose)
                return;
            Remember(files[0]);
            if (Blocker() is { } blocked)
            {
                Error = blocked;
                return;
            }
            try { state = TimelineSaveStateFile.Read(files[0]); }
            catch (InvalidDataException e) { Error = e.Message; return; }
            catch (Exception e)
            {
                warn(e, "Could not read the save state.");
                Error = "Could not read the file";
                return;
            }
            if (workspaces().Any(w => w.HasUnsavedChanges))
                stage = Stage.Asking;
            else
                StartCheck();
        }, 1, StartFolder(), false);
    }

    /// <summary>Why the scene can't be saved or replaced now: a clip busy, a Partner spawning or Edit face open.</summary>
    internal string? Blocker()
    {
        var all = workspaces().ToArray();
        var stages = partners.Store.Presets.Select(preset => partners.Find(preset.Id)).OfType<PartnerView>().Select(view => view.Stage);
        return SaveStateSteps.SaveBlocker(all.Any(w => w.ClipBusy), stages, all.Any(w => w.EditingFace));
    }

    /// <summary>The scene now, or null with why not in <see cref="Error"/>.</summary>
    private TimelineSaveState? Snapshot()
    {
        if (Blocker() is { } blocked)
        {
            Error = blocked;
            return null;
        }
        return Scene(clips: true);
    }

    /// <summary>
    /// The scene now: You and the Partners there, where they stand and what they play, the playhead, and with <paramref name="clips"/> each
    /// open clip with its edits. Without, it is what the kept edits come back in (<see cref="KeptScene"/>).
    /// </summary>
    internal TimelineSaveState Scene(bool clips)
    {
        var present = partners.Store.Presets.Select(preset => (preset.Id, View: partners.Find(preset.Id))).Where(p => p.View != null).ToList();
        var self = workspace(WorkspaceKey.Self);
        var actors = new List<SaveStateActor>
            { new(null, "You", Vector3.Zero, 0, self.PlayingTimeline(), clips ? self.SaveStateClip() : null, Overlay(self)) };
        foreach (var (id, view) in present)
        {
            var partner = workspace(new WorkspaceKey(id));
            var (offset, yaw) = partners.Placement(id) ?? (Vector3.Zero, 0f);
            actors.Add(new SaveStateActor(id, view!.Name, offset, yaw, partner.PlayingTimeline(), clips ? partner.SaveStateClip() : null, Overlay(partner)));
        }
        var playhead = group.Grouped ? group.SharedSeconds : (shown().Session.Editor?.ShownPlayhead ?? 0) / TimelineDocument.Fps;
        return new TimelineSaveState(TimelineSaveState.CurrentFormat, DateTime.UtcNow, playhead, [.. actors]);
    }

    /// <summary>
    /// Brings kept edits back as a load does, without asking about unsaved edits (the popup said so). A clip that changed since, or whose
    /// collection is unknown, is left out and its actor comes back without it; <paramref name="done"/> gets the problem that stopped the
    /// load, or null, and the actors left out with why. False while it can't start: another load running, or outside GPose.
    /// </summary>
    internal bool RestoreKept(TimelineSaveState scene, Action<string?, IReadOnlyList<(Guid? Preset, string Text)>> done)
    {
        if (Busy || !partners.Actors.InGPose)
            return false;
        Error = null;
        state = scene;
        keptDone = done;
        skipped.Clear();
        StartCheck();
        return true;
    }

    private void StartCheck()
    {
        if (state is not { } scene || animations() is not { } service)
        {
            Fail("Animation editing is unavailable");
            return;
        }
        if (Blocker() is { } blocked)
        {
            Fail(blocked);
            return;
        }
        stage = Stage.Checking;
        var selfIndex = workspace(WorkspaceKey.Self).Session.ActorIndex ?? (ushort)YourCopy.Index;
        var presets = partners.Store.Presets;
        var later = spawning = scene.Actors.Where(a => a.Preset is { } id && partners.Find(id) == null).Select(a => a.Preset!.Value).ToHashSet();
        var kept = keptDone != null;
        check = Task.Run(async () =>
        {
            var collection = await service.CollectionOfAsync(selfIndex);
            IReadOnlyList<(SaveStateActor Actor, string Problem)> skips = [];
            var unknown = scene.Actors.FirstOrDefault(a => a.Preset == null && a.Clip != null);
            if (collection == null && unknown != null)
            {
                if (!kept)
                    return ("Could not find your collection", Guid.Empty, skips);
                skips = [(unknown, "Could not find your collection")];
            }
            var checkedScene = skips.Count > 0 ? SaveStateSteps.WithoutClips(scene, [null]) : scene;
            Func<Guid, PartnerPreset?> preset = id => presets.FirstOrDefault(p => p.Id == id);
            Func<Guid, string, Task<AnimationResource>> read = (c, path) => service.ReadResourceAsync(c, path, CancellationToken.None);
            Func<SaveStateActor, bool> here = a => a.Preset is not { } id || !later.Contains(id);
            // Kept edits: a gone preset still stops it, a changed clip leaves its actor out.
            var problem = await SaveStateCheck.FirstProblemAsync(checkedScene, preset, collection ?? Guid.Empty, read, kept ? _ => false : here);
            if (kept && problem == null)
                skips = [.. skips, .. await SaveStateCheck.ClipProblemsAsync(checkedScene, preset, collection ?? Guid.Empty, read, here)];
            return (problem, collection ?? Guid.Empty, skips);
        });
        checkStarted = DateTime.UtcNow;
    }

    /// <summary>Kept edits: the actors <paramref name="skips"/> names come back without their clip, and the popup says why.</summary>
    private void Skip(IReadOnlyList<(SaveStateActor Actor, string Problem)> skips)
    {
        if (skips.Count == 0)
            return;
        state = SaveStateSteps.WithoutClips(state!, skips.Select(s => s.Actor.Preset));
        skipped.AddRange(skips.Select(s => (s.Actor.Preset, $"{(s.Actor.Preset == null ? "You" : s.Actor.Name)}: {s.Problem}")));
    }

    /// <summary>Checks the clips of the Partners the load spawned, now that Penumbra resolves through their collections.</summary>
    private void CheckSpawned()
    {
        if (animations() is not { } service)
        {
            Fail("Animation editing is unavailable");
            return;
        }
        var scene = state!;
        var presets = partners.Store.Presets;
        var ownCollection = own;
        var later = spawning;
        var kept = keptDone != null;
        spawnedCheck = Task.Run(async () =>
        {
            Func<Guid, PartnerPreset?> preset = id => presets.FirstOrDefault(p => p.Id == id);
            Func<Guid, string, Task<AnimationResource>> read = (c, path) => service.ReadResourceAsync(c, path, CancellationToken.None);
            Func<SaveStateActor, bool> spawned = a => a.Preset is { } id && later.Contains(id);
            IReadOnlyList<(SaveStateActor Actor, string Problem)> none = [];
            return kept
                ? ((string?)null, await SaveStateCheck.ClipProblemsAsync(scene, preset, ownCollection, read, spawned))
                : (await SaveStateCheck.FirstProblemAsync(scene, preset, ownCollection, read, spawned), none);
        });
        spawnedCheckStarted = DateTime.UtcNow;
        stage = Stage.CheckingSpawned;
    }

    private void CheckedSpawned()
    {
        if (spawnedCheck is not { IsCompleted: true } done)
        {
            // A check that never ends stops the load; the spawned Partners stay.
            if (SaveStateSteps.SpawnedCheckWait(partners.Actors.InGPose, DateTime.UtcNow - spawnedCheckStarted) is { } stopped)
                Fail(stopped);
            return;
        }
        spawnedCheck = null;
        if (!partners.Actors.InGPose)
        {
            Fail("Left GPose");
            return;
        }
        if (!done.IsCompletedSuccessfully)
        {
            warn(done.Exception!, "The save state check failed.");
            Fail("Could not check the save state");
            return;
        }
        if (done.Result.Problem is { } problem)
        {
            Fail(problem);
            return;
        }
        Skip(done.Result.Skips);
        Restore();
    }

    /// <summary>Once per framework update, after the workspaces' own: moves the load on.</summary>
    public void Update()
    {
        try
        {
            switch (stage)
            {
                case Stage.Checking: Checked(); break;
                case Stage.Spawning: Spawned(); break;
                case Stage.CheckingSpawned: CheckedSpawned(); break;
                case Stage.Restoring: Restored(); break;
            }
        }
        catch (Exception e)
        {
            warn(e, "The save state load failed.");
            Fail("Loading failed");
        }
    }

    private void Checked()
    {
        if (state is not { } scene)
            return;
        if (check is not { IsCompleted: true } done)
        {
            if (SaveStateSteps.CheckWait(partners.Actors.InGPose, DateTime.UtcNow - checkStarted) is { } stopped)
                Fail(stopped);
            return;
        }
        check = null;
        if (!done.IsCompletedSuccessfully)
        {
            warn(done.Exception!, "The save state check failed.");
            Fail("Could not check the save state");
            return;
        }
        if (done.Result.Problem is { } problem)
        {
            Fail(problem);
            return;
        }
        own = done.Result.Own;
        Skip(done.Result.Skips);
        scene = state!;
        var present = partners.Store.Presets.Where(p => partners.Find(p.Id) != null).Select(p => p.Id);
        var (despawn, spawn) = SaveStateSteps.Roster(scene, present);
        foreach (var id in despawn)
            partners.Despawn(id);
        foreach (var id in spawn)
        {
            var preset = partners.Store.Presets.First(p => p.Id == id);
            if (partners.Spawn(preset) is { } refusal)
            {
                Fail($"{preset.Name}: {refusal}");
                return;
            }
        }
        spawnStarted = DateTime.UtcNow;
        settled = false;
        stage = Stage.Spawning;
    }

    private void Spawned()
    {
        var scene = state!;
        if (SaveStateSteps.SpawnWait(scene, id => partners.Find(id)?.Stage, partners.Actors.InGPose, DateTime.UtcNow - spawnStarted,
                out var ready) is { } problem)
        {
            Fail(problem);
            return;
        }
        if (!ready)
            return;
        // One more frame, so the window ties each Partner's workspace to its new actor first.
        if (!settled)
        {
            settled = true;
            return;
        }
        if (scene.Actors.Any(a => a.Clip != null && a.Preset is { } id && spawning.Contains(id)))
            CheckSpawned();
        else
            Restore();
    }

    /// <summary>Places the Partners and opens every clip again.</summary>
    private void Restore()
    {
        var scene = state!;
        restoring.Clear();
        foreach (var actor in scene.Actors)
        {
            var key = actor.Preset is { } id ? new WorkspaceKey(id) : WorkspaceKey.Self;
            if (actor.Preset is { } placed)
            {
                if (partners.Place(placed, actor.Offset, actor.Yaw) is { } refusal)
                {
                    Fail($"{actor.Name}: {refusal}");
                    return;
                }
                moved(placed);
            }
            var target = workspace(key);
            var overlay = SaveStateSteps.Overlay(actor);
            if (actor.Clip is { } clip)
            {
                var preset = actor.Preset is { } pid ? partners.Store.Presets.FirstOrDefault(p => p.Id == pid) : null;
                var collection = SaveStateCheck.CollectionFor(actor, preset, own);
                target.RestoreSaved(clip with { Capture = clip.Capture with { CollectionId = collection } });
                restoring.Add((target, actor.Preset == null ? "You" : actor.Name, overlay.Restored));
            }
            else
            {
                target.PlayVanilla(actor.Timeline);
                // An upper body or additive emote goes back over its base.
                PlayOverlay(target, overlay.Now);
            }
        }
        restoreStarted = DateTime.UtcNow;
        stage = Stage.Restoring;
    }

    // The upper body or additive emote the workspace's actor plays over its base; 0 for none.
    private static ushort Overlay(TimelineWorkspace workspace) =>
        workspace.Session.ActorIndex is { } index ? workspace.Session.Playback.OverlayAt(index) : (ushort)0;

    // Plays the upper body or additive emote `overlay` over the base of the workspace's actor; none for 0.
    private static void PlayOverlay(TimelineWorkspace workspace, ushort overlay)
    {
        if (overlay != 0 && workspace.Session.ActorIndex is { } index)
            workspace.PlayGameClip(overlay, index);
    }

    private void Restored()
    {
        if (SaveStateSteps.RestoreWait(restoring.Any(r => r.Workspace.Restoring), partners.Actors.InGPose, DateTime.UtcNow - restoreStarted,
                out var done) is { } problem)
        {
            Fail(problem);
            return;
        }
        if (!done)
            return;
        // Kept edits: a clip that didn't come back leaves its actor without it.
        var failed = restoring.Where(r => r.Workspace.RestoreProblem != null).ToList();
        if (failed.Count > 0 && keptDone == null)
        {
            Fail($"{failed[0].Name}: {failed[0].Workspace.RestoreProblem}");
            return;
        }
        skipped.AddRange(failed.Select(r => (r.Workspace.Key.Preset, $"{r.Name}: {r.Workspace.RestoreProblem}")));
        foreach (var (restored, _, overlay) in restoring)
        {
            retarget(restored);
            // Opening the clip may have stopped what its actor played: its emote over the base goes back now.
            PlayOverlay(restored, overlay);
        }
        // Every editor and the group: the group's next update puts its own time back on the clips it holds.
        var seconds = state!.PlayheadSeconds;
        foreach (var editor in restoring.Select(r => r.Workspace.Session.Editor).Append(shown().Session.Editor).OfType<TimelineEditor>())
            editor.MoveTo((int)MathF.Round(seconds * TimelineDocument.Fps));
        group.SetFrame(seconds);
        Finish(null);
    }

    private void Fail(string problem) => Finish(problem);

    /// <summary>The load ends: with <paramref name="problem"/> in <see cref="Error"/>, or told to the kept edits' popup.</summary>
    private void Finish(string? problem)
    {
        var done = keptDone;
        var left = skipped.ToArray();
        if (done == null)
            Error = problem;
        Stop();
        done?.Invoke(problem, left);
    }

    /// <summary>The window closed: a load under way or waiting for an answer is dropped. Partners it already spawned stay.</summary>
    public void Closed() => Stop();

    private void Stop()
    {
        stage = Stage.Idle;
        state = null;
        check = null;
        spawnedCheck = null;
        spawning = [];
        restoring.Clear();
        keptDone = null;
        skipped.Clear();
    }
}
