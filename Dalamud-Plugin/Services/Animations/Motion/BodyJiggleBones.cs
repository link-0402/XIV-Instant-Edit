using System.Collections.Immutable;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>A soft part of the body that jiggles. Saved as numbers, so new areas only ever go at the end.</summary>
internal enum JiggleArea : byte
{
    Breasts,
    Butt,
    Thighs,
    Belly,
}

/// <summary>A side of a jiggle area: the body's left, its right, or the middle for an area with a bone there.</summary>
internal enum JiggleSide : byte
{
    Left,
    Right,
    Middle,
}

/// <summary>
/// The bones of each soft area, by side. <see cref="SkinBones"/> mark where its skin is: the area's own physics bones, IVCS's and YAS's,
/// whose weights pick the skin out of the drawn body. <see cref="Bones"/> are the ones a layer keys: only those whose turn and move show
/// in game, where the game's own control doesn't zero their track weights (measured 2026-12-08 on an IVCS + YAS skeleton, in a saved file
/// and in Live; vault <c>Animation Editing/Jiggle in Animations.md</c>). Scale never shows on them, so a layer writes no scale.
/// <c>iv_c_mune</c> isn't here: it shows, but carries no skin on the bodies measured. Thighs have no keyed bone until a ruling on which
/// bone carries them. Shared by the impact layer and the jiggle layer. Pure.
/// </summary>
internal static class BodyJiggleBones
{
    /// <summary>Every area, in the order a picker lists them.</summary>
    public static readonly ImmutableArray<JiggleArea> Areas = [JiggleArea.Breasts, JiggleArea.Butt, JiggleArea.Thighs, JiggleArea.Belly];

    /// <summary>The sides <paramref name="area"/> has bones on, left first.</summary>
    public static ImmutableArray<JiggleSide> Sides(JiggleArea area) =>
        area == JiggleArea.Belly ? [JiggleSide.Left, JiggleSide.Right, JiggleSide.Middle] : [JiggleSide.Left, JiggleSide.Right];

    /// <summary>The bones whose weights mark <paramref name="area"/>'s skin on <paramref name="side"/>, IVCS's first, then YAS's; empty for a side it has none on.</summary>
    public static ImmutableArray<string> SkinBones(JiggleArea area, JiggleSide side) => (area, side) switch
    {
        (JiggleArea.Breasts, JiggleSide.Left) => ["j_mune_l"],
        (JiggleArea.Breasts, JiggleSide.Right) => ["j_mune_r"],
        (JiggleArea.Butt, JiggleSide.Left) => ["iv_shiri_l", "ya_shiri_phys_l"],
        (JiggleArea.Butt, JiggleSide.Right) => ["iv_shiri_r", "ya_shiri_phys_r"],
        (JiggleArea.Thighs, JiggleSide.Left) => ["iv_daitai_phys_l", "ya_daitai_phys_l"],
        (JiggleArea.Thighs, JiggleSide.Right) => ["iv_daitai_phys_r", "ya_daitai_phys_r"],
        (JiggleArea.Belly, JiggleSide.Left) => ["ya_fukubu_phys_l"],
        (JiggleArea.Belly, JiggleSide.Right) => ["ya_fukubu_phys_r"],
        (JiggleArea.Belly, JiggleSide.Middle) => ["iv_fukubu_phys", "ya_fukubu_phys"],
        _ => [],
    };

    /// <summary>
    /// The bones a layer keys to jiggle <paramref name="area"/> on <paramref name="side"/>: those that show in game. The YAS bones and both
    /// thigh bones are muted by the game; <c>ya_fukubu_phys_l</c>/<c>_r</c> aren't measured yet.
    /// </summary>
    public static ImmutableArray<string> Bones(JiggleArea area, JiggleSide side) => (area, side) switch
    {
        (JiggleArea.Breasts, JiggleSide.Left) => ["j_mune_l"],
        (JiggleArea.Breasts, JiggleSide.Right) => ["j_mune_r"],
        (JiggleArea.Butt, JiggleSide.Left) => ["iv_shiri_l"],
        (JiggleArea.Butt, JiggleSide.Right) => ["iv_shiri_r"],
        (JiggleArea.Belly, JiggleSide.Middle) => ["iv_fukubu_phys"],
        _ => [],
    };

    /// <summary>Every bone that jiggles <paramref name="area"/>, side by side.</summary>
    public static ImmutableArray<string> Bones(JiggleArea area) => [.. Sides(area).SelectMany(side => Bones(area, side))];

    /// <summary>Whether <paramref name="skeleton"/> has any bone that jiggles <paramref name="area"/>.</summary>
    public static bool Has(SkeletonDescription skeleton, JiggleArea area)
    {
        var index = MotionEvaluator.Index(skeleton);
        return Bones(area).Any(index.ContainsKey);
    }

    /// <summary>
    /// The bones of <paramref name="area"/> on <paramref name="side"/> that <paramref name="skeleton"/> has, by index, ascending, without
    /// one that hangs below another of them: that one turns with it already, so it would turn twice.
    /// </summary>
    public static ImmutableArray<int> Topmost(SkeletonDescription skeleton, Dictionary<string, int> index, JiggleArea area, JiggleSide side)
    {
        var found = Bones(area, side).Where(index.ContainsKey).Select(name => index[name]).ToHashSet();
        bool Carried(int bone)
        {
            for (var b = skeleton.Bones[bone].Parent; b >= 0; b = skeleton.Bones[b].Parent)
                if (found.Contains(b))
                    return true;
            return false;
        }
        return [.. found.Where(bone => !Carried(bone)).Order()];
    }
}
