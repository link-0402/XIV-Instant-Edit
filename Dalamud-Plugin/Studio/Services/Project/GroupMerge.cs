using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using Newtonsoft.Json;

namespace InstantEdit.Studio.Services.Project;

/// <summary>
/// One option of a merged group, in the order they go: it joins the target group's option of its name
/// (<see cref="Join"/>, worked out against the mod as the steps before leave it), or comes along as a new
/// option there (<see cref="Join"/> null). <see cref="LeftBehind"/>: the files its join leaves behind in the mod folder.
/// </summary>
internal sealed record MergeStep(string Name, MovePlan? Join, IReadOnlyList<string> LeftBehind);

/// <summary>A group merge worked out against the mod: what each option of the group does, and what is in the way.</summary>
internal sealed class MergePlan
{
    /// <summary>The group that is merged, and the one it goes into, as meta.json addresses them.</summary>
    public required string From { get; init; }
    public required string Into { get; init; }

    /// <summary>Their names when this was worked out: on a mod without ids an address names whatever sits there now.</summary>
    public required string FromName { get; init; }
    public required string IntoName { get; init; }

    /// <summary>Both groups as meta.json had them when this was worked out, to tell whether they changed since.</summary>
    public required string Fingerprint { get; init; }

    public List<MergeStep> Steps { get; } = new();

    /// <summary>Game paths and manipulation identities the options joined already have.</summary>
    public List<string> Clashes => Steps.Where(s => s.Join != null).SelectMany(s => s.Join!.Clashes).ToList();

    /// <summary>Whether a file of the user's own is set up where a join would put one: the merge can't go.</summary>
    public bool Blocked => Steps.Any(s => s.Join is { Blocked.Count: > 0 });

    /// <summary>The files the joins leave behind: they go into the merge's backup, and are deleted after it once nothing needs them.</summary>
    public List<string> LeftBehind => Steps.SelectMany(s => s.LeftBehind).DistinctBy(PathNormalizer.RelKey).ToList();
}

/// <summary>What one step of <see cref="GroupMerge.Apply"/> did: a join's result, or where the options went whose address changed.</summary>
internal sealed record MergeDone(MovePlan? Join, MoveResult? Result, IReadOnlyDictionary<OptionRef, OptionRef> Moved);

/// <summary>What <see cref="GroupMerge.Apply"/> did, step by step in its order (the group's removal last), and the target group at its address now.</summary>
internal sealed record GroupMergeResult(string Into, IReadOnlyList<MergeDone> Steps);

/// <summary>
/// Dragging a group of an open mod onto another group, as the build window merges two groups: each
/// option joins the option of the same name there (as dragging it does, see <see cref="OptionMove"/>),
/// or comes along as a new option with everything it holds, and the emptied group goes.
/// </summary>
internal static class GroupMerge
{
    private const string Changed = "The mod changed meanwhile. Nothing was merged.";

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Why the group can't be dropped there, or null when it can. Asked every frame a drag hovers, so it plans nothing.</summary>
    public static string? WhyNot(PenumbraModMeta meta, string fromId, MoveDrop drop)
    {
        if (drop.GroupId is not { } intoId)
            return "Drop a group on another group.";
        if (meta.FindGroupView(fromId) is not { } from || meta.FindGroupView(intoId) is not { } into)
            return "That group is no longer in the mod.";
        if (from.Index == into.Index)
            return "It is here already.";
        if (drop.At != DropAt.Into)
            return null;   // only the order changes, which any kind of group takes
        if (!OptionMove.TakesMoves(meta, from.Id) || !OptionMove.TakesMoves(meta, into.Id))
            return OptionMove.CantTake;
        // Two of one name would both join one option there, the second over the first.
        if (from.Options.GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
            return $"{from.Name} has two options named {twice.First().Name}. Rename one first.";
        int brought = from.Options.Count(o => !into.Options.Any(t => Same(t.Name, o.Name)));
        return into.Options.Count + brought > PenumbraModMeta.MaxOptions(into.Type)
            ? $"{into.Name} can't take more than {PenumbraModMeta.MaxOptions(into.Type)} options."
            : null;
    }

    /// <summary>The options of <paramref name="fromId"/> a merge into <paramref name="intoId"/> joins to the option of their name there, as the mod is now; the others come along whole.</summary>
    public static Dictionary<OptionRef, OptionRef> Joins(PenumbraModMeta meta, string fromId, string intoId)
    {
        var joins = new Dictionary<OptionRef, OptionRef>();
        if (meta.FindGroupView(fromId) is not { } from || meta.FindGroupView(intoId) is not { } into)
            return joins;
        foreach (var option in from.Options)
            if (into.Options.FirstOrDefault(o => Same(o.Name, option.Name)) is { } match)
                joins.TryAdd(option.Ref, match.Ref);
        return joins;
    }

    /// <summary>
    /// Works out a merge, one option at a time on a copy of <paramref name="meta"/>, so each step sees the
    /// mod as the steps before leave it: an option whose name the target group has joins that option (see
    /// <see cref="OptionMove.Plan"/> for the other arguments), any other comes along. Stops at the first
    /// join a file of the user's own blocks (<see cref="MergePlan.Blocked"/>).
    /// </summary>
    public static MergePlan Plan(PenumbraModMeta meta, string modFolder, string fromId, string intoId, IReadOnlySet<string> inUse,
        IReadOnlySet<string> ledgerOriginals, Func<OptionRef, string, bool> replaced)
    {
        if (WhyNot(meta, fromId, new MoveDrop(null, intoId)) is { } why)
            throw new InvalidOperationException(why);
        var from = meta.FindGroupView(fromId)!;
        var into = meta.FindGroupView(intoId)!;
        var plan = new MergePlan
        {
            From        = from.Id,
            Into        = into.Id,
            FromName    = from.Name,
            IntoName    = into.Name,
            Fingerprint = Fingerprint(meta, from.Id, into.Id),
        };

        var work = meta.Clone();
        var noUses = Array.Empty<string>();
        var noneStay = new HashSet<string>(StringComparer.Ordinal);
        while (work.FindGroupView(from.Id) is { Options.Count: > 0 } left)
        {
            var option = left.Options[0];
            var match = work.FindGroupView(into.Id)?.Options.FirstOrDefault(o => Same(o.Name, option.Name));
            if (match == null)
            {
                if (work.MoveOptionInto(option.Ref, into.Id, out _) == null)
                    throw new InvalidOperationException($"{into.Name} can't take {option.Name}.");
                plan.Steps.Add(new MergeStep(option.Name, null, noUses));
                continue;
            }

            var join = OptionMove.Plan(work, modFolder, new MoveSource(option.Ref, null), match.Ref, noUses, noneStay, inUse, ledgerOriginals, replaced);
            join.RemovesGroup = null;   // the group goes once, after its last option
            plan.Steps.Add(new MergeStep(option.Name, join, ModSession.MoveLeftBehind(work, join)));
            if (join.Blocked.Count > 0)
                break;
            OptionMove.Apply(work, join, replaceClashes: true);
        }
        return plan;
    }

    private static string Fingerprint(PenumbraModMeta meta, string fromId, string intoId)
        => $"{meta.CopyGroup(fromId)?.ToString(Formatting.None)}\n{meta.CopyGroup(intoId)?.ToString(Formatting.None)}";

    /// <summary>
    /// Copies the files the joins take to their new places (off the render thread, see <see cref="OptionMove.Write"/>),
    /// in the plan's order. When one fails, everything written is deleted again and the error is thrown. Returns the files written.
    /// </summary>
    public static IReadOnlyList<string> Write(string modFolder, MergePlan plan)
    {
        var written = new List<string>();
        try
        {
            foreach (var step in plan.Steps)
                if (step.Join is { } join)
                    written.AddRange(OptionMove.Write(modFolder, join));
            return written;
        }
        catch
        {
            ModPaste.Delete(written);
            throw;
        }
    }

    /// <summary>
    /// Puts a merge into <paramref name="meta"/>, its files written by now (inside one
    /// <see cref="ModProject.EditStructure"/>, which throws the copy away when this throws): each option
    /// joins or comes along in the plan's order, then the emptied group goes. Throws when either group
    /// changed since the plan, a file of the user's own blocks it, or something is in the way and
    /// <paramref name="replaceClashes"/> is not set.
    /// </summary>
    public static GroupMergeResult Apply(PenumbraModMeta meta, MergePlan plan, bool replaceClashes)
    {
        if (meta.FindGroupView(plan.From)?.Name != plan.FromName || meta.FindGroupView(plan.Into)?.Name != plan.IntoName
            || Fingerprint(meta, plan.From, plan.Into) != plan.Fingerprint)
            throw new InvalidOperationException(Changed);
        if (plan.Blocked)
            throw new InvalidOperationException("A file of your own replaces one of these here. Undo that first.");
        if (!replaceClashes && plan.Clashes.Count > 0)
            throw new InvalidOperationException($"Something is in the way in {plan.IntoName}.");

        var done = new List<MergeDone>();
        var nowhere = new Dictionary<OptionRef, OptionRef>();
        foreach (var step in plan.Steps)
        {
            if (step.Join is { } join)
            {
                MoveResult joined;
                try
                {
                    joined = OptionMove.Apply(meta, join, replaceClashes);
                }
                catch (InvalidOperationException ex) when (ex.Message.EndsWith("Nothing was moved.", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(Changed);
                }
                done.Add(new MergeDone(join, joined, nowhere));
                continue;
            }
            if (meta.FindGroupView(plan.From)?.Options.FirstOrDefault() is not { } first
                || meta.MoveOptionInto(first.Ref, plan.Into, out var moved) == null)
                throw new InvalidOperationException(Changed);
            done.Add(new MergeDone(null, null, moved));
        }

        if (meta.FindGroupView(plan.From) is not { Options.Count: 0 } emptied || meta.FindGroupView(plan.Into) is not { } into)
            throw new InvalidOperationException(Changed);
        // A group addressed by position moves up when the one before it goes.
        int intoAt = emptied.Index < into.Index ? into.Index - 1 : into.Index;
        if (!meta.RemoveGroup(emptied.Id, out var after))
            throw new InvalidOperationException(Changed);
        done.Add(new MergeDone(null, null, after));
        return new GroupMergeResult(meta.Groups.First(g => g.Index == intoAt).Id, done);
    }

    /// <summary>
    /// Points what was set up here at where a merge put it (after <see cref="Apply"/>), step by step in its
    /// order: a join's set-ups as <see cref="OptionMove.Retarget"/> points them, the others after the
    /// options whose address changed. Returns whether anything changed.
    /// </summary>
    public static bool Retarget(StudioProject sidecar, string modFolder, GroupMergeResult result)
    {
        bool changed = false;
        foreach (var step in result.Steps)
            changed |= step.Join != null && step.Result != null
                ? OptionMove.Retarget(sidecar, modFolder, step.Join, step.Result)
                : OptionMove.Readdress(sidecar, step.Moved);
        return changed;
    }

    /// <summary>Where <paramref name="option"/> is addressed after the merge: the option it joined, or itself where it went.</summary>
    public static OptionRef Follow(OptionRef option, GroupMergeResult result)
    {
        foreach (var step in result.Steps)
        {
            if (step.Result is { } joined)
                option = joined.Gone.Contains(option) ? joined.Target : joined.Moved.TryGetValue(option, out var up) ? up : option;
            else if (step.Moved.TryGetValue(option, out var now))
                option = now;
        }
        return option;
    }
}
