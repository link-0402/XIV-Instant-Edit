using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Project;

/// <summary>What is dragged: a whole option (<see cref="GamePath"/> null), or one file of an option or of the default files.</summary>
internal readonly record struct MoveSource(OptionRef Option, string? GamePath);

/// <summary>Where it is dropped: on an option (or the default files), or on a group. Exactly one is set.</summary>
/// <param name="At">Beside it instead of into it: a whole option beside an option, a group beside a group.</param>
internal readonly record struct MoveDrop(OptionRef? Option, string? GroupId, DropAt At = DropAt.Into);

/// <summary>
/// One file entry a move takes into the target. <see cref="KeepInSource"/>: a used file another
/// entry staying in the source also uses, so the source keeps its entry and the target gets one too.
/// <see cref="CopiesFile"/>: whether the file goes to a new place in the mod folder.
/// </summary>
internal sealed record MoveEntry(string GamePath, string FromRel, string ToRel, bool KeepInSource, bool CopiesFile);

/// <summary>A move worked out against the mod: the entries and where their files go, what clashes, and what goes afterwards.</summary>
internal sealed class MovePlan
{
    public required MoveSource Source { get; init; }

    /// <summary>The option it goes into (a group drop resolved to its option of the same name).</summary>
    public required OptionRef Target { get; init; }

    /// <summary>
    /// The target's group and option names when this was worked out (null for the default files): on a
    /// mod without ids an address names whatever sits there now, so a group that went meanwhile is caught by them.
    /// </summary>
    public string? TargetGroupName { get; init; }
    public string? TargetOptionName { get; init; }

    public List<MoveEntry> Entries { get; } = new();
    public List<(string GamePath, string Target)> Swaps { get; } = new();
    public List<JObject> Manipulations { get; } = new();

    /// <summary>Game paths of files and swaps, and manipulation identities, the target has already.</summary>
    public List<string> Clashes { get; } = new();

    /// <summary>Game paths where a file of the user's own is set up in the target: the move can't go there.</summary>
    public List<string> Blocked { get; } = new();

    /// <summary>Whether the source option is left empty and goes.</summary>
    public bool RemovesOption { get; set; }

    /// <summary>The source group, when nothing left in it carries files, swaps or manipulations.</summary>
    public string? RemovesGroup { get; set; }

    /// <summary>The source option as meta.json had it when this was worked out, to tell whether it changed since.</summary>
    public required string SourceFingerprint { get; init; }

    /// <summary>The source option's name, or the file's.</summary>
    public required string Name { get; init; }
}

/// <summary>
/// What <see cref="OptionMove.Apply"/> did: the target at its address now, the options that went
/// (by their old addresses), the options that moved up (old address to new, see
/// <see cref="ModProject.ForgetOptions"/>), and the name of the group that went.
/// </summary>
internal sealed record MoveResult(OptionRef Target, IReadOnlyList<OptionRef> Gone, IReadOnlyDictionary<OptionRef, OptionRef> Moved, string? RemovedGroupName);

/// <summary>
/// Moving an option's entries, or one file with what it uses, into another option of the same mod.
/// A drop never makes an option, group or switch: a group takes it only into its option of the
/// same name. This part only works out the move; the source option and group go when it empties them.
/// </summary>
internal static class OptionMove
{
    internal const string CantTake = "This group type does not support moves.";

    /// <summary>
    /// Where the option a move emptied went, by its old address: a whole option's entries joined the target (at its address
    /// now). An option a file move emptied, and a removed group's other options, went nowhere, so they are not listed.
    /// </summary>
    public static IReadOnlyDictionary<OptionRef, OptionRef> Joined(MovePlan plan, MoveResult result)
        => plan.Source.GamePath == null && result.Gone.Contains(plan.Source.Option)
            ? new Dictionary<OptionRef, OptionRef> { [plan.Source.Option] = result.Target }
            : new Dictionary<OptionRef, OptionRef>();

    /// <summary>Why it can't be dropped there, or null when it can.</summary>
    public static string? WhyNot(PenumbraModMeta meta, MoveSource source, MoveDrop drop)
    {
        if (source.Option.IsDefault && source.GamePath == null)
            return "The default files cannot be moved.";
        if (!meta.OptionExists(source.Option))
            return "That option is no longer in the mod.";
        if (!source.Option.IsDefault && !TakesMoves(meta, source.Option.Group))
            return CantTake;
        if (source.GamePath != null && !meta.TryGetFile(source.Option, source.GamePath, out _))
            return "That file is no longer in the option.";
        if (Place(meta, source, drop) is { } place)
        {
            if (!TakesMoves(meta, place.Group) || meta.FindGroupView(place.Group) is not { } into)
                return CantTake;
            if (into.Options.Any(o => o.Ref == source.Option))
                return drop.Option == source.Option ? "It is already here." : null;
            return SameName(into, meta.OptionName(source.Option)) != null ? $"{into.Name} already has an option named {meta.OptionName(source.Option)}."
                 : PenumbraModMeta.WhyNoNewOption(into);
        }

        if (drop.Option is { } option)
        {
            if (!option.IsDefault && !TakesMoves(meta, option.Group))
                return CantTake;
            if (!meta.OptionExists(option))
                return "That option is no longer in the mod.";
            return option == source.Option ? "It is already here." : null;
        }

        if (drop.GroupId is not { } groupId)
            return "Drop on an option.";
        if (meta.FindGroupView(groupId) is not { } group)
            return "That group is no longer in the mod.";
        if (!TakesMoves(meta, group.Id))
            return CantTake;
        if (source.Option.IsDefault)
            return "Drop on an option.";   // the default files have no option name to match
        var name = meta.OptionName(source.Option);
        if (SameName(group, name) is not { } match)
            return $"{group.Name} has no option named {name}. Drop on an option.";   // a file: it needs an option to go into
        return match == source.Option ? "It is already here." : null;
    }

    /// <summary>
    /// The place a whole option takes as an option of its own, counted with it still where it is: beside the option it is dropped at the
    /// edge of, or last in a group without an option of its name. Null when the drop joins it to another option.
    /// </summary>
    public static (string Group, int Index)? Place(PenumbraModMeta meta, MoveSource source, MoveDrop drop)
    {
        if (source.GamePath != null || source.Option.IsDefault)
            return null;
        if (drop is { At: not DropAt.Into, Option: { IsDefault: false } beside } && meta.FindGroupView(beside.Group) is { } theirs
            && theirs.Options.FirstOrDefault(o => o.Ref == beside) is { } at)
            return (theirs.Id, drop.At == DropAt.After ? at.Index + 1 : at.Index);
        return drop.GroupId is { } id && meta.FindGroupView(id) is { } group && SameName(group, meta.OptionName(source.Option)) == null
            ? (group.Id, group.Options.Count)
            : null;
    }

    /// <summary>The option a drop goes into, or null when it can't be dropped there or becomes an option of its own (<see cref="Place"/>).</summary>
    public static OptionRef? Resolve(PenumbraModMeta meta, MoveSource source, MoveDrop drop)
    {
        if (WhyNot(meta, source, drop) != null || Place(meta, source, drop) != null)
            return null;
        return drop.Option ?? SameName(meta.FindGroupView(drop.GroupId!)!, meta.OptionName(source.Option));
    }

    /// <summary>Single and Multi groups that aren't attribute groups: the only ones a move goes into or out of.</summary>
    public static bool TakesMoves(PenumbraModMeta meta, string groupId)
        => meta.FindGroupView(groupId) is { Type: ModGroupType.Single or ModGroupType.Multi }
        && meta.CopyGroup(groupId) is { } group && !ModPaste.IsAttributeGroup(group);

    private static OptionRef? SameName(ModGroupView group, string name)
        => group.Options.FirstOrDefault(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase))?.Ref;

    /// <summary>
    /// Works out a move into <paramref name="target"/>: for an option, its files, swaps and
    /// manipulations; for a file, its entry and those of <paramref name="withUses"/> (the files of
    /// the same option it uses). One of those whose game path is in <paramref name="usedByStaying"/>
    /// (what the entries staying in the source use, from the resource tree) stays in the source too.
    /// That set has to be whole already: it includes what the kept files themselves use, since
    /// this doesn't follow uses through them.
    /// Each file goes where the mod window puts that option's files, made free against
    /// <paramref name="inUse"/> (see ModProject.RelKeysInUse), what meta.json points at and the files
    /// there; one that something outside the move still uses, a ledger's original
    /// (<paramref name="ledgerOriginals"/>, rel keys), or one in its place already stays where it is.
    /// <paramref name="replaced"/> says whether a file of the user's own is set up at a game path of an
    /// option (from the sidecar's replacements), or, asked with the identity of each moved
    /// manipulation, whether any metadata edit of the target's own is set up there (from the sidecar's
    /// manipulations, removals and edits not yet written included).
    /// </summary>
    public static MovePlan Plan(PenumbraModMeta meta, string modFolder, MoveSource source, OptionRef target,
        IReadOnlyList<string> withUses, IReadOnlySet<string> usedByStaying, IReadOnlySet<string> inUse,
        IReadOnlySet<string> ledgerOriginals, Func<OptionRef, string, bool> replaced)
    {
        if (WhyNot(meta, source, new MoveDrop(target, null)) is { } why)
            throw new InvalidOperationException(why);
        var carrier = meta.CopyCarrier(source.Option) ?? throw new InvalidOperationException("That option is no longer in the mod.");

        var plan = new MovePlan
        {
            Source            = source,
            Target            = target,
            TargetGroupName   = target.IsDefault ? null : meta.FindGroupView(target.Group)?.Name,
            TargetOptionName  = target.IsDefault ? null : meta.OptionName(target),
            SourceFingerprint = carrier.ToString(Formatting.None),
            Name              = source.GamePath is { } file ? Path.GetFileName(file.Replace('\\', '/')) : meta.OptionName(source.Option),
        };

        var files = meta.FilesOf(source.Option).ToList();
        List<(string GamePath, string RelPath)> moving;
        var kept = new HashSet<string>(StringComparer.Ordinal);
        if (source.GamePath is not { } dragged)
        {
            moving = files;
            plan.Swaps.AddRange(meta.SwapsOf(source.Option));
            plan.Manipulations.AddRange(meta.Manipulations(source.Option).Select(m => (JObject)m.DeepClone()));
        }
        else
        {
            var byPath = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
            foreach (var entry in files)
                byPath.TryAdd(PathNormalizer.GamePath(entry.GamePath), entry);
            moving = new[] { dragged }.Concat(withUses).Select(PathNormalizer.GamePath).Distinct()
                .Where(byPath.ContainsKey).Select(p => byPath[p]).ToList();
            var staying = usedByStaying.Select(PathNormalizer.GamePath).ToHashSet(StringComparer.Ordinal);
            kept = moving.Select(m => PathNormalizer.GamePath(m.GamePath))
                .Where(p => p != PathNormalizer.GamePath(dragged) && staying.Contains(p))
                .ToHashSet(StringComparer.Ordinal);
        }

        var movingPaths = moving.Select(m => PathNormalizer.GamePath(m.GamePath)).ToHashSet(StringComparer.Ordinal);
        // What stays pointed at a rel once the move is done: everything but the entries it takes out of the source.
        var outside = meta.AllFiles()
            .Where(f => !f.IsAbsolute && !(f.Option == source.Option && movingPaths.Contains(PathNormalizer.GamePath(f.GamePath))
                                           && !kept.Contains(PathNormalizer.GamePath(f.GamePath))))
            .Select(f => PathNormalizer.RelKey(f.RelPath))
            .ToHashSet(StringComparer.Ordinal);
        var targetSwaps = meta.SwapsOf(target).Select(s => PathNormalizer.GamePath(s.GamePath)).ToHashSet(StringComparer.Ordinal);
        var referenced = meta.ReferencedRelKeys();
        var planned = new HashSet<string>(StringComparer.Ordinal);
        var byFrom = new Dictionary<string, string>(StringComparer.Ordinal);
        bool Taken(string rel)
        {
            var key = PathNormalizer.RelKey(rel);
            return planned.Contains(key) || inUse.Contains(key) || referenced.Contains(key) || File.Exists(PathNormalizer.ToDiskPath(modFolder, rel));
        }

        foreach (var (gamePath, rel) in moving)
        {
            string to;
            var fromKey = PathNormalizer.RelKey(rel);
            if (!PathNormalizer.IsSafeRel(rel))
            {
                to = rel;   // outside the mod folder: the entry moves, the file is never touched
            }
            else if (byFrom.TryGetValue(fromKey, out var already))
            {
                to = already;
            }
            else
            {
                var natural = ModWriter.ReplacementRel(meta, gamePath, target);
                to = outside.Contains(fromKey) || ledgerOriginals.Contains(fromKey) || PathNormalizer.SameRel(rel, natural)
                    ? rel
                    : ModPaste.Free(natural, Taken);
                planned.Add(PathNormalizer.RelKey(to));
                byFrom[fromKey] = to;
            }
            plan.Entries.Add(new MoveEntry(gamePath, rel, to, kept.Contains(PathNormalizer.GamePath(gamePath)), !PathNormalizer.SameRel(to, rel)));

            // A file or a swap of the target at that game path: either would fight the moved file.
            if (meta.TryGetFile(target, gamePath, out _) || targetSwaps.Contains(PathNormalizer.GamePath(gamePath)))
                plan.Clashes.Add(gamePath);
            if (replaced(target, gamePath))
                plan.Blocked.Add(gamePath);
        }

        foreach (var (gamePath, _) in plan.Swaps)
        {
            if (targetSwaps.Contains(PathNormalizer.GamePath(gamePath)) || meta.TryGetFile(target, gamePath, out _))
                plan.Clashes.Add(gamePath);
            if (replaced(target, gamePath))
                plan.Blocked.Add(gamePath);   // a swap there would take out a file of the user's own too
        }
        foreach (var manipulation in plan.Manipulations)
        {
            var identity = PenumbraModMeta.IdentityOf(manipulation);
            if (meta.FindManipulation(target, identity) != null)
                plan.Clashes.Add(identity);
            if (replaced(target, identity))
                plan.Blocked.Add(identity);   // a metadata edit of the target's own there, a removal or one not written yet too
        }

        plan.RemovesOption = source.GamePath == null
            || (!source.Option.IsDefault && kept.Count == 0 && files.All(f => movingPaths.Contains(PathNormalizer.GamePath(f.GamePath)))
                && !meta.SwapsOf(source.Option).Any() && !meta.Manipulations(source.Option).Any());
        if (plan.RemovesOption && !string.Equals(target.Group, source.Option.Group, StringComparison.OrdinalIgnoreCase)
            && meta.FindGroupView(source.Option.Group) is { } group
            && group.FileSets.Where(s => s.Ref != source.Option).All(s => !Carries(meta, s.Ref)))
            plan.RemovesGroup = group.Id;
        return plan;
    }

    private static bool Carries(PenumbraModMeta meta, OptionRef option)
        => meta.FilesOf(option).Any() || meta.SwapsOf(option).Any() || meta.Manipulations(option).Any();

    /// <summary>
    /// Copies the files a move takes to their new places (off the render thread): each to a temporary
    /// file first, then moved into place, never over a file, keeping its source's last-write time so
    /// the ledger's size and time still match. When one fails, those written are deleted again and the
    /// error is thrown. Returns the files written.
    /// </summary>
    public static IReadOnlyList<string> Write(string modFolder, MovePlan plan)
    {
        var written = new List<string>();
        var done = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var entry in plan.Entries)
            {
                if (!entry.CopiesFile || !done.Add(PathNormalizer.RelKey(entry.ToRel)))
                    continue;   // two game paths on one file: copied once
                var source = PathNormalizer.ToDiskPath(modFolder, entry.FromRel);
                var full = PathNormalizer.ToDiskPath(modFolder, entry.ToRel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                var temp = full + PenumbraModMeta.TempSuffix;
                try
                {
                    File.Copy(source, temp, overwrite: true);
                    File.SetLastWriteTimeUtc(temp, File.GetLastWriteTimeUtc(source));
                    File.Move(temp, full, overwrite: false);
                }
                catch
                {
                    ModPaste.Delete([temp]);
                    throw;
                }
                written.Add(full);
            }
            return written;
        }
        catch
        {
            ModPaste.Delete(written);
            throw;
        }
    }

    /// <summary>
    /// Puts a move into <paramref name="meta"/>, its files written by now (inside one
    /// <see cref="ModProject.EditStructure"/>): the target gets the entries, swaps and
    /// manipulations, the source loses them (but those it keeps), and the emptied option and group go.
    /// Throws, with nothing changed, when the source changed since the plan, the target is gone or
    /// has something new in the way, a file of the user's own blocks it, or something is in the way
    /// and <paramref name="replaceClashes"/> is not set.
    /// </summary>
    public static MoveResult Apply(PenumbraModMeta meta, MovePlan plan, bool replaceClashes)
    {
        var source = plan.Source.Option;
        var target = plan.Target;
        const string Changed = "The mod changed in the meantime. Nothing was moved.";
        if (meta.CopyCarrier(source)?.ToString(Formatting.None) != plan.SourceFingerprint || !meta.OptionExists(target))
            throw new InvalidOperationException(Changed);
        // An address without ids may name another option now: one whose group went before it.
        if (!target.IsDefault && (meta.FindGroupView(target.Group)?.Name != plan.TargetGroupName || meta.OptionName(target) != plan.TargetOptionName))
            throw new InvalidOperationException(Changed);
        var targetSwaps = meta.SwapsOf(target).Select(s => PathNormalizer.GamePath(s.GamePath)).ToHashSet(StringComparer.Ordinal);
        bool Listed(string clash) => plan.Clashes.Any(c => c == clash || PathNormalizer.SameGamePath(c, clash));
        if (plan.Entries.Select(e => e.GamePath).Concat(plan.Swaps.Select(s => s.GamePath))
                .Any(p => (meta.TryGetFile(target, p, out _) || targetSwaps.Contains(PathNormalizer.GamePath(p))) && !Listed(p))
            || plan.Manipulations.Select(PenumbraModMeta.IdentityOf).Any(i => meta.FindManipulation(target, i) != null && !Listed(i)))
            throw new InvalidOperationException(Changed);   // the target took something at a moved path since
        if (plan.RemovesGroup is { } emptied && meta.FindGroupView(emptied) is { } emptiedView
            && emptiedView.FileSets.Any(s => s.Ref != source && Carries(meta, s.Ref)))
            throw new InvalidOperationException(Changed);   // another option of the group took something since
        if (plan.Blocked.Count > 0)
            throw new InvalidOperationException("You already have a file replacing one of these here. Undo that first.");
        if (!replaceClashes && plan.Clashes.Count > 0)
            throw new InvalidOperationException($"There is already a conflicting entry in {meta.OptionLabel(target)}.");

        // The moved entry wins: a swap of the target at a moved file's path goes, and a file at a moved
        // swap's. All before anything is set, so a source with both at one path keeps both.
        foreach (var entry in plan.Entries)
            meta.RemoveSwap(target, entry.GamePath);
        foreach (var (gamePath, _) in plan.Swaps)
            meta.RemoveFile(target, gamePath);
        foreach (var entry in plan.Entries)
            meta.SetFile(target, entry.GamePath, entry.ToRel);
        foreach (var (gamePath, to) in plan.Swaps)
            meta.SetSwap(target, gamePath, to);
        foreach (var manipulation in plan.Manipulations)
            meta.UpsertManipulation(target, (JObject)manipulation.DeepClone());

        foreach (var entry in plan.Entries.Where(e => !e.KeepInSource))
            meta.RemoveFile(source, entry.GamePath);
        foreach (var (gamePath, _) in plan.Swaps)
            meta.RemoveSwap(source, gamePath);
        foreach (var manipulation in plan.Manipulations)
            meta.RemoveManipulation(source, PenumbraModMeta.IdentityOf(manipulation));

        // Each option moved by what goes, by its address before the edit (as ItemRemoval keeps it).
        var gone = new List<OptionRef>();
        var origin = new Dictionary<OptionRef, OptionRef>();
        OptionRef Original(OptionRef now) => origin.TryGetValue(now, out var was) ? was : now;
        if (plan.RemovesOption && meta.RemoveOption(source, out var shiftedUp))
        {
            gone.Add(source);
            foreach (var (was, now) in shiftedUp)
                origin[now] = was;
        }
        string? removedGroup = null;
        if (plan.RemovesGroup is { } groupId && meta.FindGroupView(groupId) is { } view)
        {
            var options = view.FileSets.Select(o => o.Ref).ToList();
            if (meta.RemoveGroup(groupId, out var shifted))
            {
                removedGroup = view.Name;
                gone.AddRange(options.Select(Original));
                var next = new Dictionary<OptionRef, OptionRef>();
                foreach (var (now, after) in shifted)
                    next[after] = Original(now);
                foreach (var (now, was) in origin)
                    if (!shifted.ContainsKey(now) && !options.Contains(now))
                        next.TryAdd(now, was);
                origin = next;
            }
        }
        var moved = origin.Where(p => p.Key != p.Value).ToDictionary(p => p.Value, p => p.Key);
        return new MoveResult(moved.TryGetValue(target, out var targetNow) ? targetNow : target, gone, moved, removedGroup);
    }

    /// <summary>
    /// Points what was set up here for the moved entries at the target (after <see cref="Apply"/>):
    /// replacements, metadata edits, adopted copies and ledger lines, with the ledger's files at their
    /// new places (what an entry pointed at before stays as it was). When the whole option goes, all of
    /// its set-ups follow, its added items too, and its removals are dropped: retargeted, they would
    /// take the target's own entries out. A file move leaves the source's removals and kept entries.
    /// An added item of the source whose models all moved goes along too.
    /// The target's own ledger lines and adopted copies at a path (or entry) the move replaced go: the moved
    /// entry took their place. Then whatever is addressed at an option that moved up follows it, and
    /// set-ups of the other options that went are dropped. Any replacement made from a file that was
    /// copied (in <paramref name="modFolder"/>) is made from the copy now. Returns whether anything changed.
    /// </summary>
    public static bool Retarget(StudioProject sidecar, string modFolder, MovePlan plan, MoveResult result)
    {
        var source = plan.Source.Option;
        var whole = plan.Source.GamePath == null || plan.RemovesOption;
        var into = result.Target.Serialize();
        var gone = result.Gone.ToHashSet();
        bool changed = false;

        // Before anything is retargeted: the target is still at its old address, and only its own records are.
        bool Replaced(string option, string gamePath)
            => OptionRef.Parse(option) == plan.Target && plan.Clashes.Any(c => PathNormalizer.SameGamePath(c, gamePath));
        changed |= sidecar.Ledger.Files.RemoveAll(f => Replaced(f.Option, f.GamePath)) > 0;
        changed |= sidecar.AdoptedCopies.RemoveAll(c => Replaced(c.Option, c.GamePath)) > 0;
        changed |= sidecar.Ledger.Manipulations.RemoveAll(m => OptionRef.Parse(m.Option) == plan.Target && plan.Clashes.Contains(m.Identity)) > 0;

        // The old file goes once nothing points at it: a replacement made from it is made from the copy.
        var copied = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in plan.Entries.Where(e => e.CopiesFile))
            copied.TryAdd(Path.GetFullPath(PathNormalizer.ToDiskPath(modFolder, entry.FromRel)), PathNormalizer.ToDiskPath(modFolder, entry.ToRel));
        SourceLinks.Visit(sidecar, (_, path) =>
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || !copied.TryGetValue(Path.GetFullPath(path), out var copy))
                return path;
            changed = true;
            return copy;
        });

        MoveEntry? EntryAt(string option, string gamePath)
            => OptionRef.Parse(option) != source ? null
             : plan.Entries.FirstOrDefault(e => !e.KeepInSource && PathNormalizer.SameGamePath(e.GamePath, gamePath));
        bool Follows(string option, string gamePath)
            => OptionRef.Parse(option) == source && (whole || EntryAt(option, gamePath) != null);
        bool Dropped(string option, bool removal)
            => OptionRef.Parse(option) == source ? whole && removal : gone.Contains(OptionRef.Parse(option));
        // Each set-up once: to the target when it follows the move, else after the option it was at.
        string Address(string option, bool follows)
            => follows ? into : result.Moved.TryGetValue(OptionRef.Parse(option), out var now) ? now.Serialize() : option;
        void Set(string option, bool follows, Action<string> set)
        {
            var now = Address(option, follows);
            if (now != option)
            {
                set(now);
                changed = true;
            }
        }

        changed |= sidecar.Replacements.RemoveAll(r => Dropped(r.Option, r.Removes)) > 0;
        foreach (var r in sidecar.Replacements)
            Set(r.Option, Follows(r.Option, r.GamePath), now => r.Option = now);

        changed |= sidecar.Ledger.Files.RemoveAll(f => Dropped(f.Option, f.Removed)) > 0;
        foreach (var f in sidecar.Ledger.Files)
        {
            // Only a line at the file that moved: one at another file (of the entry before) stays where it is.
            if (EntryAt(f.Option, f.GamePath) is { } entry && f.RelPath.Length > 0 && f.RelPath != entry.ToRel && PathNormalizer.SameRel(f.RelPath, entry.FromRel))
            {
                f.RelPath = entry.ToRel;
                changed = true;
            }
            Set(f.Option, Follows(f.Option, f.GamePath), now => f.Option = now);
        }

        changed |= sidecar.AdoptedCopies.RemoveAll(c => Dropped(c.Option, false)) > 0;
        foreach (var c in sidecar.AdoptedCopies)
        {
            if (EntryAt(c.Option, c.GamePath) is { } entry && c.RelPath != entry.ToRel && PathNormalizer.SameRel(c.RelPath, entry.FromRel))
            {
                c.RelPath = entry.ToRel;
                changed = true;
            }
            Set(c.Option, Follows(c.Option, c.GamePath), now => c.Option = now);
        }

        // Metadata only goes with the whole option; an added item also goes when all its models moved.
        bool Whole(string option) => whole && OptionRef.Parse(option) == source;
        changed |= sidecar.Manipulations.RemoveAll(m => Dropped(m.Option, m.Removes)) > 0;
        foreach (var m in sidecar.Manipulations)
            Set(m.Option, Whole(m.Option), now => m.Option = now);
        changed |= sidecar.Ledger.Manipulations.RemoveAll(m => Dropped(m.Option, m.Written == null)) > 0;
        foreach (var m in sidecar.Ledger.Manipulations)
            Set(m.Option, Whole(m.Option), now => m.Option = now);
        changed |= sidecar.AddedItems.RemoveAll(i => Dropped(i.Option, false)) > 0;
        foreach (var i in sidecar.AddedItems)
            Set(i.Option, Whole(i.Option) || i.Models.Count > 0 && i.Models.All(m => EntryAt(i.Option, m) != null), now => i.Option = now);
        changed |= sidecar.ProvidedMaterials.RemoveAll(p => Dropped(p.Option, false)) > 0;
        foreach (var p in sidecar.ProvidedMaterials)
            Set(p.Option, Whole(p.Option), now => p.Option = now);
        // Merged options can leave two records of one material: the one already there stays.
        var seen = new HashSet<(uint, OptionRef, string)>();
        changed |= sidecar.ProvidedMaterials.RemoveAll(p => !seen.Add((p.Item, OptionRef.Parse(p.Option), p.Material.Name.ToLowerInvariant()))) > 0;
        return changed;
    }

    /// <summary>Two address changes as one, old to new: <paramref name="first"/>, then <paramref name="then"/>. An option back where it was is left out.</summary>
    public static IReadOnlyDictionary<OptionRef, OptionRef> Then(IReadOnlyDictionary<OptionRef, OptionRef> first, IReadOnlyDictionary<OptionRef, OptionRef> then)
    {
        var both = new Dictionary<OptionRef, OptionRef>();
        foreach (var (from, to) in first)
            both[from] = then.TryGetValue(to, out var now) ? now : to;
        var moved = first.Values.ToHashSet();
        foreach (var (from, to) in then)
            if (!moved.Contains(from))
                both.TryAdd(from, to);
        return both.Where(p => p.Key != p.Value).ToDictionary(p => p.Key, p => p.Value);
    }

    /// <summary>
    /// After options changed address without leaving the mod (reordered, or taken into another group):
    /// whatever was set up here for them follows, each record looked up once, so two options that traded
    /// addresses trade their set-ups. Returns whether anything changed.
    /// </summary>
    public static bool Readdress(StudioProject sidecar, IReadOnlyDictionary<OptionRef, OptionRef> moved)
    {
        if (moved.Count == 0)
            return false;
        bool changed = false;
        string At(string option)
        {
            if (!moved.TryGetValue(OptionRef.Parse(option), out var now))
                return option;
            changed = true;
            return now.Serialize();
        }

        foreach (var r in sidecar.Replacements)
            r.Option = At(r.Option);
        foreach (var f in sidecar.Ledger.Files)
            f.Option = At(f.Option);
        foreach (var c in sidecar.AdoptedCopies)
            c.Option = At(c.Option);
        foreach (var m in sidecar.Manipulations)
            m.Option = At(m.Option);
        foreach (var m in sidecar.Ledger.Manipulations)
            m.Option = At(m.Option);
        foreach (var i in sidecar.AddedItems)
            i.Option = At(i.Option);
        foreach (var p in sidecar.ProvidedMaterials)
            p.Option = At(p.Option);
        return changed;
    }
}
