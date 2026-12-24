using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Physics;

namespace InstantEdit.Ui;

/// <summary>
/// Idle, walk and run in GPose: your posed character walks or runs in place, so the physics can be
/// judged while it moves. Played through the shared GPose playback, the one the Timeline preview uses.
/// </summary>
internal sealed partial class PhysicsWindow
{
    private const int MotionCheckDelayMs = 600;
    private const string NotPosing = "Enter GPose to walk or run your character in place.";

    // As long as a walk waits for the Timeline preview's stop to redraw the character, as the loader waits.
    private const int RedrawPatienceMs = 10_000;

    private long motionCheckDue;
    // A walk or run waiting for the Timeline preview's stop it asked for: its removal and redraw, then the actor drawn again; with what the
    // playback played once the stop was asked, so a play by something else since is told from it. The wait runs on the framework update
    // (hooked only while a walk waits), so it goes on with the window folded or the plugin UI hidden.
    private (ushort Timeline, ushort Actor, Task Stopping, long Since, bool WasActive, ushort WasTimeline, bool WasOwned)? moveWaiting;
    private bool hooked;

    /// <summary>
    /// The Timeline's door for a play from here (cell 23): told the playback and the actor a walk or run is about to play on, it ends the
    /// preview and Live there first, keeping what plays, and returns the mod's removal still running, which the walk waits for.
    /// </summary>
    internal Func<Services.Animations.Preview.AnimationPlayback, ushort, Task?>? OutsidePlay { get; set; }

    private static float MotionsWidth => ImGui.GetFrameHeight() * 3 + ImGui.GetStyle().ItemSpacing.X * 2;

    private bool Moving => playback.Active && playback.Timeline is PhysicsMotions.Walk or PhysicsMotions.Run;

    private void DrawMotions()
    {
        var actor = service.PosedActor();
        var reason = !service.Posing ? NotPosing : actor is null ? "Couldn't find your posed character." : null;
        var playing = playback.Active ? playback.Timeline : (ushort)0;
        if (MotionButton("##physics-idle", FontAwesomeIcon.StreetView, !playback.Active, reason == null, reason ?? "Back to idle"))
        {
            // A walk still waiting for the Timeline preview's stop doesn't start after this.
            moveWaiting = null;
            if (playback.Active)
                playback.Stop();
        }
        ImGui.SameLine();
        if (MotionButton("##physics-walk", FontAwesomeIcon.Walking, playing == PhysicsMotions.Walk, reason == null, reason ?? "Walk in place"))
            Move(PhysicsMotions.Walk, actor!.Value);
        Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsWalk);
        ImGui.SameLine();
        if (MotionButton("##physics-run", FontAwesomeIcon.Running, playing == PhysicsMotions.Run, reason == null, reason ?? "Run in place"))
            Move(PhysicsMotions.Run, actor!.Value);
    }

    private void Move(ushort timeline, ushort actor)
    {
        moveWaiting = null;
        // The Timeline's preview and Live on this playback or actor end first; the walk plays once their stop has redrawn the character.
        Task? stopping;
        try { stopping = OutsidePlay?.Invoke(playback, actor); }
        catch (InvalidOperationException e)
        {
            Say(FeedbackSeverity.Warning, e.Message);
            return;
        }
        if (stopping is { IsCompleted: false })
        {
            moveWaiting = (timeline, actor, stopping, Environment.TickCount64, playback.Active, playback.Timeline, playback.OwnedReplay);
            if (!hooked)
            {
                framework.Update += WaitOnFramework;
                hooked = true;
            }
            return;
        }
        Play(timeline, actor, stopping);
    }

    /// <summary>Plays the walk or run; when the Timeline's stop before it failed, its errors show, every one, and it walks anyway.</summary>
    private void Play(ushort timeline, ushort actor, Task? stopped = null)
    {
        var failed = stopped is null ? null : Failures(stopped);
        if (!playback.Play(timeline, actorIndex: actor))
            Say(FeedbackSeverity.Warning, With(failed, playback.Error));
        else if (failed != null)
            Say(FeedbackSeverity.Warning, failed);
    }

    // The Timeline stop's errors, every one, when it failed (reading them observes the task); null when it didn't. One still running is
    // observed once it ends.
    private static string? Failures(Task stopping)
    {
        if (!stopping.IsCompleted)
        {
            _ = stopping.ContinueWith(static task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            return null;
        }
        return stopping is { IsFaulted: true, Exception: { } error } ? string.Join(" ", error.Flatten().InnerExceptions.Select(inner => inner.Message)) : null;
    }

    private static string With(string? failed, string text) => failed is null ? text : $"{failed} {text}";

    // Every framework update while a walk waits; the last one after the wait ended takes the hook off.
    private void WaitOnFramework(Dalamud.Plugin.Services.IFramework _)
    {
        MoveWhenDrawn();
        if (moveWaiting == null)
            Unhook();
    }

    private void Unhook()
    {
        if (!hooked)
            return;
        framework.Update -= WaitOnFramework;
        hooked = false;
    }

    /// <summary>
    /// Every framework update while it waits: a walk waiting for the Timeline preview's stop plays once the mod's removal and its redraw ran
    /// and the actor is drawn again, as the loader's play waits; after 10 s it doesn't. It is dropped when GPose ends, and when something else
    /// played on the playback meanwhile, which goes on playing: a play of the Timeline's own (a Preview or Live started there) after the stop
    /// gave the clip back, another timeline, or a play at all after the stop left the playback idle.
    /// </summary>
    private void MoveWhenDrawn()
    {
        if (moveWaiting is not { } waiting)
            return;
        if (!service.Posing)
        {
            moveWaiting = null;
            Say(FeedbackSeverity.Warning, With(Failures(waiting.Stopping), NotPosing));
            return;
        }
        // Silent: what took the playback shows itself; the stop's errors are only observed.
        if (playback.Active && (playback.OwnedReplay && !waiting.WasOwned || !waiting.WasActive || playback.Timeline != waiting.WasTimeline))
        {
            moveWaiting = null;
            _ = Failures(waiting.Stopping);
            return;
        }
        var drawn = playback.Drawn(waiting.Actor);
        if (waiting.Stopping.IsCompleted && drawn)
        {
            moveWaiting = null;
            Play(waiting.Timeline, waiting.Actor, waiting.Stopping);
            return;
        }
        if (Environment.TickCount64 - waiting.Since < RedrawPatienceMs)
            return;
        moveWaiting = null;
        Say(FeedbackSeverity.Warning, With(Failures(waiting.Stopping), drawn ? "The preview took too long to stop." : Services.Animations.AnimationEditService.NotDrawn));
    }

    /// <summary>
    /// A preview or save redraws your character. A walk should carry on, since the game keeps it on the
    /// character rather than its model; once after each redraw it starts again if it stopped.
    /// </summary>
    private void KeepMoving()
    {
        if (motionCheckDue == 0 || Environment.TickCount64 < motionCheckDue)
            return;
        motionCheckDue = 0;
        if (!Moving || service.PosedActor() is not { } actor)
            return;
        if (playback.BaseTimeline() is { } now && now != playback.Timeline)
            playback.Play(playback.Timeline, actorIndex: actor);
    }

    /// <summary> Closing the builder stands a walking or running character still again. </summary>
    private void StopMoving()
    {
        if (Moving)
            playback.Stop();
    }

    /// <summary> A square icon button, filled while its motion plays. </summary>
    private static bool MotionButton(string id, FontAwesomeIcon icon, bool active, bool enabled, string tooltip)
    {
        bool clicked;
        using (ImRaii.PushColor(ImGuiCol.Button, Theme.Selection, active).Push(ImGuiCol.ButtonHovered, Theme.WithAlpha(Theme.Selection, .85f), active))
        using (ImRaii.Disabled(!enabled))
            clicked = ImGuiComponents.IconButton(id, icon, new Vector2(ImGui.GetFrameHeight()));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(tooltip);
        return clicked && enabled;
    }
}
