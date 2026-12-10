using System.Collections.Immutable;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>A face or lip motion a timeline plays from a set, by its motion name and the set's pack.</summary>
internal sealed record MixedFace(string Motion, string Set);

/// <summary>
/// What a timeline's faces need (<see cref="MixedFaces.Needs"/>). <paramref name="Known"/> is false while the motions
/// the face always has loaded aren't known: then nothing is decided and nothing is listed.
/// </summary>
/// <param name="Mixed">The faces come from more than one set: a TMB loads only one, so they must be copied into one.</param>
/// <param name="Faces">Every face the timeline plays that isn't resident, once per motion and set, in the order first used.</param>
internal sealed record MixedFaceNeeds(bool Known, bool Mixed, ImmutableArray<MixedFace> Faces);

/// <summary>
/// Which sets a timeline's faces come from. A TMB names one face set (TMPP), so a timeline whose faces come from
/// several has them copied into one library when it is saved or previewed (<see cref="FaceLibraryMod.AutoLibraryName"/>).
/// </summary>
internal static class MixedFaces
{
    /// <summary>
    /// The non-resident faces on <paramref name="doc"/>'s expression and lip sync lanes, each with its set: the event's
    /// own <see cref="TimelineEvent.Pack"/>, else the timeline's <see cref="TimelineDocument.FacePack"/>. Sets compare in
    /// any case. A face with neither is left out: nothing tells where it plays from.
    /// Without <paramref name="resident"/> (not read yet) nothing is known, so resident faces are never copied.
    /// </summary>
    public static MixedFaceNeeds Needs(TimelineDocument doc, IReadOnlySet<string>? resident)
    {
        if (resident == null)
            return new(false, false, []);
        var faces = ImmutableArray.CreateBuilder<MixedFace>();
        var seen = new HashSet<(string Motion, string Set)>();
        var sets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!doc.Events.IsDefault)
            foreach (var ev in doc.Events)
            {
                // Lips made from a sound are built into the library apart from the faces copied in.
                if (ev.Lane is not (TimelineLane.Expression or TimelineLane.LipSync) || ev.LipsOf != null || ev.Path.Length == 0 || resident.Contains(ev.Path))
                    continue;
                var set = !string.IsNullOrEmpty(ev.Pack) ? ev.Pack : doc.FacePack;
                if (string.IsNullOrEmpty(set) || !seen.Add((ev.Path, set.ToLowerInvariant())))
                    continue;
                faces.Add(new(ev.Path, set));
                sets.Add(set);
            }
        return new(true, sets.Count > 1, faces.ToImmutable());
    }

    /// <summary>The one set every face <paramref name="needs"/> lists comes from; null when there is none or several.</summary>
    public static string? OnlySet(MixedFaceNeeds needs) => !needs.Mixed && needs.Faces.Length > 0 ? needs.Faces[0].Set : null;

    /// <summary>
    /// Whether a save copies <paramref name="needs"/>' faces into one pack: from several sets always; into the saved mod
    /// (<paramref name="intoMod"/>, Expressions to This mod) also from one set that is one of your Instant Edit libraries
    /// (<paramref name="ownLibrary"/>, said of <see cref="OnlySet"/>), so the mod plays them without the library. The game's
    /// own sets and other mods' stay where they are.
    /// </summary>
    public static bool Copies(MixedFaceNeeds needs, bool intoMod, bool ownLibrary) =>
        needs.Mixed || intoMod && ownLibrary && OnlySet(needs) != null;

    /// <summary>
    /// <paramref name="doc"/> after its faces were copied into the library that plays as <paramref name="pack"/>: every face
    /// from a set takes its name there (<paramref name="names"/>, by motion and set), no event keeps a set of its own, and
    /// the timeline loads the library.
    /// </summary>
    public static TimelineDocument Into(TimelineDocument doc, string pack, IReadOnlyDictionary<(string Motion, string Set), string> names,
        IReadOnlySet<string> resident)
    {
        var events = doc.Events.IsDefault ? [] : doc.Events.Select(ev =>
        {
            if (ev.Lane is not (TimelineLane.Expression or TimelineLane.LipSync) || ev.LipsOf != null || ev.Path.Length == 0 || resident.Contains(ev.Path))
                return ev.Pack == null ? ev : ev with { Pack = null };
            var set = !string.IsNullOrEmpty(ev.Pack) ? ev.Pack : doc.FacePack;
            var name = set != null && names.TryGetValue((ev.Path, set.ToLowerInvariant()), out var renamed) ? renamed : ev.Path;
            return ev with { Path = name, Pack = null };
        }).ToImmutableArray();
        return doc with { Events = events, FacePack = pack };
    }
}
