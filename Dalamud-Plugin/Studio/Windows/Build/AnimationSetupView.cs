using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Animation;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// An animation item's set-up: the races its files are written for, then one row per timeline of
/// the emote with a tile for its .pap and one for its .tmb (drop a file or pick one). The
/// inspector half lists where every file goes, race by race, and which races borrow another's.
/// </summary>
internal sealed class AnimationSetupView
{
    private readonly PortSession _session;
    private readonly PortEditor _editor;

    public AnimationSetupView(PortSession session, PortEditor editor)
    {
        _session = session;
        _editor  = editor;
    }

    public void Draw(PortItem item)
    {
        if (item.Animation is not { } animation || item.Subject is not AnimationSubject subject)
            return;

        DrawHeader(item, subject, animation);
        ImGui.Spacing();

        Lu.SectionHeader("Races");
        Lu.Tooltip("The .pap files are written for the ticked races, and for races that share their file.");
        if (DrawRaces("item", animation.Races))
            _session.MarkDirty();
        ImGui.Spacing();

        Lu.SectionHeader("Animations");
        Lu.Tooltip("Drop a .pap on a row, or several to make an option of each. Add a .tmb to change timing, sounds or effects.");
        float width = ImGui.GetContentRegionAvail().X;
        for (int i = 0; i < animation.Timelines.Count; i++)
        {
            ImGui.PushID(i);
            DrawTimeline(item, animation, animation.Timelines[i], width);
            ImGui.PopID();
            ImGui.Spacing();
        }

        var locked = subject.Target.Timelines.Where(t => !t.Editable).ToList();
        if (locked.Count > 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(Theme.Muted, "Not replaceable here");
            foreach (var timeline in locked)
            {
                Lu.Icon(FontAwesomeIcon.Minus, Theme.Faint);
                ImGui.SameLine();
                ImGui.TextColored(Theme.Faint, $"{timeline.Key}: {timeline.Reason}");
            }
        }
    }

    private void DrawHeader(PortItem item, AnimationSubject subject, AnimationSetup animation)
    {
        var target = new Target(TargetKind.Item, item.Key);
        var badges = new List<Badge>();
        if (!item.HasWork)
            badges.Add(new Badge("not set up", Theme.Faint, "Not set up yet, so building will skip it."));
        badges.With(PackPlaceUi.PlaceBadge(_session, _session.PlaceOf(item), PackPlace.Default));

        var worst = PortValidator.WorstUnder(_session.Issues, target);
        uint icon = subject.Target.Icon;
        var result = Tile.Draw(new TileSpec
        {
            Id        = "header",
            Title     = subject.DisplayName,
            Subtitle  = $"Animation · {subject.IdDisplay}",
            Detail    = $"{animation.Timelines.Count} animation(s) · {animation.FileCount} file(s)",
            Icon      = FontAwesomeIcon.Running,
            IconColor = Theme.Accent,
            DrawThumb = icon != 0 ? side => GameIcons.Draw(icon, side) : null,
            Badges    = badges,
            Actions   = _session.ForMod ? null
                : new[] { new TileAction(FontAwesomeIcon.Trash, "Remove from the modpack (keeps its set-up)", () => _editor.AskRemoveItem(item), Theme.Bad) },
            Large     = true,
            Selected  = _session.Selection == target,
            Issue     = worst,
            IssueText = worst != null ? PortValidator.Describe(_session.Issues.Where(i => i.Target == target)) : null,
        }, new Vector2(ImGui.GetContentRegionAvail().X, Tile.Height(large: true)));
        if (result.Clicked)
            _session.Selection = target;
    }

    /// <summary>"Every race", or a checkbox per race. Empty <paramref name="races"/> means every race. The last ticked race can't be unticked.</summary>
    private static bool DrawRaces(string id, List<string> races)
    {
        bool changed = false;
        bool all = races.Count == 0;
        if (Lu.Checkbox($"Every race##{id}all", ref all))
        {
            races.Clear();
            if (!all)
                races.AddRange(PortSession.AllRaceCodes);
            changed = true;
        }
        if (all)
            return changed;

        if (ImGui.BeginTable($"##{id}races", 2, ImGuiTableFlags.SizingStretchSame))
        {
            foreach (var race in RaceInfo.AllRaces)
            {
                ImGui.TableNextColumn();
                bool on = races.Contains(race.RaceCode);
                using (Lu.Disabled(on && races.Count == 1))
                {
                    if (Lu.Checkbox($"{race.DisplayName}##{id}{race.RaceCode}", ref on))
                    {
                        if (on) races.Add(race.RaceCode);
                        else    races.Remove(race.RaceCode);
                        changed = true;
                    }
                }
            }
            ImGui.EndTable();
        }
        return changed;
    }

    private void DrawTimeline(PortItem item, AnimationSetup animation, AnimationTimelineSetup timeline, float width)
    {
        using (LinkUi.Fonts.Title())
            ImGui.TextUnformatted(timeline.Label);
        ImGui.SameLine();
        Lu.Hint(timeline.Key);

        float half = (width - ImGui.GetStyle().ItemSpacing.X) / 2;
        var size = new Vector2(half, Tile.Height(detail: true));
        DrawFile(timeline.PapSource, tmb: false, size, file => { timeline.PapSource = file; _session.MarkDirty(); }, files => Spread(item, timeline, files));
        ImGui.SameLine();
        DrawFile(timeline.TmbSource, tmb: true, size, file => { timeline.TmbSource = file; _session.MarkDirty(); });
        DrawChanges(item, timeline, size);
        if (AnimationSetup.RowHint(animation, timeline) is { } hint)
            Lu.Hint(hint);

        bool own = timeline.Races != null;
        if (Lu.Checkbox("Custom races##own", ref own))
        {
            timeline.Races = own ? (animation.Races.Count == 0 ? PortSession.AllRaceCodes.ToList() : animation.Races.ToList()) : null;
            _session.MarkDirty();
        }
        Lu.Tooltip("Write this animation for different races than the rest of the item.");
        if (timeline.Races != null && DrawRaces("own", timeline.Races))
            _session.MarkDirty();
    }

    /// <summary>The options with files of their own for the timeline, and the menu that adds one.</summary>
    private void DrawChanges(PortItem item, AnimationTimelineSetup timeline, Vector2 size)
    {
        AnimationChange? removed = null;
        foreach (var change in timeline.Changes.Where(c => _session.Exists(c.Place)))
        {
            ImGui.PushID(change.Place.Length > 0 ? change.Place : "default");
            if (ImGui.Selectable(_session.Label(change.Place), false, ImGuiSelectableFlags.None, new Vector2(size.X, 0)))
                _session.Focus(Target.ForPackOption(change.Place));
            Lu.Tooltip("Used instead while this option is on. Click to open the option.");
            ImGui.SameLine();
            if (Lu.IconButton("remove", FontAwesomeIcon.Trash, "Remove this option's own files"))
                removed = change;
            DrawFile(change.PapSource, tmb: false, size, file => { change.PapSource = file; _session.MarkDirty(); });
            ImGui.SameLine();
            DrawFile(change.TmbSource, tmb: true, size, file => { change.TmbSource = file; _session.MarkDirty(); });
            ImGui.PopID();
        }
        if (removed != null && timeline.Changes.Remove(removed))
            _session.MarkDirty();

        if (Lu.IconTextButton(FontAwesomeIcon.Plus, "Files for an option", "Give an option its own animation."))
            ImGui.OpenPopup("animationoption");
        if (!ImGui.BeginPopup("animationoption"))
            return;
        if (PackPlaceUi.Places(_session, null, place => _session.WhyNoChangeIn(item, timeline, place)) is { } picked)
            _session.ChangeAnimationIn(item, timeline, picked);
        if (_session.Groups.All(g => g.Options.Count == 0))
            ImGui.TextColored(Theme.Faint, "No options yet. Drop several .pap files on the row to make some.");
        ImGui.EndPopup();
    }

    private void Spread(PortItem item, AnimationTimelineSetup timeline, IReadOnlyList<string> files)
        => _session.SpreadAnimations(item, timeline, files);

    /// <param name="spread">Takes several files dropped at once; null when only one can be.</param>
    private void DrawFile(string path, bool tmb, Vector2 size, Action<string> set, Action<IReadOnlyList<string>>? spread = null)
    {
        var kind = tmb ? ".tmb" : ".pap";
        bool has = !string.IsNullOrWhiteSpace(path);
        var problem = has ? Check(path, tmb) : null;

        var actions = new List<TileAction> { new(FontAwesomeIcon.FolderOpen, $"Choose a {kind} file", () => Browse(tmb, set)) };
        if (has)
            actions.Add(new TileAction(FontAwesomeIcon.Times, "Clear (does not delete the file on disk)", () => set(string.Empty), Theme.Bad));

        var drop = new FileDropRule(
            p => p.Folders.Count == 0 && (p.Files.Count == 1 || p.Files.Count > 1 && spread != null)
                 && p.Files.All(f => Path.GetExtension(f).Equals(kind, StringComparison.OrdinalIgnoreCase))
                ? null
                : spread != null ? $"Drop {kind} files." : $"Drop one {kind} file.",
            p =>
            {
                if (p.Files.Count > 1) spread?.Invoke(p.Files);
                else set(p.Files[0]);
            });

        var result = Tile.Draw(new TileSpec
        {
            Id            = tmb ? "tmb" : "pap",
            Title         = has ? Path.GetFileName(path) : tmb ? "No .tmb (optional)" : "No .pap yet",
            TitleColor    = has ? null : Theme.Faint,
            Subtitle      = problem ?? (tmb ? "Timeline: timing, sounds, effects" : "Motion"),
            SubtitleColor = problem != null ? Theme.Bad : Theme.Muted,
            Detail        = has ? path : spread != null ? $"Drop one or more {kind} files here" : $"Drop a {kind} file here",
            Icon          = tmb ? FontAwesomeIcon.Stream : FontAwesomeIcon.Running,
            IconColor     = has ? Theme.Accent : Theme.Faint,
            Actions       = actions,
            Drop          = drop,
            Tooltip       = has ? path : null,
        }, size);
        if (result.Dropped is { } dropped)
            drop.OnDrop(dropped);
    }

    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(2);
    private readonly Dictionary<(string Path, bool Tmb), (DateTime At, string? Problem)> _checks = new();

    /// <summary>The file check, read again from disk at most every couple of seconds, not every frame.</summary>
    private string? Check(string path, bool tmb)
    {
        var now = DateTime.UtcNow;
        if (_checks.TryGetValue((path, tmb), out var known) && now - known.At < CheckEvery)
            return known.Problem;
        var problem = AnimationFileCheck.Problem(path, tmb);
        _checks[(path, tmb)] = (now, problem);
        return problem;
    }

    private static void Browse(bool tmb, Action<string> set)
    {
        LocalWidgets.Dialogs.OpenFileDialog(tmb ? "Timeline file" : "Animation file", tmb ? "Timeline files{.tmb}" : "Animation files{.pap}", (ok, path) =>
        {
            if (ok) set(path);
        });
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Inspector
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Where the item goes, and every file it writes, with the races each path serves.</summary>
    public void DrawInspector(PortItem item)
    {
        if (item.Animation is not { } animation)
            return;
        Lu.SectionHeader(item.Subject.DisplayName);
        if (item.Subject is AnimationSubject { Target.Command.Length: > 0 } subject)
            Lu.LabeledValue("Command", subject.Target.Command);
        PackPlaceUi.Row(_session, "##itemplace", item.Meta.Option ?? PackPlace.Default, null, p => _session.SetPlace(item, p ?? PackPlace.Default),
            "Where the item goes in the mod.");

        // An open mod's item is removed with its tile on the left, which takes its files out of the mod.
        if (!_session.ForMod)
        {
            ImGui.Spacing();
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
            if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove from modpack", "Its setup is kept if you add it again."))
                _editor.AskRemoveItem(item);
            ImGui.PopStyleColor();
        }

        ImGui.Spacing();
        Lu.SectionHeader("Files to write");
        Lu.Tooltip("Each file at its game path. Some races share another race's file.");
        var plans = _session.AnimationPlan(item, animation);
        if (plans.Count == 0)
        {
            Lu.HintWrapped("No files yet. Drop a .pap or .tmb on an animation.");
            return;
        }
        foreach (var plan in plans)
        {
            ImGui.TextUnformatted(plan.GamePath);
            if (plan.Place is { } place)
                ImGui.TextColored(Theme.Accent, $"  {_session.Label(place)}");
            Lu.Tooltip(plan.Source);
            var owner = OwnerOf(plan.GamePath);
            var borrowers = plan.Races.Where(r => owner != null && r != owner).ToList();
            ImGui.TextColored(Theme.Muted, plan.GamePath.EndsWith(".tmb", StringComparison.Ordinal)
                ? $"  every race · {Path.GetFileName(plan.Source)}"
                : $"  {string.Join(", ", plan.Races.Select(r => $"c{r}"))} · {Path.GetFileName(plan.Source)}");
            if (borrowers.Count > 0)
                ImGui.TextColored(Theme.Faint, $"  {string.Join(", ", borrowers.Select(r => $"c{r}"))} play c{owner}'s file");
            if (plan.AlsoServes.Count > 0)
                ImGui.TextColored(Theme.Warn, $"  also affects {string.Join(", ", plan.AlsoServes.Select(r => $"c{r}"))} (not ticked, but the game loads this file for them too)");
            ImGui.Spacing();
        }
    }

    /// <summary>The race whose folder a body PAP path is in ("0101" for chara/human/c0101/...), or null.</summary>
    private static string? OwnerOf(string gamePath)
    {
        var parts = gamePath.Split('/');
        return parts.Length > 2 && parts[0] == "chara" && parts[1] == "human" && parts[2].Length == 5 ? parts[2][1..] : null;
    }
}
