using System.Collections.Immutable;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Ui.Timeline;

/// <summary>Where the expression faces' read stands: no read (no service or catalog yet), running, read, or failed.</summary>
internal enum ExpressionReadState : byte
{
    Missing,
    Reading,
    Read,
    Failed,
}

/// <summary>What an expression mix layer's panel shows: its status line, its rows and which rows wait, kept free of ImGui.</summary>
internal static class ExpressionMixViews
{
    /// <summary>The state of <paramref name="read"/>, the session's read of the expression faces (null for none).</summary>
    public static ExpressionReadState State(Task? read) =>
        read == null ? ExpressionReadState.Missing
        : read.IsCompletedSuccessfully ? ExpressionReadState.Read
        : read.IsFaulted || read.IsCanceled ? ExpressionReadState.Failed
        : ExpressionReadState.Reading;

    /// <summary>The status line over the rows; <paramref name="error"/> is the failed read's reason.</summary>
    public static string Status(ExpressionReadState state, string? error, MotionExpressionMix mix) => state switch
    {
        ExpressionReadState.Failed => "Couldn't read the expressions. " + error,
        ExpressionReadState.Read => mix.Expressions.IsEmpty ? "Move a slider to add an expression." : $"{mix.Expressions.Length} mixed: {MotionExpressionMixes.Summary(mix)}",
        _ => "Reading the expressions",
    };

    /// <summary>
    /// Adds <paramref name="mix"/>'s used expressions to <paramref name="kept"/>, the rows the panel keeps for the layer shown,
    /// each with its saved changes (a kept row already there takes the current ones), so a saved expression keeps its slider when the
    /// read doesn't return it or can't read it, and a drag down to 0 and back up brings it back.
    /// </summary>
    public static void Keep(List<ExpressionFace> kept, MotionExpressionMix mix)
    {
        foreach (var used in mix.Expressions)
        {
            var at = kept.FindIndex(face => face.Key == used.Key);
            if (at < 0)
                kept.Add(new ExpressionFace(used.Key, used.Name, used.Changes, null));
            else if (!ReferenceEquals(kept[at].Changes, used.Changes))
                kept[at] = kept[at] with { Changes = used.Changes };
        }
    }

    /// <summary>
    /// The rows, in order: the read's (a row it can't read takes a kept row's saved changes), then the kept rows the read doesn't
    /// return; those whose name holds <paramref name="filter"/>, ignoring case.
    /// </summary>
    public static IEnumerable<ExpressionFace> Rows(ImmutableArray<ExpressionFace> read, IReadOnlyList<ExpressionFace> kept, string filter)
    {
        ImmutableArray<ExpressionFace> rows = read.IsDefault ? [] : read;
        foreach (var face in rows)
        {
            var saved = face.Changes == null ? kept.FirstOrDefault(other => other.Key == face.Key) : null;
            var row = saved != null ? face with { Changes = saved.Changes } : face;
            if (Shown(row, filter))
                yield return row;
        }
        foreach (var face in kept)
            if (!rows.Any(other => other.Key == face.Key) && Shown(face, filter))
                yield return face;
    }

    private static bool Shown(ExpressionFace face, string filter) => filter.Length == 0 || face.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="face"/>'s row is greyed: while the read hasn't landed, or when it can't be read and the layer doesn't
    /// use it (neither now nor earlier while shown, in <paramref name="kept"/>, so a drag down to 0 doesn't grey it mid-drag).
    /// </summary>
    public static bool Disabled(ExpressionFace face, ExpressionReadState state, MotionExpressionMix mix, IReadOnlyList<ExpressionFace> kept) =>
        state is ExpressionReadState.Missing or ExpressionReadState.Reading ||
        face.Problem != null && !mix.Expressions.Any(used => used.Key == face.Key) && !kept.Any(other => other.Key == face.Key);
}
