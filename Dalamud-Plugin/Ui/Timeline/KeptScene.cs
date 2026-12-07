using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Actors;
using InstantEdit.Services.Animations;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The edits an earlier run kept, for every actor at once: each workspace keeps its own clip's (<see cref="TimelineAutosaver"/>), and this
/// keeps the scene around them (who was there, where, what they played). When the window opens it reads them once and asks in a popup,
/// in GPose when Partners were there; Restore brings them back as a save state load does (<see cref="SaveStateLoad.RestoreKept"/>),
/// an actor whose clip changed since coming back without it. Outside GPose only your edits can be kept, and only they come back.
/// </summary>
internal sealed class KeptScene(SaveStateLoad loads, PartnerService partners, Func<AnimationEditService?> animations,
    Func<WorkspaceKey, TimelineWorkspace> workspace, Func<IEnumerable<TimelineWorkspace>> workspaces, Action<Exception, string> warn)
{
    private enum Stage : byte { Idle, Reading, Waiting, Asking, Restoring, Told }

    private sealed record Earlier(TimelineSaveState? Scene, TimelineAutosave? Self, Dictionary<Guid, TimelineAutosave> Partners);

    private const string Title = "Restore last state###timeline-kept";
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    private Stage stage;
    private Task<Earlier?>? reading;
    private TimelineSaveState? offer;
    // The popup opens on the next draw, or closes there.
    private bool openAsked, closeAsked;
    // Outside GPose your clip comes back on its own.
    private bool restoringSelf;
    private string? problem;
    private IReadOnlyList<(Guid? Preset, string Text)> left = [];
    private DateTime restoreStarted;
    // This run's scene, kept while any actor has unsaved edits, and the last one written.
    private Task writing = Task.CompletedTask;
    private bool wrote;
    private DateTime wroteAt;
    private TimelineSaveState? lastScene;

    /// <summary>Whether no read of an earlier run's edits runs: until it ends, the workspaces keep none of theirs over them.</summary>
    public bool Read => reading is not { IsCompleted: false };

    /// <summary>
    /// Whether the workspace of <paramref name="preset"/> (null for yours) may keep its edits over its kept edits file: once the earlier run's
    /// are read, and not while the question about them, which may wait for GPose, still offers that actor's.
    /// </summary>
    public bool MayKeep(Guid? preset) => Read && !Offers(offer, preset);

    /// <summary>Whether <paramref name="offer"/> brings back kept edits of <paramref name="preset"/> (null for you).</summary>
    internal static bool Offers(TimelineSaveState? offer, Guid? preset) => offer?.Actors.Any(a => a.Preset == preset && a.Clip != null) == true;

    /// <summary>Whether the window waits with opening what plays: the kept edits are read, asked about or coming back.</summary>
    public bool Holds => stage is Stage.Reading or Stage.Asking or Stage.Restoring;

    /// <summary>The window opened: reads what an earlier run kept, to ask about it once.</summary>
    public void Opened()
    {
        Reset();
        if (animations() is not { } service)
            return;
        stage = Stage.Reading;
        reading = Task.Run(() => ReadEarlier(service.Journals));
    }

    /// <summary>The window closed, its edits saved or discarded: this run's scene goes, and an earlier run's not asked about is asked about next time.</summary>
    public void Closed()
    {
        writing.Wait();
        if (wrote && animations() is { } service)
            Clear(() => service.Journals.ClearKeptScene());
        wrote = false;
        lastScene = null;
        Reset();
    }

    /// <summary>The plugin unloads: keeps this run's scene now, not up to a minute late; the Partners are despawned already.</summary>
    public void Flush()
    {
        writing.Wait();
        if (Read && offer == null && animations() is { } service && workspaces().Any(w => w.HasUnsavedChanges))
            Write(service.Journals, SceneNow());
    }

    // The scene now, with the Partners gone since whose edits are still unsaved.
    private TimelineSaveState SceneNow()
    {
        var all = workspaces().ToArray();
        return lastScene = SaveStateSteps.KeepScene(loads.Scene(clips: false), lastScene,
            id => all.Any(w => w.Key.Preset == id && w.HasUnsavedChanges));
    }

    /// <summary>Once per framework update while the window is open, after the workspaces' own.</summary>
    public void Update()
    {
        Keep();
        switch (stage)
        {
            case Stage.Reading when reading is { IsCompleted: true } done:
                Offer(done);
                break;
            case Stage.Waiting when partners.Actors.InGPose:
                Ask();
                break;
            case Stage.Restoring when restoringSelf && !workspace(WorkspaceKey.Self).Restoring:
                restoringSelf = false;
                Restored(null, workspace(WorkspaceKey.Self).RestoreProblem is { } why ? [(null, $"You: {why}")] : []);
                break;
            case Stage.Restoring when restoringSelf && DateTime.UtcNow - restoreStarted > SaveStateSteps.RestoreTimeout:
                restoringSelf = false;
                Restored("The clips didn't load.", []);
                break;
        }
    }

    private void Reset()
    {
        if (stage is Stage.Asking or Stage.Restoring or Stage.Told)
            closeAsked = true;
        stage = Stage.Idle;
        reading = null;
        offer = null;
        openAsked = false;
        restoringSelf = false;
        problem = null;
        left = [];
    }

    private Earlier? ReadEarlier(AnimationJournalStore store)
    {
        TimelineSaveState? scene = null;
        try { scene = store.LoadKeptScene(); }
        catch (Exception e) when (e is not OutOfMemoryException) { warn(e, "Could not read the kept Timeline scene."); }
        var self = Load(store, WorkspaceKey.Self);
        var mates = new Dictionary<Guid, TimelineAutosave>();
        try
        {
            foreach (var id in store.KeptPartners())
                if (Load(store, new WorkspaceKey(id)) is { } clip)
                    mates[id] = clip;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { warn(e, "Could not list the Partners' kept timeline edits."); }
        return new Earlier(scene, self, mates);
    }

    private TimelineAutosave? Load(AnimationJournalStore store, WorkspaceKey key)
    {
        try { return store.LoadAutosave(key.IsSelf ? null : key.Id); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            warn(e, "Could not read the kept timeline edits.");
            return null;
        }
    }

    private void Offer(Task<Earlier?> done)
    {
        reading = null;
        var earlier = done.IsCompletedSuccessfully ? done.Result : null;
        // A close the unsaved edits held back opens the window again: what this run kept itself isn't offered.
        var own = workspaces().Where(w => w.KeepsOwnEdits).Select(w => w.Key.Preset).ToHashSet();
        offer = earlier == null ? null : SaveStateSteps.Kept(wrote ? null : earlier.Scene, own.Contains(null) ? null : earlier.Self,
            earlier.Partners.Where(p => !own.Contains(p.Key)).ToDictionary(), id => partners.Store.Presets.FirstOrDefault(p => p.Id == id)?.Name);
        if (offer == null)
            stage = Stage.Idle;
        // Partners come back in GPose only: the question waits for it.
        else if (offer.Actors.Any(a => a.Preset != null) && !partners.Actors.InGPose)
            stage = Stage.Waiting;
        else
            Ask();
    }

    private void Ask()
    {
        stage = Stage.Asking;
        openAsked = true;
    }

    /// <summary>
    /// Keeps this run's scene beside the workspaces' kept edits: at once, then once a minute while any actor has unsaved edits. Not while
    /// the earlier run's scene is offered.
    /// </summary>
    private void Keep()
    {
        if (!Read || offer != null || !writing.IsCompleted || loads.Busy || animations() is not { } service)
            return;
        var unsaved = workspaces().Any(w => w.HasUnsavedChanges);
        if (unsaved && (!wrote || DateTime.UtcNow - wroteAt >= Every))
        {
            var scene = SceneNow();
            wrote = true;
            wroteAt = DateTime.UtcNow;
            writing = Task.Run(() => Write(service.Journals, scene));
        }
        else if (!unsaved && wrote)
        {
            wrote = false;
            lastScene = null;
            Clear(() => service.Journals.ClearKeptScene());
        }
    }

    private void Write(AnimationJournalStore store, TimelineSaveState scene)
    {
        try { store.SaveKeptScene(scene); }
        catch (Exception e) when (e is not OutOfMemoryException) { warn(e, "Could not keep the Timeline scene."); }
    }

    private void Clear(Action clear)
    {
        try { clear(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { warn(e, "Could not remove the kept Timeline edits."); }
    }

    /// <summary>
    /// Removes the earlier run's kept edits of the actors <paramref name="keys"/> names (null for you), and its scene, leaving
    /// what this run keeps over them.
    /// </summary>
    private void ForgetEarlier(IEnumerable<Guid?> keys)
    {
        if (animations() is not { } service)
            return;
        var all = workspaces().ToArray();
        foreach (var key in keys.Select(preset => new WorkspaceKey(preset)))
            if (all.FirstOrDefault(w => w.Key == key) is not { KeepsOwnEdits: true })
                Clear(() => service.Journals.ClearAutosave(key.IsSelf ? null : key.Id));
        if (!wrote)
            Clear(() => service.Journals.ClearKeptScene());
    }

    private void StartRestore()
    {
        if (offer is not { } scene)
            return;
        problem = null;
        left = [];
        stage = Stage.Restoring;
        if (partners.Actors.InGPose)
        {
            // The load may end at once (Restored); it can't start while another runs.
            if (!loads.RestoreKept(scene, Restored) && stage == Stage.Restoring)
                stage = Stage.Asking;
            return;
        }
        // Outside GPose the offer is yours alone: Partners wait for GPose.
        if (scene.Actors.FirstOrDefault(a => a.Preset == null)?.Clip is not { } clip)
        {
            stage = Stage.Asking;
            return;
        }
        workspace(WorkspaceKey.Self).RestoreSaved(clip);
        restoringSelf = true;
        restoreStarted = DateTime.UtcNow;
    }

    private void Restored(string? stopped, IReadOnlyList<(Guid? Preset, string Text)> without)
    {
        if (stage != Stage.Restoring)
            return;
        problem = stopped;
        left = without;
        // Nothing on disk changes: edits that couldn't come back stay kept and are offered again at the next open.
        if (stopped == null && without.Count == 0)
        {
            Close();
            return;
        }
        stage = Stage.Told;
    }

    private void Close()
    {
        Reset();
        closeAsked = true;
    }

    /// <summary>The popup, at the window's own level: the question, then while it restores, then what didn't come back or why it stopped.</summary>
    public void Draw()
    {
        if (stage is not (Stage.Asking or Stage.Restoring or Stage.Told) && !closeAsked)
            return;
        if (openAsked)
        {
            openAsked = false;
            ImGui.OpenPopup(Title);
        }
        if (!ImGui.BeginPopupModal(Title, ImGuiWindowFlags.AlwaysAutoResize))
        {
            // Closed by something else than its buttons: it opens again while it still asks.
            if (!ImGui.IsPopupOpen(Title))
            {
                if (closeAsked)
                    closeAsked = false;
                else
                    openAsked = true;
            }
            return;
        }
        try
        {
            if (closeAsked)
            {
                closeAsked = false;
                ImGui.CloseCurrentPopup();
                return;
            }
            DrawContent();
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    private void DrawContent()
    {
        using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + Theme.Scaled(420));
        switch (stage)
        {
            case Stage.Asking when offer is { } scene:
                var names = string.Join(", ", scene.Actors.Where(a => a.Clip != null).Select(a => a.Preset == null ? "You" : a.Name));
                ImGui.TextUnformatted($"Found unsaved edits from {scene.SavedUtc.ToLocalTime():g}: {names}.");
                if (workspaces().Any(w => w.HasUnsavedChanges))
                    ImGui.TextColored(Theme.Warning, "Your current unsaved edits will be lost.");
                ImGui.Spacing();
                var blocked = loads.Busy ? "Wait for the save state to finish loading." : loads.Blocker();
                using (ImRaii.Disabled(blocked != null))
                    if (ImGui.Button("Restore"))
                        StartRestore();
                ImGui.SameLine();
                if (ImGui.Button("Discard"))
                {
                    ForgetEarlier(scene.Actors.Select(a => a.Preset));
                    Close();
                }
                if (blocked != null)
                    ImGui.TextColored(Theme.Muted, blocked);
                break;
            case Stage.Restoring:
                ImGui.TextColored(Theme.Muted, "Restoring");
                break;
            case Stage.Told:
                if (problem != null)
                    ImGui.TextColored(Theme.Error, problem);
                else
                {
                    ImGui.TextUnformatted("These edits couldn't be restored and have been kept.");
                    foreach (var (_, text) in left)
                        ImGui.TextColored(Theme.Warning, text);
                }
                ImGui.Spacing();
                if (problem != null && offer is { } stopped)
                {
                    if (ImGui.Button("Discard"))
                    {
                        ForgetEarlier(stopped.Actors.Select(a => a.Preset));
                        Close();
                    }
                    ImGui.SameLine();
                }
                if (ImGui.Button("Close"))
                    Close();
                break;
        }
    }
}
