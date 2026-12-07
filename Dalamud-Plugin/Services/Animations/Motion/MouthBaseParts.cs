using System.Collections.Immutable;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// A face's mouth shapes layer bases, read once for it: the five bases, and the names of the expressions it couldn't read (their bases
/// are empty).
/// </summary>
internal sealed record MouthShapesRead(MouthBases Bases, ImmutableArray<string> Missing)
{
    public ImmutableArray<string> Missing { get; init; } = Missing.IsDefault ? [] : Missing;
}

/// <summary>
/// The bones each mouth shapes base keeps from the change it comes from (see <see cref="MouthBases"/>). Dalamud-free.
/// </summary>
internal static class MouthBaseParts
{
    /// <summary>The jaw bone Open leaves to Jaw.</summary>
    public const string JawBone = "j_f_ago";

    /// <summary>
    /// The bones Jaw keeps from Scared: the jaw and the lower lip corners. The corners hang from the face, not the jaw, so the jaw alone
    /// leaves them shut (measured 2026-11-28).
    /// </summary>
    public static readonly ImmutableArray<string> JawBones = [JawBone, "j_f_dslip_l", "j_f_dslip_r"];

    /// <summary>Open from the face's lip at its widest: its mouth bones (<see cref="LipSyncClip.IsMouth"/>) without the jaw.</summary>
    public static ImmutableDictionary<string, ImmutableArray<float>> Open(ImmutableDictionary<string, ImmutableArray<float>> lipAtWidest) =>
        lipAtWidest.Where(pair => LipSyncClip.IsMouth(pair.Key) && pair.Key != JawBone).ToImmutableDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Open and Jaw from the face's lip at its widest and Scared's change (empty when it can't be read). When Scared doesn't turn the jaw,
    /// Jaw is the lip's own jaw and lower lip corners instead, and Open leaves the corners to it so they don't play twice.
    /// </summary>
    public static (ImmutableDictionary<string, ImmutableArray<float>> Open, ImmutableDictionary<string, ImmutableArray<float>> Jaw) OpenAndJaw(
        ImmutableDictionary<string, ImmutableArray<float>> lipAtWidest, ImmutableDictionary<string, ImmutableArray<float>> scared)
    {
        var jaw = Jaw(scared);
        if (jaw.ContainsKey(JawBone))
            return (Open(lipAtWidest), jaw);
        return (Open(lipAtWidest).RemoveRange(JawBones), Jaw(lipAtWidest));
    }

    /// <summary>Jaw from Scared's change: only <see cref="JawBones"/>.</summary>
    public static ImmutableDictionary<string, ImmutableArray<float>> Jaw(ImmutableDictionary<string, ImmutableArray<float>> scared) =>
        scared.Where(pair => JawBones.Contains(pair.Key)).ToImmutableDictionary(StringComparer.Ordinal);

    /// <summary>Round, Wide and Press from an expression's change: its lip bones (<see cref="LipSyncClip.LipsOnly"/>).</summary>
    public static ImmutableDictionary<string, ImmutableArray<float>> Lips(ImmutableDictionary<string, ImmutableArray<float>> changes) =>
        LipSyncClip.LipsOnly(changes);
}
