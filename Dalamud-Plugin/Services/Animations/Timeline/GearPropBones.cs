using System.Collections.Immutable;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>One bone of a prop slot's superset skeleton. Parent is an index into the superset; TopLevel marks an item bone hung on n_root.</summary>
internal sealed record GearPropBone(string Name, short Parent, bool TopLevel);

/// <summary>
/// The bone layout of a game prop slot's skeleton once a bending item's bones are appended: the slot's bones unchanged,
/// then the item bones with every parent before its child. Pure, so it runs without Dalamud.
/// </summary>
internal static class GearPropBones
{
    public static ImmutableArray<GearPropBone> Layout(IReadOnlyList<(string Name, short Parent)> slotBones, IReadOnlyList<string> itemBones, Func<string, string?> actorParent)
    {
        var result = ImmutableArray.CreateBuilder<GearPropBone>(slotBones.Count + itemBones.Count);
        foreach (var (name, parent) in slotBones) result.Add(new GearPropBone(name, parent, false));

        var items = new HashSet<string>(itemBones.Where(b => b != "n_root"), StringComparer.Ordinal);
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);

        void Place(string bone)
        {
            if (index.ContainsKey(bone) || !visiting.Add(bone)) return;
            var parent = actorParent(bone);
            short parentIndex = 0;
            var top = true;
            if (parent != null && items.Contains(parent))
            {
                Place(parent);
                if (index.TryGetValue(parent, out var p)) { parentIndex = (short)p; top = false; }
            }
            index[bone] = result.Count;
            result.Add(new GearPropBone(bone, parentIndex, top));
        }

        foreach (var bone in itemBones)
            if (items.Contains(bone)) Place(bone);
        return result.ToImmutable();
    }
}
