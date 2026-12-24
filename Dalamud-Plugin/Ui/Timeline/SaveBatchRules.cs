using System.Collections.Immutable;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The save popup, without ImGui: when it shows its rows, one row per actor with an open clip and why a row can't save,
/// the shared collection warning, the header and title, and why Save waits.
/// </summary>
internal static class SaveBatchRules
{
    /// <summary>
    /// One workspace with an open clip: the clip's mod (folder and name, null for game files), the collection the actor plays
    /// through, the footer's save problem and the game paths the save would map (clip, race copies, added files). For New option's
    /// note, <see cref="OptionPaths"/> are those its activation reads (null: <see cref="GamePaths"/>), and <see cref="AttachOverrides"/>
    /// whether the save adds attach overrides of its own, which raise the option above every mod (see <see cref="SaveFooter.BatchPaths"/>).
    /// <see cref="SourceGamePath"/> and <see cref="SourceFile"/>: the clip's game path and its file in its mod, for the group a new option of
    /// that mod goes into (<see cref="AnimationOptionMeta.SourceGroup"/>).
    /// </summary>
    internal sealed record BatchActor(WorkspaceKey Key, string Name, string ClipName, string? SourceMod, string? SourceModName,
        Guid Collection, bool Edited, bool Loading, string? SaveProblem, IReadOnlySet<string> GamePaths, bool Face,
        IReadOnlySet<string>? OptionPaths = null, bool AttachOverrides = false, string? SourceGamePath = null, string? SourceFile = null);

    /// <summary>
    /// The group New option adds <paramref name="actor"/>'s new option to in <paramref name="targetMod"/>: that of the option its clip plays from
    /// when the clip is from that mod (<see cref="AnimationOptionMeta.SourceGroup"/>), else the Instant Edit group.
    /// </summary>
    internal static string NewOptionGroup(BatchActor actor, string? targetMod, JsonObject? targetMeta) =>
        targetMod != null && string.Equals(actor.SourceMod, targetMod, StringComparison.OrdinalIgnoreCase)
            ? AnimationOptionMeta.SourceGroup(targetMeta, actor.SourceGamePath, actor.SourceFile)
            : AnimationOptionMeta.EditGroup;

    /// <summary>
    /// The group New option adds <paramref name="actor"/>'s new option to: the new group typed for it (<paramref name="newGroup"/>), else
    /// <see cref="NewOptionGroup"/>.
    /// </summary>
    internal static string GroupOf(BatchActor actor, string? targetMod, JsonObject? targetMeta, string? newGroup) =>
        newGroup?.Trim() ?? NewOptionGroup(actor, targetMod, targetMeta);

    /// <summary>A popup row: greyed (not <see cref="Enabled"/>) with a <see cref="Reason"/>, and a <see cref="Note"/> on the collection.</summary>
    internal sealed record BatchRow(BatchActor Actor, bool Enabled, bool Ticked, string? Reason, string? Note);

    /// <summary>The popup shows a row per actor when more than one actor has a clip open, or for New option, which needs the option name.</summary>
    internal static bool ShowRows(int actorsWithClip, AnimationDestination d) => actorsWithClip > 1 || d == AnimationDestination.NewOption;

    /// <summary>
    /// The rows, you first, then the partners as listed. A row that can't save under <paramref name="d"/> is greyed and unticked; one
    /// still reading its timeline stays ticked, says so, and Save waits for it (<see cref="Problem"/>).
    /// For New option, <paramref name="collectionNote"/> (collection, target mod folder, game paths) says what the save changes
    /// in a collection that doesn't play the mod of the actor whose Save was pressed (<paramref name="saved"/>); null when it does.
    /// </summary>
    internal static ImmutableArray<BatchRow> Rows(IReadOnlyList<BatchActor> actors, AnimationDestination d, BatchActor saved,
        Func<Guid, string, IReadOnlySet<string>, string?> collectionNote) =>
    [
        .. actors.OrderBy(actor => actor.Key.IsSelf ? 0 : 1).Select(actor =>
        {
            if (actor.Loading)
                return new BatchRow(actor, true, true, Reading, null);
            if (Reason(actor, d) is { } reason)
                return new BatchRow(actor, false, false, reason, null);
            var note = d == AnimationDestination.NewOption && saved.SourceMod is { } target
                ? collectionNote(actor.Collection, target, actor.OptionPaths ?? actor.GamePaths) : null;
            return new BatchRow(actor, true, true, null, note);
        }),
    ];

    /// <summary>
    /// <paramref name="rows"/> with the ticks taken off (<paramref name="ticked"/> false, by actor) unticked, while the popup shows its rows
    /// (<see cref="ShowRows"/>); without them the one row saves: a tick taken off before, under another Save to, can't hold Save.
    /// </summary>
    internal static ImmutableArray<BatchRow> Ticked(ImmutableArray<BatchRow> rows, AnimationDestination d, Func<WorkspaceKey, bool> ticked) =>
        !ShowRows(rows.Length, d) ? rows : [.. rows.Select(row => row.Enabled && !ticked(row.Actor.Key) ? row with { Ticked = false } : row)];

    private const string Reading = "Reading the timeline.";

    private static string? Reason(BatchActor actor, AnimationDestination d)
    {
        if (actor.SaveProblem != null) return actor.SaveProblem;
        // New mod and New option save an unedited clip as a copy into its option, so both halves land in the mod.
        if (d == AnimationDestination.InPlace && actor.SourceMod == null) return "Not from a mod";
        if (d == AnimationDestination.InPlace && !actor.Edited) return "Nothing changed";
        if (d == AnimationDestination.Library && !actor.Face) return "Only faces can be saved to a library.";
        return null;
    }

    /// <summary>
    /// In place: a ticked row whose clip file (<paramref name="file"/>, by actor) an earlier ticked row saves too is greyed and unticked.
    /// One save writes that file; the other would find it changed.
    /// </summary>
    internal static ImmutableArray<BatchRow> SameFile(IReadOnlyList<BatchRow> rows, Func<WorkspaceKey, string?> file)
    {
        var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. rows.Select(row =>
            {
                if (!IsTicked(row) || file(row.Actor.Key) is not { } path)
                    return row;
                if (taken.TryGetValue(path, out var first))
                    return row with { Enabled = false, Ticked = false, Reason = $"Already saved with {first}." };
                taken[path] = row.Actor.Name;
                return row;
            }),
        ];
    }

    /// <summary>A row's note for a collection that doesn't play the target mod: the mod is off there, or another mod outranks it.</summary>
    internal static string CollectionNote(bool turnsOn, string modName, string collectionName) =>
        (turnsOn ? "Turns on " : "Raises priority of ") + modName + " in " + collectionName;

    /// <summary>
    /// The warning for the first two ticked rows, in row order, that play in one collection and map a game path in common:
    /// both options are on there and Penumbra plays the higher one on both actors. Null when no two do.
    /// </summary>
    internal static string? Conflict(IReadOnlyList<BatchRow> ticked)
    {
        var rows = ticked.Where(IsTicked).ToArray();
        for (var i = 0; i < rows.Length; i++)
            for (var j = i + 1; j < rows.Length; j++)
                if (rows[i].Actor.Collection == rows[j].Actor.Collection && rows[i].Actor.GamePaths.Overlaps(rows[j].Actor.GamePaths))
                    return $"{rows[i].Actor.Name} and {rows[j].Actor.Name} share a collection and files. Both will play the higher-priority option.";
        return null;
    }

    /// <summary>
    /// Where the clips go: the new mod <paramref name="modName"/>, the target mod, or each clip's own mod; for one actor without rows
    /// (<paramref name="alone"/>) In place names the clip's mod (<paramref name="targetModName"/>). New option names the existing option
    /// one ticked actor goes into (<paramref name="into"/>), and drops "as new options" when any ticked actor goes into one (<paramref name="anyExisting"/>).
    /// </summary>
    internal static string Header(AnimationDestination d, string modName, string? targetModName, bool alone = false, string? into = null,
        bool anyExisting = false) => d switch
    {
        AnimationDestination.NewMod => "Into the new mod " + modName,
        AnimationDestination.NewOption when into != null => $"Into {targetModName}, option {into}",
        AnimationDestination.NewOption when anyExisting => "Into " + targetModName,
        AnimationDestination.NewOption => $"Into {targetModName} as new options",
        AnimationDestination.Library => "Into a library",
        _ when alone && targetModName != null => "Into the mod it comes from: " + targetModName,
        _ when alone => "Into the mod it comes from",
        _ => "Into the mod each clip comes from",
    };

    /// <summary>
    /// The popup's title: one actor's save is Save, as a new option for New option unless it goes into an existing option
    /// (<paramref name="existing"/>); more than one actor's saves every actor.
    /// </summary>
    internal static string Title(int rows, AnimationDestination d, bool existing = false) =>
        rows > 1 ? "Save every actor" : d == AnimationDestination.NewOption && !existing ? "Save as a new option" : "Save";

    /// <summary>
    /// Why Save waits, or null: nothing ticked; a ticked row still reads its timeline; New mod's name isn't valid or free (<paramref name="modNameFree"/>); New option
    /// without a target mod (<paramref name="targetMod"/>, the pressed clip's mod) or before its meta (<paramref name="targetMeta"/>)
    /// is read, or with a group that can't take an option for every ticked row going into a new one there (<see cref="NewOptionGroup"/>); a ticked
    /// row's option name (from <paramref name="names"/>) is blank or taken by its group or another ticked row going there. A New option row going into an existing option
    /// (<paramref name="into"/>, by actor) needs no name; the option must still be in the mod, no other ticked row's, and no other option of the
    /// mod may play over it for that row (<paramref name="outranked"/>, see <see cref="AnimationOptionMeta.Outranked"/>). A New option row going
    /// into a new group (<paramref name="newGroups"/>, its typed name by actor) needs a group name no group of the mod has; rows typing the same
    /// one share that group.
    /// </summary>
    internal static string? Problem(IReadOnlyList<BatchRow> rows, IReadOnlyDictionary<WorkspaceKey, string> names, AnimationDestination d,
        string modName, Func<string, bool> modNameFree, string? targetMod, JsonObject? targetMeta,
        IReadOnlyDictionary<WorkspaceKey, AnimationOptionMeta.ExistingOption>? into = null,
        Func<BatchRow, AnimationOptionMeta.ExistingOption, bool>? outranked = null,
        IReadOnlyDictionary<WorkspaceKey, string>? newGroups = null)
    {
        var ticked = rows.Where(IsTicked).ToArray();
        if (ticked.Length == 0)
            return "Tick an actor to save.";
        if (ticked.Any(row => row.Actor.Loading))
            return Reading;
        if (d == AnimationDestination.NewMod && modName.Trim() is var trimmed)
        {
            if (!ModPaths.IsSafeNewModName(trimmed))
                return "Enter a valid mod name.";
            if (!modNameFree(trimmed))
                return "This mod already exists. Pick In place or another name.";
        }
        if (d is not (AnimationDestination.NewMod or AnimationDestination.NewOption))
            return null;
        var meta = d == AnimationDestination.NewMod ? null : targetMeta;
        // Each row's new option goes into its new group or the clip's own group of the target mod (New option), or the new mod's Actors group.
        string? NewGroupOf(BatchRow row) => d == AnimationDestination.NewOption ? newGroups?.GetValueOrDefault(row.Actor.Key) : null;
        string GroupOf(BatchRow row) => d == AnimationDestination.NewMod ? AnimationOptionMeta.ActorsGroup : SaveBatchRules.GroupOf(row.Actor, targetMod, meta, NewGroupOf(row));
        AnimationOptionMeta.ExistingOption? Into(BatchRow row) => d == AnimationDestination.NewOption ? into?.GetValueOrDefault(row.Actor.Key) : null;
        var fresh = ticked.Where(row => Into(row) == null).ToArray();
        if (d == AnimationDestination.NewOption)
        {
            if (targetMod == null) return "This clip isn't from a mod.";
            if (meta == null) return "Reading the mod.";
            if (fresh.Select(NewGroupOf).OfType<string>().Select(name => AnimationOptionMeta.GroupNameProblem(meta, name)).FirstOrDefault(problem => problem != null)
                    is { } groupName)
                return groupName;
            foreach (var same in fresh.GroupBy(GroupOf, StringComparer.OrdinalIgnoreCase))
                if (AnimationOptionMeta.GroupProblem(meta, same.Key, same.Count()) is { } groupProblem) return groupProblem;
            var picks = ticked.Select(Into).OfType<AnimationOptionMeta.ExistingOption>().ToArray();
            var options = AnimationOptionMeta.ExistingOptions(meta);
            if (picks.Any(pick => !options.Any(option => SameOption(option, pick)))) return AnimationOptionMeta.OptionGone;
            if (picks.Where((pick, i) => picks.Take(i).Any(earlier => SameOption(earlier, pick))).Any()) return "Pick a different option for each actor.";
            if (outranked != null && ticked.Select(row => (Row: row, Pick: Into(row))).FirstOrDefault(pair => pair.Pick != null && outranked(pair.Row, pair.Pick))
                    is { Pick: { } beaten })
                return $"Another option in this mod overrides {beaten.Option}.";
            // A single-select group plays one option per collection: two actors of one collection going into it would leave one unplayed.
            if (ticked.Select(row => (row.Actor.Collection, Group: (Into(row)?.Group ?? GroupOf(row)).Trim()))
                    .Where(pair => AnimationOptionMeta.IsSingleGroup(meta, pair.Group))
                    .GroupBy(pair => (pair.Collection, pair.Group.ToLowerInvariant()))
                    .FirstOrDefault(same => same.Count() > 1) is { } shared)
                return $"Only one actor per collection can go into {shared.First().Group}.";
        }
        string NameOf(BatchRow row) => names.GetValueOrDefault(row.Actor.Key) ?? "";
        return fresh.Select(row => AnimationOptionMeta.OptionNameProblem(meta, GroupOf(row), NameOf(row),
                fresh.Where(other => !ReferenceEquals(other, row) && string.Equals(GroupOf(other), GroupOf(row), StringComparison.OrdinalIgnoreCase)).Select(NameOf)))
            .FirstOrDefault(problem => problem != null);
    }

    /// <summary>Whether two existing options are the same group's same option, as Penumbra compares names.</summary>
    internal static bool SameOption(AnimationOptionMeta.ExistingOption a, AnimationOptionMeta.ExistingOption b) =>
        string.Equals(a.Group.Trim(), b.Group.Trim(), StringComparison.OrdinalIgnoreCase) && string.Equals(a.Option.Trim(), b.Option.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Why Save waits when the popup shows no rows (not <paramref name="rowsShown"/>): the one actor's reason its clip can't save there, which
    /// no row shows; else <paramref name="problem"/> (<see cref="Problem"/>).
    /// </summary>
    internal static string? HiddenRowProblem(IReadOnlyList<BatchRow> rows, bool rowsShown, string? problem) =>
        !rowsShown && rows is [{ Enabled: false, Reason: { } reason }] ? reason : problem;

    /// <summary>
    /// Save's tooltip when it can save: with rows (<paramref name="rowsShown"/>) what it does for each ticked actor, else for the one actor;
    /// for one face into a library, which library and under which name (<paramref name="libraryTooltip"/>, <see cref="LibrarySaveRules.Tooltip"/>).
    /// New option names the existing option one ticked actor goes into (<paramref name="into"/>), or says each actor's option when any goes into one.
    /// </summary>
    internal static string SaveTooltip(AnimationDestination d, bool rowsShown, string? libraryTooltip, string? into = null, bool anyExisting = false) => d switch
    {
        AnimationDestination.NewMod => rowsShown ? "Save each ticked actor into an option in the new mod." : "Save into a new mod.",
        AnimationDestination.NewOption when into != null => $"Save into the option {into}.",
        AnimationDestination.NewOption when anyExisting => "Save each ticked actor into its option in the mod.",
        AnimationDestination.NewOption => rowsShown ? "Save each ticked actor into a new option in the mod." : "Save into a new option in the mod.",
        AnimationDestination.Library => rowsShown ? "Save the ticked faces into the library." : libraryTooltip ?? "Save the face into the library.",
        _ => rowsShown ? "Save each ticked actor into the mod its clip comes from." : "Save into the mod it comes from.",
    };

    /// <summary>
    /// Cancel while the saves run: whether it can be pressed, and its tooltip (null: none). It stops the running save when that can stop
    /// (<paramref name="cancels"/>), else the actors after it. A one-turn run (<paramref name="alone"/>) can stop until its save runs
    /// (<paramref name="running"/>): while it waits or asks, Cancel ends the run.
    /// </summary>
    internal static (bool Enabled, string? Tooltip) Cancel(bool cancels, bool stopping, bool alone, bool running) =>
        cancels ? (true, "Stop the save.")
        : stopping ? (false, alone ? null : "Stopping after this actor.")
        : alone ? running ? (false, "The save can't be stopped now.") : (true, "Stop the save.")
        : (true, "Stop before the next actor.");

    private static bool IsTicked(BatchRow row) => row.Enabled && row.Ticked;
}
