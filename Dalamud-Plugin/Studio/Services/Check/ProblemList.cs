using System;
using System.Collections.Generic;
using System.Linq;

namespace InstantEdit.Studio.Services.Check;

/// <summary>A fix offered under a finding. <paramref name="Needs"/>: the title of the fix it waits for, which isn't ticked; null when it can be applied.</summary>
internal sealed record ProblemFix(Repair Repair, string? Needs);

internal sealed record ProblemRow(CheckFinding Finding, IReadOnlyList<ProblemFix> Fixes);

/// <summary>
/// Findings that belong together ("Unused files"), or the ones that stand alone (null name). <paramref name="RepairIds"/> are the fixes
/// one tick covers, without those that exclude each other; <paramref name="Ticked"/> of them would be applied, freeing <paramref name="Bytes"/>.
/// <paramref name="AllTicked"/> goes by the fixes that don't wait for another; <paramref name="AllWait"/>: every one does.
/// </summary>
internal sealed record ProblemGroup(string? Name, IReadOnlyList<ProblemRow> Rows, IReadOnlyList<string> RepairIds, bool AllTicked, bool AllWait, int Ticked, long Bytes);

/// <summary>One category of the list, with its counts worded.</summary>
internal sealed record ProblemSection(CheckCategory Category, string Title, bool HasProblems, IReadOnlyList<ProblemGroup> Groups, IReadOnlyList<string> RepairIds);

/// <summary>What the Problems list shows for a report and its ticks. Made again when either changes (<see cref="RepairSelection.Revision"/>), not every frame. Dalamud-free.</summary>
internal sealed class ProblemList
{
    public static readonly (CheckCategory Category, string Label)[] Categories =
    {
        (CheckCategory.Materials,    "Models, materials and textures"),
        (CheckCategory.Variants,     "Item variants"),
        (CheckCategory.Races,        "Races"),
        (CheckCategory.Dependencies, "Other mods"),
        (CheckCategory.Structure,    "Mod files and meta.json"),
        (CheckCategory.Leftovers,    "Leftovers"),
    };

    /// <summary>The errors and warnings of the report.</summary>
    public required int Problems { get; init; }

    public required IReadOnlyList<ProblemSection> Sections { get; init; }

    /// <param name="hideNotes">Leaves notes out, except those with a ticked fix: Apply would run it unseen.</param>
    public static ProblemList Build(ModCheckReport report, RepairSelection selection, bool hideNotes)
    {
        var repairs = new Dictionary<string, Repair>(StringComparer.Ordinal);
        foreach (var repair in report.Repairs)
            repairs.TryAdd(repair.Id, repair);
        bool Applies(string id) => selection.IsTicked(id) && repairs.TryGetValue(id, out var repair) && selection.MissingPrerequisite(repair) is null;
        var shown = report.Findings.Where(finding => !hideNotes || finding.Severity != Severity.Info || finding.RepairIds.Any(Applies)).ToLookup(finding => finding.Category);

        var sections = new List<ProblemSection>();
        foreach (var (category, label) in Categories)
        {
            var findings = shown[category].ToArray();
            if (findings.Length == 0)
                continue;
            // The groups come in the order of their first finding, after the findings of none.
            var groups = findings.GroupBy(finding => finding.Cluster).OrderBy(group => group.Key is null ? 0 : 1).Select(group =>
            {
                var rows = group.Select(finding => new ProblemRow(finding, finding.RepairIds.Select(id => repairs.GetValueOrDefault(id)).OfType<Repair>()
                    .Select(repair => new ProblemFix(repair, selection.MissingPrerequisite(repair))).ToArray())).ToArray();
                var fixes = rows.SelectMany(row => row.Fixes).Where(fix => fix.Repair.ExclusiveGroup is null).DistinctBy(fix => fix.Repair.Id).ToArray();
                var ready = fixes.Where(fix => fix.Needs is null).Select(fix => fix.Repair).ToArray();
                var ticked = ready.Where(repair => selection.IsTicked(repair.Id)).ToArray();
                return new ProblemGroup(group.Key, rows, fixes.Select(fix => fix.Repair.Id).ToArray(), ready.Length > 0 && ticked.Length == ready.Length,
                    ready.Length == 0, ticked.Length, selection.Summarize(ticked).Bytes);
            }).ToArray();
            var errors = findings.Count(finding => finding.Severity == Severity.Error);
            var warnings = findings.Count(finding => finding.Severity == Severity.Warning);
            var counts = errors > 0 ? Count(errors, "error") : warnings > 0 ? Count(warnings, "warning") : $"{findings.Length}";
            sections.Add(new ProblemSection(category, $"{label} ({counts})", errors + warnings > 0, groups, findings.SelectMany(finding => finding.RepairIds).Distinct().ToArray()));
        }
        return new ProblemList { Problems = report.Findings.Count(finding => finding.Severity != Severity.Info), Sections = sections };
    }

    /// <summary>"1 error", "2 errors".</summary>
    internal static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? string.Empty : "s")}";
}
