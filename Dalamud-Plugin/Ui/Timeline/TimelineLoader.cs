using System.Collections.Immutable;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Animations;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The loader: any emote, idle, sitting or lying pose, movement track, expression or other timeline,
/// played on the GPose actor. Once the listener hears it, its timeline opens (<paramref name="open"/>).
/// Only GPose actors are touched, and Stop or leaving GPose puts them back as the preview does. Its search and group are the
/// window's (<see cref="WindowLayout"/>), the same for every actor. With Append ticked a click adds the animation to the end of the
/// open timeline instead (<paramref name="motion"/>), and nothing is played or opened.
/// </summary>
/// <param name="open">Opens the timeline of a capture's clip, or of its startup.</param>
/// <param name="afterStop">Told after the loader's play stopped the preview whether that ended Live, which then ends on every actor.</param>
internal sealed class TimelineLoader(TimelineSession session, TimelinePreview timelinePreview, WindowLayout layout, BlenderMotionPanel motion,
    Action<AnimationCapture, bool> open, Action<bool> afterStop)
{
    // How long the loader waits before it says the listener hasn't heard the animation.
    private static readonly TimeSpan LoaderPatience = TimeSpan.FromSeconds(6);

    private Task<ImmutableArray<AnimationLibraryItem>>? libraryTask;
    private ImmutableArray<AnimationLibraryItem> library = [];
    private string? libraryError;
    // The list shown for one library, group and search.
    private (ImmutableArray<AnimationLibraryItem> Library, AnimationLibraryGroup Group, string Search, AnimationLibraryItem[] Rows)? loaderRows;
    // What the loader played and waits for the listener to hear, on which actor and since when.
    private (AnimationLibraryItem Item, ushort Actor, DateTime Since)? loaderWaiting;
    // The check that the clicked row's animation fits the actor's skeleton, before it plays. No Problem yet: the check waits for the
    // preview's stop to redraw the actor and for it to be drawn again.
    private (AnimationLibraryItem Item, ushort Actor, Task<string?>? Problem)? loaderChecking;
    // How long a click waits for the preview's stop to redraw the actor before it gives up.
    private static readonly TimeSpan RedrawPatience = TimeSpan.FromSeconds(10);
    private string? loaderMessage;

    /// <summary>Whether the loader is checking or waiting to hear what it played: the clip it opens then takes the actor.</summary>
    public bool Waiting => loaderWaiting != null || loaderChecking != null;
    // The line DrawStatus draws where the window has no status line of its own.
    private readonly StatusLine statusLine = new();

    /// <summary> Stops waiting for what the loader played, and drops its message, when the window closes. </summary>
    public void Reset()
    {
        loaderWaiting = null;
        loaderChecking = null;
        loaderMessage = null;
    }

    /// <summary>The GPose actor the loader plays on now; null outside GPose or while it can't be read.</summary>
    private ushort? ActorNow()
    {
        try { return session.Playback.ActorIndex(); }
        catch (InvalidOperationException) { return null; }
    }

    private void EnsureLibrary()
    {
        // A failed read is not started again every frame; its error stays shown.
        if (libraryTask != null || !library.IsEmpty || libraryError != null)
            return;
        libraryTask = Task.Run(() => AnimationLibrary.Read(session.Data));
    }

    public void PollLibrary()
    {
        if (libraryTask is not { IsCompleted: true } task)
            return;
        libraryTask = null;
        if (task.IsCompletedSuccessfully)
            library = task.Result;
        else
        {
            libraryError = TimelineSession.ErrorText(task.Exception);
            session.Log.Warning(task.Exception!, "Could not read the animation list.");
        }
    }

    /// <summary> The loader's search, group and list, <paramref name="height"/> tall, then why nothing can play when it can't. </summary>
    public void Draw(float height)
    {
        EnsureLibrary();
        PollLibrary();
        var start = ImGui.GetCursorPosY();
        var top = ImGui.GetCursorScreenPos();
        var available = timelinePreview.PlaybackAvailable(out var reason);
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##loader-search", "Search all animations", ref layout.LoaderSearch, 128);
        var searching = layout.LoaderSearch.Trim().Length > 0;
        // Append sits to the right of the group, on its line.
        var toggle = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize("Append").X;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(60), ImGui.GetContentRegionAvail().X - toggle - ImGui.GetStyle().ItemSpacing.X));
        using (ImRaii.Disabled(searching))
        {
            using (var combo = ImRaii.Combo("##loader-group", AnimationLibrary.GroupName(layout.LoaderGroup), ImGuiComboFlags.HeightLarge))
            {
                if (combo.Success)
                    foreach (var group in Groups)
                    {
                        if (ImGui.Selectable(AnimationLibrary.GroupName(group), group == layout.LoaderGroup))
                            layout.LoaderGroup = group;
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(GroupTip(group));
                    }
                else if (LinkUi.ComboWheel.Scroll(Groups, layout.LoaderGroup, out var picked))
                    layout.LoaderGroup = picked;
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(searching ? "Search includes all groups." : GroupTip(layout.LoaderGroup));
        }
        ImGui.SameLine();
        Lu.Checkbox("Append##loader-append", ref layout.LoaderAppend);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Add the animation you click to the end of the timeline.");
        if (layout.LoaderAppend)
        {
            Lu.Checkbox("Add transition##loader-transition", ref layout.LoaderTransition);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Put a natural blend before the added animation.");
        }

        // An append plays nothing by itself: what keeps the list from playing doesn't hold it, and what does is on the rows.
        var append = layout.LoaderAppend;
        var footer = append || available ? 0 : ImGui.GetFrameHeightWithSpacing() * 2;
        var listHeight = Math.Max(ImGui.GetFrameHeight() * 3, height - (ImGui.GetCursorPosY() - start) - footer);
        using (var list = ImRaii.Child("##loader-list", new Vector2(0, listHeight), true))
        {
            if (list.Success)
                DrawLoaderList(append, append ? motion.AppendUnavailable(session.Editor) : null, available);
        }
        Tours.TourTargets.MarkFrom(Tours.TourTargetIds.Loader, top);
        if (footer > 0)
        {
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(Theme.Warning, reason);
        }
    }

    /// <summary> The groups in the dropdown's order. </summary>
    private static readonly AnimationLibraryGroup[] Groups = Enum.GetValues<AnimationLibraryGroup>();

    private static string GroupTip(AnimationLibraryGroup group) => group switch
    {
        AnimationLibraryGroup.Dances => "All dances, cheers and other rhythmic emotes (such as Hum and Songbird), including start animations.",
        AnimationLibraryGroup.Idles => "Standing idle and /changepose idles, including start animations.",
        AnimationLibraryGroup.GroundSits => "Sitting on the ground and /changepose versions, including start animations.",
        AnimationLibraryGroup.ChairSits => "Sitting in a chair and /changepose versions, including start animations.",
        AnimationLibraryGroup.Lying => "Lying in bed and /changepose versions, including start animations.",
        AnimationLibraryGroup.Movement => "Walking, running, sprinting, jumping and turning.",
        AnimationLibraryGroup.Expressions => "Faces such as /smile.",
        AnimationLibraryGroup.Other => "Other animations by action name or file key. Search by either one or by timeline ID.",
        _ => "All emotes, including sitting and upper-body versions.",
    };

    private static readonly string LoopGlyph = FontAwesomeIcon.SyncAlt.ToIconString();

    /// <summary>
    /// The rows of the chosen group, or every match while searching. With <paramref name="append"/> a click appends, and the rows are greyed
    /// with <paramref name="blocked"/> while nothing can be; without it a click plays, while it can (<paramref name="available"/>).
    /// </summary>
    private void DrawLoaderList(bool append, string? blocked, bool available)
    {
        if (libraryTask != null)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Loading game animations");
            return;
        }
        if (libraryError != null)
        {
            Lu.HintWrapped("Could not load the animation list: " + libraryError);
            return;
        }
        var search = layout.LoaderSearch.Trim();
        var rows = LoaderRows(search);
        if (rows.Length == 0)
        {
            ImGui.TextDisabled(search.Length > 0 ? "No matching animations." : "No animations.");
            return;
        }
        using var align = ImRaii.PushStyle(ImGuiStyleVar.SelectableTextAlign, new Vector2(0, .5f));
        // The loop mark's column at the right, kept on every row so the details line up.
        float markWidth;
        using (LinkUi.Fonts.Icons())
            markWidth = ImGui.CalcTextSize(LoopGlyph).X;
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(rows.Length, -1);
            while (clipper.Step())
                for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; index++)
                {
                    var item = rows[index];
                    using var id = ImRaii.PushId(index);
                    var waiting = loaderWaiting?.Item == item;
                    // A start hangs under the animation it plays before, as in Now playing.
                    if (item.StartOf != 0 && index > 0 && rows[index - 1].Timeline == item.StartOf)
                    {
                        var left = ImGui.GetCursorPosX();
                        Main.PlayingNowPage.DrawStartupGuide(ImGui.GetTextLineHeight());
                        ImGui.SetCursorPosX(left + Main.ResourceRows.TreeStep);
                    }
                    Lu.Icon(item.Face ? FontAwesomeIcon.Smile : FontAwesomeIcon.Running, Theme.AnimationKind);
                    ImGui.SameLine(0, Theme.Gap);
                    // An emote's /command only clutters the row: the search still finds it.
                    var shownDetail = item.Detail.StartsWith('/') ? null : item.Detail;
                    var detail = search.Length > 0
                        ? shownDetail is null ? AnimationLibrary.GroupName(item.Group) : $"{AnimationLibrary.GroupName(item.Group)} · {shownDetail}"
                        : shownDetail ?? string.Empty;
                    var detailWidth = ImGui.CalcTextSize(detail).X;
                    // In a narrow dock the detail goes to the tooltip rather than cut into the name.
                    var rowX = ImGui.GetCursorPosX();
                    var full = ImGui.GetContentRegionAvail().X;
                    var room = Math.Max(1, full - markWidth - Theme.Gap);
                    var both = detail.Length == 0 || ImGui.CalcTextSize(item.Name).X + Theme.Gap + detailWidth <= room;
                    var refused = append ? blocked ?? TimelineWindowViews.AppendRefused(item) : null;
                    using (ImRaii.Disabled(append ? refused != null : !available))
                    {
                        if (ImGui.Selectable(item.Name, waiting, ImGuiSelectableFlags.None,
                                new Vector2(Math.Max(1, both && detail.Length > 0 ? room - detailWidth - Theme.Gap : room), 0)))
                        {
                            if (!append)
                                PlayFromLoader(item);
                            else if (session.Editor is { } current)
                                motion.Append(current, item, layout.LoaderTransition);
                        }
                    }
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip(refused ?? (both ? $"{(shownDetail is null ? item.Detail + " · " : "")}{item.Key} · timeline {item.Timeline}"
                            : $"{item.Name}\n{detail}\n{item.Key} · timeline {item.Timeline}"));
                    if (both && detail.Length > 0)
                    {
                        ImGui.SameLine(0, Theme.Gap);
                        ImGui.TextColored(Theme.Muted, detail);
                    }
                    if (!item.Loop)
                        continue;
                    ImGui.SameLine(rowX + full - markWidth);
                    Lu.Icon(FontAwesomeIcon.SyncAlt, Theme.Muted);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Loops");
                }
            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }
    }

    private AnimationLibraryItem[] LoaderRows(string search)
    {
        if (loaderRows is { } cached && cached.Library == library && cached.Group == layout.LoaderGroup && cached.Search == search)
            return cached.Rows;
        AnimationLibraryItem[] rows = search.Length > 0
            ? [.. library.Where(item => AnimationLibrary.Matches(item, search))]
            : [.. library.Where(item => item.Group == layout.LoaderGroup)];
        loaderRows = (library, layout.LoaderGroup, search, rows);
        return rows;
    }

    /// <summary>
    /// Plays <paramref name="item"/> on the GPose actor and waits for the listener to hear it, once its
    /// animation is known to fit the actor's skeleton (<see cref="Poll"/>). The preview and Live end
    /// first: they play the open clip on the same actor. The actor keeps playing what it plays until the
    /// new one starts, rather than going back to its own animation in between.
    /// </summary>
    private bool PlayFromLoader(AnimationLibraryItem item)
    {
        var wasLive = timelinePreview.LiveWanted;
        // An expression plays on the face over the body's build, which plays on (user ruling 2026-11-29): the mod comes down with no redraw.
        if (item.Face && UnderlayRules.HandsOver(timelinePreview.CanHandOver, timelinePreview.Underlay != null))
            timelinePreview.HandOver();
        else
            timelinePreview.Stop(keepPlaying: true);
        // An outside play: the Live it ended ends on every actor, so none joins it again (cell 23, user 2026-11-26).
        afterStop(wasLive);
        ushort? actor;
        try { actor = session.Playback.ActorIndex(); }
        catch (InvalidOperationException e)
        {
            loaderMessage = e.Message;
            return false;
        }
        if (actor is not { } index)
        {
            loaderMessage = "Enter GPose to load an animation.";
            return false;
        }
        loaderMessage = null;
        if (session.Animations is not { } service)
            return Play(item, index);
        // A preview's stop redraws the actor; read its skeleton and play once it is drawn again (Poll).
        var redrawing = timelinePreview.Stopping is { IsCompleted: false };
        loaderChecking = (item, index, redrawing ? null : service.PlayProblemAsync(index, item.Timeline, CancellationToken.None));
        loaderWaiting = (item, index, DateTime.UtcNow);
        return true;
    }

    private bool Play(AnimationLibraryItem item, ushort index)
    {
        bool played;
        try { played = timelinePreview.PlayGameClip(item.Timeline, index, item.Face); }
        catch (InvalidOperationException e)
        {
            loaderMessage = e.Message;
            return false;
        }
        if (!played)
        {
            loaderMessage = session.Playback.Error;
            return false;
        }
        session.Animations?.StartObservation();
        session.Animations?.Observer.Hear(item.Timeline, item.Name);
        loaderWaiting = (item, index, DateTime.UtcNow);
        loaderMessage = null;
        return true;
    }

    /// <summary>Every frame: opens what the loader played once the listener has heard it.</summary>
    public void Poll()
    {
        // Another GPose target, or GPose left: the click no longer applies.
        if (loaderChecking is { } click && ActorNow() is var now && now != click.Actor)
        {
            loaderChecking = null;
            loaderWaiting = null;
            loaderMessage = now == null ? "Enter GPose to load an animation." : null;
            return;
        }
        if (loaderChecking is { Problem: null } redraw && session.Animations is { } checker)
        {
            // The clicked actor, once the stop's redraw is over.
            var drawn = timelinePreview.ActorDrawn(redraw.Actor);
            if (!drawn || timelinePreview.Stopping is { IsCompleted: false })
            {
                if (loaderWaiting is { } since && DateTime.UtcNow - since.Since > RedrawPatience)
                {
                    loaderChecking = null;
                    loaderWaiting = null;
                    loaderMessage = drawn ? "The preview took too long to stop." : AnimationEditService.NotDrawn;
                }
                return;
            }
            loaderChecking = redraw with { Problem = checker.PlayProblemAsync(redraw.Actor, redraw.Item.Timeline, CancellationToken.None) };
        }
        if (loaderChecking is { Problem.IsCompleted: true } checking)
        {
            loaderChecking = null;
            // A check that failed plays it as the game would anyway.
            var problem = checking.Problem.IsCompletedSuccessfully ? checking.Problem.Result : null;
            if (checking.Problem.IsFaulted)
                session.Log.Warning(checking.Problem.Exception!, "Could not check the animation against the skeleton.");
            if (problem != null)
            {
                loaderWaiting = null;
                loaderMessage = problem;
            }
            else if (!Play(checking.Item, checking.Actor))
                loaderWaiting = null;
        }
        if (loaderChecking != null || loaderWaiting is not { } waiting || session.Animations is not { } service)
            return;
        // Another clip may have opened meanwhile, or the actor went back to its own animation.
        AnimationClip? Played(AnimationCapture capture) => capture.Clip.Timeline == waiting.Item.Timeline ? capture.Clip
            : capture.Startup?.Timeline == waiting.Item.Timeline ? capture.Startup : null;
        var playing = service.Observer.HistoryAt(waiting.Actor).Where(capture => capture.Playing && capture.ActorIndex == waiting.Actor && Played(capture) != null).ToArray();
        if (playing.Length == 0)
            return;
        // One timeline can play several clips, such as Dance's cbem_dance and its 6-bone cbep_e_dance: the one moving
        // the most bones opens, once each knows its skeleton (or the loader's patience runs out).
        if (playing.Length > 1 && DateTime.UtcNow - waiting.Since < LoaderPatience &&
            playing.Any(capture => Played(capture)!.Resolution is null or { State: SkeletonResolutionState.Searching }))
            return;
        var chosen = playing.MaxBy(capture => Played(capture)!.Resolution?.TrackBones.Length ?? 0)!;
        loaderWaiting = null;
        loaderMessage = null;
        open(chosen, chosen.Clip.Timeline != waiting.Item.Timeline);
    }

    /// <summary>
    /// The loader's own line, for the main area while no clip is open and a timeline that can't be edited, with <paramref name="more"/> notes
    /// after the loader's; an open clip shows <see cref="Notes"/> in the window's status line instead.
    /// </summary>
    public void DrawStatus(IEnumerable<StatusNote>? more = null) => statusLine.Draw("##loader", more == null ? Notes() : Notes().Concat(more));

    /// <summary>The status line's note while the loader waits, with Cancel, or why it couldn't play.</summary>
    public IEnumerable<StatusNote> Notes()
    {
        if (loaderWaiting is { } waiting)
        {
            // While the check waits for the preview's redraw, the loader's own patience hasn't started: the play comes after it.
            return [new StatusNote("loader", StatusKind.Working, loaderChecking is { Problem: null } ? "Waiting for the character"
                : DateTime.UtcNow - waiting.Since > LoaderPatience
                ? $"{waiting.Item.Name} hasn't started playing. It may need a weapon, a mount or another race."
                : $"Waiting for {waiting.Item.Name} to play", "Cancel", () =>
            {
                loaderWaiting = null;
                loaderChecking = null;
            })];
        }
        return loaderMessage is { } message ? [new StatusNote("loader", StatusKind.Error, message)] : [];
    }
}
