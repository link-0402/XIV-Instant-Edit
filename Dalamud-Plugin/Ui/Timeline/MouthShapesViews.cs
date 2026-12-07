using System.Globalization;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Ui.Timeline;

/// <summary>What a mouth shapes layer's panel and row say, and whether it holds a save, kept free of ImGui.</summary>
internal static class MouthShapesViews
{
    /// <summary>The most shapes a summary names before it counts the rest.</summary>
    private const int Named = 5;

    /// <summary>The hint on a still face, which plays one shape, so keys over time can't play.</summary>
    public const string StillHint = "A still face holds one shape. Tick Moves under Length to animate speech over time.";

    /// <summary>The name a shape's button and chip show.</summary>
    public static string Label(MouthShape shape) => shape == MouthShape.Rest ? "Rest" : shape.ToString();

    /// <summary>The chip on the layer bar: the shape's letters, a dash for Rest.</summary>
    public static string Chip(MouthShape shape) => shape == MouthShape.Rest ? "-" : shape.ToString();

    /// <summary>A key's tooltip line, such as "O at frame 30, 150 %".</summary>
    public static string KeyText(MouthKey key) =>
        $"{Label(key.Shape)} at frame {key.Frame.ToString(CultureInfo.InvariantCulture)}, " +
        $"{Math.Round(key.Amount * 100, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)}%";

    /// <summary>The layer's summary, such as "3 shapes: A, Ee, M"; "No shapes" for none.</summary>
    public static string Summary(MotionMouth? mouth)
    {
        if (mouth is not { Keys.Length: > 0 } keyed)
            return "No shapes";
        var keys = keyed.Keys;
        var names = string.Join(", ", keys.Take(Named).Select(key => Label(key.Shape)));
        var more = keys.Length > Named ? $" and {keys.Length - Named} more" : "";
        return keys.Length == 1 ? $"1 shape: {names}" : $"{keys.Length} shapes: {names}{more}";
    }

    /// <summary>
    /// The status line under the layer's rows. A layer waiting for its bases says the read runs (or has landed and fills next), else that
    /// they couldn't be read; one with its bases says how many shapes it has (or how to add one), and names the expressions
    /// <paramref name="read"/> couldn't read on this face.
    /// </summary>
    public static string Status(ExpressionReadState state, MotionMouth mouth, MouthShapesRead? read)
    {
        if (MotionMouths.Waiting(mouth))
            return Filling(mouth, state, read) ? "Reading your face's mouth shapes." : "Couldn't read your face's mouth shapes.";
        var line = mouth.Keys.IsEmpty ? "Double-click the layer bar to add a shape." : mouth.Keys.Length == 1 ? "1 shape." : $"{mouth.Keys.Length} shapes.";
        return state == ExpressionReadState.Read && read is { Missing.IsEmpty: false } some
            ? $"{line} Couldn't read {string.Join(", ", some.Missing)} on this face."
            : line;
    }

    /// <summary>
    /// Whether <paramref name="mouth"/> holds a save: it waits for bases while the read runs, or while a read that landed
    /// (<paramref name="read"/>) still has to fill it. A read that failed (a face skeleton that can't be matched), never started (no face
    /// folder) or found no bases doesn't hold it, so the layer saves without bases and plays nothing, as a pasted mix does.
    /// </summary>
    public static bool Holds(MotionMouth mouth, ExpressionReadState state, MouthShapesRead? read) =>
        MotionMouths.Waiting(mouth) && Filling(mouth, state, read);

    // Whether a waiting mouth will still get its bases: the read runs, or it landed with bases the next fill hands over.
    private static bool Filling(MotionMouth mouth, ExpressionReadState state, MouthShapesRead? read) =>
        state == ExpressionReadState.Reading ||
        state == ExpressionReadState.Read && read != null && !ReferenceEquals(MotionMouths.Fill(mouth, read.Bases), mouth);
}
