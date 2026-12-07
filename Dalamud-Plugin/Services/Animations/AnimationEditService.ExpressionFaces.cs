using System.Collections.Immutable;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations;

/// <summary>The standalone expressions an expression mix adds together, read for the face being edited.</summary>
internal sealed partial class AnimationEditService
{
    /// <summary>
    /// Reads and decodes every expression in <paramref name="expressions"/> for the face <paramref name="editing"/> edits
    /// (its <see cref="AnimationTimelineSource.MotionTarget"/>), through its collection. One failed expression gives a row
    /// with its Problem; it never fails the whole read.
    /// </summary>
    public async Task<ImmutableArray<ExpressionFace>> ReadExpressionFacesAsync(AnimationTimelineSource editing,
        ImmutableArray<(string Key, string Name)> expressions, TimelineCatalogKey face, Action<string> status, CancellationToken token)
    {
        var owner = editing.MotionTarget.Capture;
        // The faces the folder always has loaded, as the collection gives them; none when they can't be read, and each row
        // then says what it lacks.
        IReadOnlySet<string> resident;
        try { resident = await ResidentMotionsAsync(owner.CollectionId, $"chara/human/{face.RaceCode}/animation/{face.Face}/resident/face.pap", token); }
        catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException)
        {
            log.Debug(e, "Could not read the face's resident expressions for a mix.");
            resident = new HashSet<string>(StringComparer.Ordinal);
        }
        var faces = ImmutableArray.CreateBuilder<ExpressionFace>(expressions.Length);
        foreach (var (key, name) in expressions)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var (_, bytes) = await resources.ReadAsync(owner.CollectionId, $"chara/action/{key}.tmb", token);
                var file = TmbFile.Parse(bytes);
                var document = TimelineConvert.Read(file, TimelineDocument.ExpressionFrames(file.Length));
                if (ExpressionFaces.Pick(document) is not { } picked)
                {
                    faces.Add(new(key, name, null, "This expression has no face animation."));
                    continue;
                }
                var motion = picked.Motion;
                if (TimelineFace.FacePath(face, motion, picked.Pack, resident) is not { } path)
                {
                    faces.Add(new(key, name, null, "This face has no animation file."));
                    continue;
                }
                var source = await LoadFaceAsync(owner, path, motion, token);
                var clip = await DecodeMotionAsync(source, status, token);
                faces.Add(new(key, name, MotionExpressionMixes.Changes(clip), null));
            }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
            {
                log.Debug(e, $"Could not read the expression {key} for a mix.");
                faces.Add(new(key, name, null, e.Message));
            }
        }
        return faces.MoveToImmutable();
    }
}
