using System.Collections.Immutable;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations;

/// <summary>The bases a mouth shapes layer plays, read for the face being edited.</summary>
internal sealed partial class AnimationEditService
{
    // The expressions the Jaw, Round, Wide and Press bases come from, in that order.
    private static readonly ImmutableArray<(string Key, string Name)> MouthShapeExpressions =
        [("facial/pose/fear", "Scared"), ("facial/pose/kiss", "Pucker Up"), ("facial/pose/grin", "Big Grin"), ("facial/pose/spewing", "Annoyed")];

    /// <summary>
    /// The mouth shapes bases of the face <paramref name="editing"/> edits, for <paramref name="face"/>, through its collection: Open from the
    /// face's own nor1 lip at its widest, Jaw, Round, Wide and Press from Scared, Pucker Up, Big Grin and Annoyed
    /// (<see cref="MouthBaseParts"/>). An expression that can't be read leaves its base empty and its name in Missing; when Scared can't, or
    /// doesn't turn the jaw, Jaw comes from the lip's own jaw at its widest instead (<see cref="MouthBaseParts.OpenAndJaw"/>), so the mouth still opens.
    /// </summary>
    /// <exception cref="IOException">The face has no lip to start from, or its skeleton could not be matched.</exception>
    public async Task<MouthShapesRead> MouthShapesAsync(AnimationTimelineSource editing, TimelineCatalogKey face, CancellationToken token)
    {
        native.EnsureAvailable();
        var template = await LipTemplateAsync(editing.MotionTarget.Capture, $"chara/human/{face.RaceCode}/animation/{face.Face}/resident/face.pap", token);
        return await MouthBasesAsync(template.Source, template.Clip, face, token);
    }

    /// <summary>
    /// The mouth shapes bases of <paramref name="face"/> from its nor1 lip (<paramref name="template"/>, decoded as <paramref name="templateClip"/>)
    /// and its expressions through the collection, for the Mouth shapes layer and lips made from a sound alike (<see cref="MouthShapesAsync"/>).
    /// </summary>
    private async Task<MouthShapesRead> MouthBasesAsync(AnimationTimelineSource template, MotionClip templateClip, TimelineCatalogKey face, CancellationToken token)
    {
        var widest = MotionExpressionMixes.Changes(templateClip, LipSyncClip.PeakSample(templateClip));
        var read = await ReadExpressionFacesAsync(template, MouthShapeExpressions, face, _ => { }, token);
        var missing = ImmutableArray.CreateBuilder<string>();
        ImmutableDictionary<string, ImmutableArray<float>> Part(int i, Func<ImmutableDictionary<string, ImmutableArray<float>>, ImmutableDictionary<string, ImmutableArray<float>>> keep)
        {
            if (read.Length > i && read[i].Changes is { } changes)
                return keep(changes);
            missing.Add(MouthShapeExpressions[i].Name);
            return ImmutableDictionary<string, ImmutableArray<float>>.Empty;
        }
        var (open, jaw) = MouthBaseParts.OpenAndJaw(widest, Part(0, changes => changes));
        var bases = new MouthBases(open, jaw, Part(1, MouthBaseParts.Lips), Part(2, MouthBaseParts.Lips), Part(3, MouthBaseParts.Lips));
        return new MouthShapesRead(bases, missing.ToImmutable());
    }
}
