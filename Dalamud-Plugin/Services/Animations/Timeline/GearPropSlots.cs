using System.Collections.Immutable;
using System.Text;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary> A game prop slot: the unused shipped body <see cref="Body"/> of weapon set <see cref="Set"/> and its attach code. </summary>
internal sealed record GearPropSlot(ushort Set, ushort Body, string Code);

/// <summary>
/// The slots a gear model that bends rides on, and the pure rules for picking one: the shipped list, the stable start
/// of the search, the walk past busy and clashing slots.
/// </summary>
internal static class GearPropSlots
{
    /// <summary> The slots, in the order the search walks them. </summary>
    internal static readonly ImmutableArray<GearPropSlot> All = [new(1912, 1, "msg")];

    internal static string SkeletonPath(ushort set) => $"chara/weapon/w{set:D4}/skeleton/base/b0001/skl_w{set:D4}b0001.sklb";

    internal static string PapPath(ushort set) => $"chara/weapon/w{set:D4}/animation/a0001/wp_common/resident/weapon.pap";

    /// <summary>
    /// Where the search starts in <see cref="All"/>: the 32-bit FNV-1a hash (of the UTF-8 text) of the mod's directory
    /// and the source model joined by <c>|</c>, modulo the list's length. The same pick always starts at the same slot.
    /// </summary>
    internal static int Start(string modDirectory, string sourceModel)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes($"{modDirectory}|{sourceModel}"))
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return (int)(hash % (uint)All.Length);
    }

    /// <summary>
    /// Walks the slots from <paramref name="start"/>, wrapping, for the first that is neither <paramref name="busy"/> nor
    /// <paramref name="clashes"/> with the item's bones; null when none is. <paramref name="slots"/> replaces <see cref="All"/>.
    /// </summary>
    internal static GearPropSlot? Choose(int start, Func<GearPropSlot, bool> busy, Func<GearPropSlot, bool> clashes,
        ImmutableArray<GearPropSlot>? slots = null)
    {
        var list = slots ?? All;
        for (var i = 0; i < list.Length; ++i)
        {
            var slot = list[(int)(((long)start + i) % list.Length)];
            if (!busy(slot) && !clashes(slot))
                return slot;
        }
        return null;
    }

    /// <summary>
    /// Whether a slot is in use. It is free when Penumbra gives <paramref name="slotSkeletonPath"/> back unchanged
    /// (<paramref name="resolvedSkeleton"/> is the game path), or resolves it to a file inside the animation's own mod
    /// (<paramref name="ownModRoot"/>, null when it can't be saved in place) while the document already holds the slot
    /// (<paramref name="documentHolds"/>). The own mod serving it for a document that doesn't hold it means another clip
    /// of that mod does: busy. For a preview, a file inside its own running session (<paramref name="ownPreviewFolder"/>, the
    /// workspace's preview session folder) is free: Preview pressed again replaces its own. Another workspace's preview is busy.
    /// </summary>
    internal static bool Busy(string resolvedSkeleton, string slotSkeletonPath, string? ownModRoot, bool documentHolds, string? ownPreviewFolder = null)
    {
        var resolved = resolvedSkeleton.Replace('\\', '/');
        if (string.Equals(resolved, slotSkeletonPath, StringComparison.OrdinalIgnoreCase) || ownPreviewFolder is { Length: > 0 } folder &&
            Path.IsPathFullyQualified(resolvedSkeleton) && Path.IsPathFullyQualified(folder) && PathRules.IsPathWithin(resolvedSkeleton, folder))
            return false;
        if (ownModRoot is not { Length: > 0 } || !documentHolds)
            return true;
        var root = ownModRoot.Replace('\\', '/').TrimEnd('/') + "/";
        return !resolved.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary> Whether <paramref name="doc"/> has a summon on <paramref name="slot"/>, with or without a source. </summary>
    internal static bool Holds(TimelineDocument doc, GearPropSlot slot)
        => !doc.Events.IsDefault && doc.Events.Any(ev => SlotOf(ev) == slot);

    /// <summary> The slot a C198 summons, by its Model and Body values; null for anything else. </summary>
    private static GearPropSlot? SlotOf(TimelineEvent ev)
    {
        if (ev.Magic != "C198" || ev.Values is not { } values)
            return null;
        var model = values.GetValueOrDefault("Model");
        var body = values.GetValueOrDefault("Body");
        return model is >= 0 and <= ushort.MaxValue && body is >= 0 and <= ushort.MaxValue ? Of((ushort)model, (ushort)body) : null;
    }

    /// <summary>
    /// The slot a pick of <paramref name="sourceModel"/> of mod <paramref name="modDirectory"/> rides: the one the same
    /// item rides in <paramref name="doc"/> (<see cref="Existing"/>), else the first from <see cref="Start"/> that isn't
    /// <see cref="Held"/> by another item of the document, isn't <see cref="Busy"/> (<paramref name="resolve"/>: Penumbra's
    /// answer for the slot's skeleton path in the clip's collection) and whose skeleton (<paramref name="slotBones"/>: the
    /// game sklb's bone names, null when it can't be read) doesn't clash with <paramref name="itemBones"/>; null when none.
    /// Each slot is asked once, its bones only when it isn't busy. <paramref name="slots"/> replaces <see cref="All"/>.
    /// </summary>
    internal static async Task<GearPropSlot?> Find(TimelineDocument doc, string modDirectory, string sourceModel, IReadOnlyCollection<string> itemBones,
        string? ownModRoot, Func<string, Task<string>> resolve, Func<GearPropSlot, Task<IReadOnlyList<string>?>> slotBones,
        ImmutableArray<GearPropSlot>? slots = null)
    {
        if (Existing(doc, modDirectory, sourceModel) is { } existing)
            return existing;
        var list = slots ?? All;
        var held = Held(doc, modDirectory, sourceModel);
        var busy = new Dictionary<GearPropSlot, bool>();
        var clashes = new Dictionary<GearPropSlot, bool>();
        foreach (var slot in list)
        {
            var path = SkeletonPath(slot.Set);
            busy[slot] = held.Contains(slot.Set) || Busy(await resolve(path).ConfigureAwait(false), path, ownModRoot, Holds(doc, slot));
            if (busy[slot])
                continue;
            // A slot whose skeleton can't be read can't take the item's bones.
            clashes[slot] = await slotBones(slot).ConfigureAwait(false) is not { } bones || Clashes(bones, itemBones);
        }
        return Choose(Start(modDirectory, sourceModel.Replace('\\', '/').ToLowerInvariant()), slot => busy[slot],
            slot => clashes.GetValueOrDefault(slot, true), list);
    }

    /// <summary> Whether the slot and the item share a bone name other than <c>n_root</c>, which the item's bones would collide with. </summary>
    internal static bool Clashes(IEnumerable<string> slotBones, IEnumerable<string> itemBones)
    {
        var slot = new HashSet<string>(slotBones, StringComparer.Ordinal);
        slot.Remove("n_root");
        return itemBones.Any(slot.Contains);
    }

    /// <summary> The IMC edit that makes the slot's body show a bending prop: variant 1, material 1, every attribute on. </summary>
    internal static ImcManipulation ImcFor(GearPropSlot slot) => new(slot.Set, slot.Body, 1, 1, 0, 0x3FF, 0, 0, 0);

    internal static GearPropSlot? Of(ushort set, ushort body) => All.FirstOrDefault(s => s.Set == set && s.Body == body);

    /// <summary>
    /// The slot whose files a save of a bending prop writes include <paramref name="gamePath"/>: its set's skeleton and
    /// weapon.pap, or a model, material or texture of its body; null for any other path.
    /// </summary>
    internal static GearPropSlot? OfFile(string gamePath)
    {
        var path = gamePath.Replace('\\', '/');
        foreach (var slot in All)
        {
            if (string.Equals(path, SkeletonPath(slot.Set), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, PapPath(slot.Set), StringComparison.OrdinalIgnoreCase))
                return slot;
            if (path.StartsWith($"chara/weapon/w{slot.Set:D4}/obj/body/b{slot.Body:D4}/", StringComparison.OrdinalIgnoreCase) &&
                Path.GetExtension(path).ToLowerInvariant() is ".mdl" or ".mtrl" or ".tex")
                return slot;
        }
        return null;
    }

    /// <summary>
    /// The slot a prop in <paramref name="doc"/> from the same mod and model already rides, so picking it again keeps that
    /// slot without a search; null when none does.
    /// </summary>
    internal static GearPropSlot? Existing(TimelineDocument doc, string modDirectory, string sourceModel)
    {
        if (doc.Events.IsDefault)
            return null;
        var model = sourceModel.Replace('\\', '/').ToLowerInvariant();
        foreach (var ev in doc.Events)
            if (ev.Source is { Slot: { } slot } source && source.SourceModel == model &&
                string.Equals(source.ModDirectory, modDirectory, StringComparison.OrdinalIgnoreCase))
                return slot;
        return null;
    }

    /// <summary>
    /// The sets whose slot a prop in <paramref name="doc"/> from another mod or model rides, and those a summon without a
    /// source sits on (one a save wrote, whose item isn't known): one bending item per set, so a pick of this one skips them.
    /// </summary>
    internal static IReadOnlySet<ushort> Held(TimelineDocument doc, string modDirectory, string sourceModel)
    {
        var held = new HashSet<ushort>();
        if (doc.Events.IsDefault)
            return held;
        var model = sourceModel.Replace('\\', '/').ToLowerInvariant();
        foreach (var ev in doc.Events)
        {
            if (ev.Source is { Slot: { } slot } source)
            {
                if (source.SourceModel != model || !string.Equals(source.ModDirectory, modDirectory, StringComparison.OrdinalIgnoreCase))
                    held.Add(slot.Set);
            }
            else if (ev.Source is null && SlotOf(ev) is { } saved)
                held.Add(saved.Set);
        }
        return held;
    }
}
