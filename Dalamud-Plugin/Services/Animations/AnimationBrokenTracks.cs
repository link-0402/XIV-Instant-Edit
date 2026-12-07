using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;

namespace InstantEdit.Services.Animations;

/// <summary>
/// Bones a clip stores no usable motion for. A mod's track can hold an all-zero transform, which samples as a NaN
/// rotation and a zero scale on every frame; the game plays past it. Such a bone is read at the sampling skeleton's
/// rest pose instead, so a save writes a clean track. A bone broken on only some frames is damage, and
/// <see cref="Check"/> fails the read as before. No Dalamud dependencies.
/// </summary>
internal sealed class AnimationBrokenTracks(int bones)
{
    private readonly int[] broken = new int[bones];
    private int frames;

    /// <summary>Puts <paramref name="reference"/>'s transform in place of each invalid one in one frame of <paramref name="sampled"/>.</summary>
    public void Fill(Span<hkQsTransformf> sampled, ReadOnlySpan<hkQsTransformf> reference)
    {
        if (sampled.Length != broken.Length || reference.Length != broken.Length)
            throw new InvalidDataException("The samples don't match the skeleton.");
        for (var b = 0; b < sampled.Length; b++)
            if (!AnimationNative.Valid(sampled[b]))
            {
                sampled[b] = reference[b];
                broken[b]++;
            }
        frames++;
    }

    /// <summary>The bones broken on every frame so far.</summary>
    public IEnumerable<int> Bones => Enumerable.Range(0, broken.Length).Where(b => frames > 0 && broken[b] == frames);

    /// <summary>Fails the read when a bone was broken on some frames but not all.</summary>
    public void Check()
    {
        if (broken.Any(count => count > 0 && count < frames))
            throw new InvalidDataException(AnimationNative.InvalidTransforms);
    }
}
