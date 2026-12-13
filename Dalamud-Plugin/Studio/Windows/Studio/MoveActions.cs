using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>
/// Dragging an option, or a file with what it uses, onto another option or group of the open mod to
/// move it there (see <see cref="OptionMove"/>), or a group onto another group to merge it into that
/// one (see <see cref="GroupMerge"/>): why a target refuses it while it hovers, the move worked out
/// once it lands, and a prompt when the target has something in the way.
/// </summary>
internal sealed class MoveActions
{
    private const string PromptId = "###StudioMoveClash";
    private const string BlockedText = "You already have a file replacing one of these here. Undo that first.";
    private const string ForeignText = "Drag within the same mod.";

    private readonly ModEditor _editor;
    private readonly ModSession _session;

    // The drop the prompt asks about, and the move (or a group's merge) as it was worked out when it landed.
    private (ModEntry Entry, MoveDrop Drop, MovePlan? Plan, MergePlan? Merge)? _asked;
    private bool _open;

    public MoveActions(ModEditor editor, ModSession session)
    {
        _editor  = editor;
        _session = session;
    }

    private static MoveSource Source(ModEntry entry) => new(entry.Option, entry.GamePath);

    /// <summary>
    /// Why options joining others (old address to the one joined) would bring an item's part the window holds together with
    /// its own copy in one option (see <c>PortSession.WhyNotMove</c>), or null; null when the window has no items.
    /// </summary>
    public Func<IReadOnlyDictionary<OptionRef, OptionRef>, string?>? HeldClash { get; set; }

    /// <summary>Why <paramref name="entry"/> can't be dropped on <paramref name="drop"/>, or null. Asked every frame a drag hovers, so it plans nothing.</summary>
    public string? Reject(ModEntry entry, MoveDrop drop)
    {
        // Another mod window's option or file: its address (a "#1/#1" one too) means something else here.
        if (!MoveInputs.SameMod(entry.Mod, _session.Project?.FolderPath))
            return ForeignText;
        if (!_editor.CanMove(out var reason))
            return reason;
        if (entry.Group is { } group)
        {
            if (_session.Project is not { } open)
                return "The mod is closed.";
            return GroupMerge.WhyNot(open.Meta, group, drop)
                ?? (drop.GroupId is { } into ? HeldClash?.Invoke(GroupMerge.Joins(open.Meta, group, into)) : null);
        }
        // A file move is worked out from the tree: never from one built before the mod's last change.
        if (!_editor.Graphs.IsCurrent(_session))
            return "Wait until the mod's files are read.";
        if (_session.Project is not { } project)
            return "The mod is closed.";
        var source = Source(entry);
        return OptionMove.WhyNot(project.Meta, source, drop)
            ?? (entry.GamePath == null && OptionMove.Resolve(project.Meta, source, drop) is { } target
                ? HeldClash?.Invoke(new Dictionary<OptionRef, OptionRef> { [source.Option] = target })
                : null);
    }

    /// <summary>
    /// Makes the last drawn item draggable, carrying <paramref name="entry"/>, when it is of the
    /// default files or of a group a move can leave (see <see cref="OptionMove.TakesMoves"/>), or is
    /// such a group itself. Only asked while the item is held, so a list of tiles doesn't look into
    /// every group each frame. <paramref name="files"/>: an option's files, or a group's options.
    /// </summary>
    public void Source(ModEntry entry, int files = 0)
    {
        if (!ImGui.IsItemActive() || _session.Project is not { } project)
            return;
        bool leaves = entry.Group is { } group      ? OptionMove.TakesMoves(project.Meta, group)
                    : entry.Option.IsDefault        ? entry.GamePath != null
                    : OptionMove.TakesMoves(project.Meta, entry.Option.Group);
        if (leaves)
            ModEntryDrop.Source(entry with { Mod = project.FolderPath }, files);
    }

    /// <summary>What dropping <paramref name="entry"/> on <paramref name="drop"/> does, for its tooltip.</summary>
    public string Hint(ModEntry entry, MoveDrop drop)
    {
        if (entry.Group is { } from)
            return _session.Project is { } open && drop.GroupId is { } into && GroupMerge.WhyNot(open.Meta, from, drop) == null
                ? $"Merge into {open.Meta.FindGroupView(into)?.Name}"
                : string.Empty;
        if (_session.Project is not { } project || OptionMove.Resolve(project.Meta, Source(entry), drop) is not { } target)
            return string.Empty;
        var meta = project.Meta;
        return target.IsDefault     ? "Move into the default files"
             : drop.GroupId != null ? $"Move into {meta.OptionName(target)}"
             : $"Move into {meta.OptionLabel(target)}";
    }

    /// <summary>A drop that landed: worked out against the mod now; with something in the way it asks first, else it moves.</summary>
    public void Drop(ModEntry entry, MoveDrop drop)
    {
        if (entry.Group != null)
        {
            if (MergeFor(entry, drop) is not { } merge)
                return;
            if (merge.Clashes.Count > 0)
            {
                _asked = (entry, drop, null, merge);
                _open = true;
                return;
            }
            _editor.Merge(merge, replaceClashes: false);
            return;
        }

        if (PlanFor(entry, drop) is not { } plan)
            return;
        if (plan.Clashes.Count > 0)
        {
            _asked = (entry, drop, plan, null);
            _open = true;
            return;
        }
        _editor.Move(plan, replaceClashes: false);
    }

    /// <summary>A group's merge worked out against the mod as it is now, or null with why in the status.</summary>
    private MergePlan? MergeFor(ModEntry entry, MoveDrop drop)
    {
        if (Reject(entry, drop) is { } why)
        {
            Notify(why);
            return null;
        }
        if (_session.Project is not { } project || entry.Group is not { } from || drop.GroupId is not { } into)
            return null;
        if (!MoveInputs.SameMod(entry.Mod, project.FolderPath))
        {
            Notify(ForeignText);   // never planned against this mod, whatever Reject says
            return null;
        }

        MergePlan plan;
        try
        {
            plan = GroupMerge.Plan(project.Meta, project.FolderPath, from, into, project.RelKeysInUse(readDisk: true),
                MoveInputs.LedgerOriginals(project.Sidecar), (option, key) => MoveInputs.Replaced(project.Sidecar, option, key));
        }
        catch (Exception ex)
        {
            Notify(ex.Message);
            return null;
        }
        if (plan.Blocked)
        {
            Notify(BlockedText);
            return null;
        }
        return plan;
    }

    /// <summary>The move worked out against the mod as it is now, or null with why in the status.</summary>
    private MovePlan? PlanFor(ModEntry entry, MoveDrop drop)
    {
        if (Reject(entry, drop) is { } why)
        {
            Notify(why);
            return null;
        }
        if (_session.Project is not { } project)
            return null;
        if (!MoveInputs.SameMod(entry.Mod, project.FolderPath))
        {
            Notify(ForeignText);   // never planned against this mod, whatever Reject says
            return null;
        }
        var meta = project.Meta;
        var source = Source(entry);
        if (OptionMove.Resolve(meta, source, drop) is not { } target)
            return null;

        IReadOnlyList<string> withUses = Array.Empty<string>();
        IReadOnlySet<string> usedByStaying = new HashSet<string>(StringComparer.Ordinal);
        if (entry.GamePath is { } path)
        {
            var graph = _session.Graph;
            if (graph.Find(path, entry.Option) is not { } node || !MoveInputs.Carried(node, entry.Option))
            {
                Notify("Wait until the mod's files are read.");
                return null;
            }
            var uses = MoveInputs.Uses(node);
            withUses = uses.Select(n => n.GamePath).ToList();
            usedByStaying = MoveInputs.UsedByStaying(graph.Nodes.Values, node, uses);
        }

        MovePlan plan;
        try
        {
            plan = OptionMove.Plan(meta, project.FolderPath, source, target, withUses, usedByStaying,
                project.RelKeysInUse(readDisk: true), MoveInputs.LedgerOriginals(project.Sidecar),
                (option, key) => MoveInputs.Replaced(project.Sidecar, option, key));
        }
        catch (Exception ex)
        {
            Notify(ex.Message);
            return null;
        }
        if (plan.Blocked.Count > 0)
        {
            Notify(BlockedText);
            return null;
        }
        return plan;
    }

    private void Notify(string text) => _session.Notify(text, Severity.Warning);

    /// <summary>Draws the prompt; called once per frame at the window root.</summary>
    public void DrawPopups()
    {
        if (_asked is not { } asked)
            return;
        var meta = _session.Project?.Meta;
        // What has something in the way: a merge's target group, or a move's target option.
        string into, label;
        bool there;
        List<string> clashes;
        if (asked.Merge is { } merge)
        {
            into    = merge.IntoName;
            label   = merge.IntoName;
            there   = meta?.FindGroupView(merge.Into)?.Name == merge.IntoName;
            clashes = MoveInputs.Listed(merge.Clashes);
        }
        else
        {
            var target = asked.Plan!.Target;
            into    = target.IsDefault ? "the default files" : meta?.OptionName(target) ?? string.Empty;
            label   = meta?.OptionLabel(target) ?? string.Empty;
            there   = meta != null && meta.OptionExists(target);
            clashes = MoveInputs.Listed(asked.Plan.Clashes);
        }
        var title = $"Replace a file in {into}?{PromptId}";
        if (_open)
        {
            ImGui.OpenPopup(title);
            _open = false;
        }

        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(title, ImGuiWindowFlags.AlwaysAutoResize))
        {
            _asked = null;
            return;
        }
        if (!there)
        {
            _asked = null;
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + Theme.S(440));
        ImGui.TextUnformatted(MoveInputs.ClashText(label, clashes));
        ImGui.PopTextWrapPos();
        Lu.Tooltip(string.Join("\n", clashes.Take(30)) + (clashes.Count > 30 ? $"\nand {clashes.Count - 30} more" : string.Empty));
        ImGui.Spacing();

        bool close = false;
        bool canMove = _editor.CanMove(out var busy);
        using (Lu.Disabled(!canMove))
        {
            if (Lu.PrimaryButton("Replace", FontAwesomeIcon.ExchangeAlt, width: Theme.S(120)) && canMove)
            {
                // Worked out once more right before it goes: the mod may have changed since the drop.
                if (asked.Merge != null)
                {
                    if (MergeFor(asked.Entry, asked.Drop) is { } freshMerge)
                        _editor.Merge(freshMerge, replaceClashes: true);
                }
                else if (PlanFor(asked.Entry, asked.Drop) is { } fresh)
                    _editor.Move(fresh, replaceClashes: true);
                close = true;
            }
        }
        if (!canMove)
            Lu.Tooltip(busy);
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)))
            close = true;
        if (close)
        {
            _asked = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }
}

/// <summary>
/// What a move is worked out from, besides meta.json (see <see cref="OptionMove.Plan"/>): what a
/// dragged file uses and what stays in its option uses, from the resource tree, and what is set up
/// here, from the sidecar.
/// </summary>
internal static class MoveInputs
{
    /// <summary>Whether a dragged entry comes from the mod in <paramref name="folder"/>: one from another mod window never moves anything here.</summary>
    public static bool SameMod(string entryMod, string? folder)
        => entryMod.Length > 0 && !string.IsNullOrEmpty(folder)
        && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(entryMod)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a node is one of the mod's files in <paramref name="option"/>: what a file move takes along.</summary>
    public static bool Carried(ResourceNode node, OptionRef option)
        => node.Origin is OriginKind.ModFile or OriginKind.Added && node.RelPath.Length > 0 && node.Option == option;

    /// <summary>The files of the node's own option it uses, through everything it loads, as "Copy with what it uses" walks them.</summary>
    public static List<ResourceNode> Uses(ResourceNode node)
        => Reached(node.Children.Select(c => c.Node), node.Option, stopAt: node);

    /// <summary>
    /// The game paths of the files in the dragged file's option that the entries staying there use:
    /// from each of its files the move doesn't take, through everything they load, the files the move
    /// takes too (those stay as well, so what they use counts). Not through the dragged file, which goes anyway.
    /// The default files also serve every option that lacks a path, so for a file of theirs what any
    /// option's files use counts too.
    /// </summary>
    public static HashSet<string> UsedByStaying(IEnumerable<ResourceNode> nodes, ResourceNode dragged, IEnumerable<ResourceNode> uses)
    {
        var option = dragged.Option;
        var moving = uses.Append(dragged).Select(n => PathNormalizer.GamePath(n.GamePath)).ToHashSet(StringComparer.Ordinal);
        var staying = nodes.Where(n => Carried(n, option) && !moving.Contains(PathNormalizer.GamePath(n.GamePath))
                                    || option.IsDefault && n.IsModContent && !n.Option.IsDefault);
        return Reached(staying.SelectMany(n => n.Children.Select(c => c.Node)), option, stopAt: dragged)
            .Select(n => PathNormalizer.GamePath(n.GamePath))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The files of <paramref name="option"/> reached from <paramref name="from"/>, in the order a tree lists them; <paramref name="stopAt"/> neither counts nor is walked through.</summary>
    private static List<ResourceNode> Reached(IEnumerable<ResourceNode> from, OptionRef option, ResourceNode stopAt)
    {
        var found = new List<ResourceNode>();
        var seen = new HashSet<ResourceNode>();
        var pending = new Stack<ResourceNode>(from.Reverse());
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current == stopAt || !seen.Add(current))
                continue;
            if (Carried(current, option))
                found.Add(current);
            foreach (var child in Enumerable.Reverse(current.Children))
                pending.Push(child.Node);
        }
        return found;
    }

    /// <summary>The files the ledger's entries pointed at before they were repointed here, as rel keys: those stay where they are.</summary>
    public static HashSet<string> LedgerOriginals(StudioProject sidecar)
        => sidecar.Ledger.Files.Where(f => !string.IsNullOrEmpty(f.OriginalRelPath))
            .Select(f => PathNormalizer.RelKey(f.OriginalRelPath!))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Whether something of the user's own is set up in <paramref name="option"/> at <paramref name="key"/>:
    /// a replacement at that game path, or a metadata edit of that identity (a removal, or one not written yet, too).
    /// </summary>
    public static bool Replaced(StudioProject sidecar, OptionRef option, string key)
        => sidecar.Replacements.Any(r => OptionRef.Parse(r.Option) == option && PathNormalizer.SameGamePath(r.GamePath, key))
        || sidecar.Manipulations.Any(m => OptionRef.Parse(m.Option) == option && string.Equals(m.Identity, key, StringComparison.Ordinal));

    /// <summary>Game paths and metadata identities once each: a file and a swap at one path list it twice.</summary>
    public static List<string> Listed(IEnumerable<string> keys)
        => keys.DistinctBy(k => IsIdentity(k) ? k : PathNormalizer.GamePath(k)).ToList();

    /// <summary>What the prompt says the target has in the way (<paramref name="clashes"/> listed once each).</summary>
    public static string ClashText(string target, IReadOnlyList<string> clashes)
    {
        var first = clashes.Count == 0 ? string.Empty : IsIdentity(clashes[0]) ? clashes[0] : Path.GetFileName(clashes[0].Replace('\\', '/'));
        var more = clashes.Count > 1 ? $" and {clashes.Count - 1} more" : string.Empty;
        return $"{target} already has {first}{more}. Moving will replace it and move the old one to backups.";
    }

    // A manipulation's identity ("Eqp|SetId=101|Slot=Body"); a game path has no '|'.
    private static bool IsIdentity(string key) => key.Contains('|');
}
