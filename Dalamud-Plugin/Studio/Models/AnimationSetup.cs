using System;
using System.Collections.Generic;
using System.Linq;

namespace InstantEdit.Studio.Models;

/// <summary>The files one option (or the default files) writes for a timeline instead of the ones its item writes where it goes.</summary>
[Serializable]
public class AnimationChange
{
    /// <summary>As <see cref="PackPlace"/> says it.</summary>
    public string Place { get; set; } = string.Empty;
    public string PapSource { get; set; } = string.Empty;
    public string TmbSource { get; set; } = string.Empty;

    /// <summary>Race codes of its own; null follows the timeline's.</summary>
    public List<string>? Races { get; set; }

    public bool HasFiles => FileCount > 0;
    public int FileCount => (string.IsNullOrWhiteSpace(PapSource) ? 0 : 1) + (string.IsNullOrWhiteSpace(TmbSource) ? 0 : 1);

    public AnimationChange Clone() => new() { Place = Place, PapSource = PapSource, TmbSource = TmbSource, Races = Races?.ToList() };
}

/// <summary>One timeline of an animation item: the files that replace it and, if it differs from the item's, which races.</summary>
[Serializable]
public class AnimationTimelineSetup
{
    /// <summary>The ActionTimeline key, e.g. "emote/joy" or "emote/sit_start".</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Shown on its row: "Start", "Loop", "End", or the key's last part.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>The .pap written to every ticked race's path; empty for none.</summary>
    public string PapSource { get; set; } = string.Empty;

    /// <summary>The .tmb written to the timeline's one race-independent path; empty for none.</summary>
    public string TmbSource { get; set; } = string.Empty;

    /// <summary>Race codes of its own; null follows the item's.</summary>
    public List<string>? Races { get; set; }

    /// <summary>Options that write their own files for it, one entry per place.</summary>
    public List<AnimationChange> Changes { get; set; } = new();

    public bool HasFiles => FileCount > 0;
    public int FileCount => (string.IsNullOrWhiteSpace(PapSource) ? 0 : 1) + (string.IsNullOrWhiteSpace(TmbSource) ? 0 : 1) + Changes.Sum(c => c.FileCount);

    public AnimationTimelineSetup Clone() => new()
    {
        Key = Key, Label = Label, PapSource = PapSource, TmbSource = TmbSource, Races = Races?.ToList(),
        Changes = Changes.Select(c => c.Clone()).ToList(),
    };
}

/// <summary>An animation item's set-up: its timelines and the races its files are written for (empty = every race).</summary>
[Serializable]
public class AnimationSetup
{
    public List<AnimationTimelineSetup> Timelines { get; set; } = new();
    public List<string> Races { get; set; } = new();

    public bool HasWork => Timelines.Any(t => t.HasFiles);
    public int FileCount => Timelines.Sum(t => t.FileCount);

    /// <summary>
    /// What a row without a .pap leaves to the game, once the item has files elsewhere (an item with
    /// none has its own warning). Null for a row with a .pap.
    /// </summary>
    public static string? RowHint(AnimationSetup setup, AnimationTimelineSetup row)
    {
        if (!string.IsNullOrWhiteSpace(row.PapSource) || row.Changes.Exists(c => !string.IsNullOrWhiteSpace(c.PapSource)) || !setup.HasWork)
            return null;
        return string.IsNullOrWhiteSpace(row.TmbSource)
            ? "Not replaced: the game's own animation plays here."
            : "Only the timeline changes. The game's own motion still plays.";
    }

    /// <summary>
    /// Makes an option's files the timeline's own, as the item is in that option now; one it already has of its own stays unless
    /// <paramref name="replace"/>. The other options' files keep the races they are written for.
    /// </summary>
    internal void TakeIn(AnimationTimelineSetup timeline, AnimationChange change, bool replace)
    {
        timeline.Changes.Remove(change);
        if (change.PapSource.Length > 0 && (replace || timeline.PapSource.Length == 0))
        {
            timeline.PapSource = change.PapSource;
            if (change.Races is { } races)
            {
                var before = timeline.Races ?? (Races.Count > 0 ? Races : PortSession.AllRaceCodes);
                foreach (var other in timeline.Changes)
                    other.Races ??= before.ToList();
                timeline.Races = races.ToList();
            }
        }
        if (change.TmbSource.Length > 0 && (replace || timeline.TmbSource.Length == 0))
            timeline.TmbSource = change.TmbSource;
    }

    public AnimationSetup Clone() => new()
    {
        Timelines = Timelines.Select(t => t.Clone()).ToList(),
        Races     = Races.ToList(),
    };

    /// <summary>A new set-up for <paramref name="target"/>: one empty row per timeline that can be replaced, every race.</summary>
    internal static AnimationSetup For(AnimationTarget target) => new()
    {
        Timelines = target.Timelines.Where(t => t.Editable)
            .Select(t => new AnimationTimelineSetup { Key = t.Key, Label = t.Label })
            .ToList(),
    };
}

/// <summary>Something whose animations can be replaced: an emote (its timelines, with start and end) or one other timeline.</summary>
internal sealed record AnimationTarget(uint Key, string Name, uint Icon, string Command, IReadOnlyList<AnimationTimelineRef> Timelines);

/// <summary>One ActionTimeline of a target. <paramref name="Reason"/> says why it can't be replaced when <paramref name="Editable"/> is false.</summary>
internal sealed record AnimationTimelineRef(ushort Id, string Key, string Label, bool Editable, string? Reason);
