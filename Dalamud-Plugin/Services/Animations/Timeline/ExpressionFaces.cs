using System.Collections.Immutable;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>What an expression mix reads: the face each expression's timeline plays, and which expressions stand on their own.</summary>
internal static class ExpressionFaces
{
    /// <summary>
    /// The face an expression's timeline plays: its earliest C010 or C009 event whose Path starts with "cfxf_" (mods play
    /// faces from C009 too), and that event's Pack, else <see cref="TimelineDocument.FacePack"/>. Null when it has none.
    /// </summary>
    public static (string Motion, string? Pack)? Pick(TimelineDocument document)
    {
        var face = document.Events
            .Where(e => e.Magic is "C010" or "C009" && e.Path.StartsWith("cfxf_", StringComparison.Ordinal))
            .OrderBy(e => e.Start)
            .FirstOrDefault();
        return face == null ? null : (face.Path, face.Pack ?? document.FacePack);
    }

    /// <summary>The standalone expressions: group Expressions and played on the face, one per key, sorted by name.</summary>
    public static ImmutableArray<(string Key, string Name)> Standalone(IEnumerable<AnimationLibraryItem> items) =>
    [
        .. items.Where(item => item is { Group: AnimationLibraryGroup.Expressions, Face: true })
            .DistinctBy(item => item.Key, StringComparer.Ordinal)
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => (item.Key, item.Name)),
    ];
}
