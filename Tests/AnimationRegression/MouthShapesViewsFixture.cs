using System.Collections.Immutable;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The mouth shapes layer's read and panel words: which bones each base keeps from the change it is read from, the status line in each
/// read state, the summary, and when a waiting layer holds a save.
/// </summary>
internal static class MouthShapesViewsFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Bases(check);
        Views(check);
    }

    private static ImmutableArray<float> Turn => [0.05f, 0, 0, 0.99875f, 0, 0, 0, 1, 1, 1];

    private static ImmutableDictionary<string, ImmutableArray<float>> Changes(params string[] bones) =>
        bones.ToImmutableDictionary(bone => bone, _ => Turn, StringComparer.Ordinal);

    /// <summary>Open drops the jaw, Jaw keeps the jaw and lower lip corners, the lip bases keep lips only.</summary>
    private static void Bases(Action<bool, string> check)
    {
        var lip = Changes("j_f_ago", "j_f_dlip_01_l", "j_f_ulip_01_r", "j_f_bero_01", "j_f_miken_01_l", "j_ago");
        var open = MouthBaseParts.Open(lip);
        check(!open.ContainsKey("j_f_ago") && open.ContainsKey("j_f_dlip_01_l") && open.ContainsKey("j_f_ulip_01_r") && open.ContainsKey("j_f_bero_01") &&
              !open.ContainsKey("j_f_miken_01_l") && !open.ContainsKey("j_ago"),
            "mouth shapes: Open keeps the lip's mouth bones without the jaw, and nothing above the mouth");
        var scared = Changes("j_f_ago", "j_f_dslip_l", "j_f_dslip_r", "j_f_uslip_l", "j_f_bero_03", "j_f_miken_01_l");
        var jaw = MouthBaseParts.Jaw(scared);
        check(jaw.Count == 3 && jaw.ContainsKey("j_f_ago") && jaw.ContainsKey("j_f_dslip_l") && jaw.ContainsKey("j_f_dslip_r"),
            "mouth shapes: Jaw keeps only the jaw and the lower lip corners from Scared");
        var lips = MouthBaseParts.Lips(Changes("j_f_ago", "j_f_ulip_01_l", "j_f_dslip_l", "j_f_bero_01", "j_f_miken_01_l"));
        check(lips.Count == 2 && lips.ContainsKey("j_f_ulip_01_l") && lips.ContainsKey("j_f_dslip_l"),
            "mouth shapes: Round, Wide and Press keep lip bones only");
        check(new MouthShapesRead(MouthBases.Empty, default).Missing.IsEmpty, "mouth shapes: a read without missing expressions names none");
    }

    /// <summary>The status line, summary, labels and the save hold.</summary>
    private static void Views(Action<bool, string> check)
    {
        var filled = new MouthBases(Changes("j_f_dlip_01_l"), Changes("j_f_ago"), ImmutableDictionary<string, ImmutableArray<float>>.Empty,
            ImmutableDictionary<string, ImmutableArray<float>>.Empty, ImmutableDictionary<string, ImmutableArray<float>>.Empty);
        var waiting = MotionMouths.Default;
        var empty = MotionMouths.Default with { Bases = filled };
        var keyed = empty with
        {
            Keys = [new(10, MouthShape.A, 1), new(20, MouthShape.Ee, 1), new(30, MouthShape.O, 1), new(40, MouthShape.Oo, 1), new(50, MouthShape.M, 1),
                new(60, MouthShape.Rest, 1), new(70, MouthShape.E, 1)],
        };
        var landed = new MouthShapesRead(filled, []);
        var none = new MouthShapesRead(MouthBases.Empty, []);
        check(MouthShapesViews.Status(ExpressionReadState.Reading, waiting, null) == "Reading your face's mouth shapes." &&
              MouthShapesViews.Status(ExpressionReadState.Read, waiting, landed) == "Reading your face's mouth shapes." &&
              MouthShapesViews.Status(ExpressionReadState.Missing, waiting, null) == "Couldn't read your face's mouth shapes." &&
              MouthShapesViews.Status(ExpressionReadState.Read, waiting, none) == "Couldn't read your face's mouth shapes." &&
              MouthShapesViews.Status(ExpressionReadState.Failed, waiting, null) == "Couldn't read your face's mouth shapes.",
            "mouth shapes: a layer waiting for its bases says the read runs or landed, else (failed, never started, no bases) that they couldn't be read");
        check(MouthShapesViews.Status(ExpressionReadState.Read, empty, null) == "Double-click the layer bar to add a shape." &&
              MouthShapesViews.Status(ExpressionReadState.Failed, keyed, null) == "7 shapes." &&
              MouthShapesViews.Status(ExpressionReadState.Read, keyed with { Keys = [new(5, MouthShape.A, 1)] }, null) == "1 shape.",
            "mouth shapes: a layer with its bases says how to add a shape, or how many it has, whatever the read does");
        var missing = new MouthShapesRead(filled, ["Pucker Up", "Annoyed"]);
        check(MouthShapesViews.Status(ExpressionReadState.Read, keyed, missing) == "7 shapes. Couldn't read Pucker Up, Annoyed on this face.",
            "mouth shapes: the status names the expressions the face couldn't read");
        check(MouthShapesViews.Summary(null) == "No shapes" && MouthShapesViews.Summary(empty) == "No shapes" &&
              MouthShapesViews.Summary(keyed with { Keys = [new(5, MouthShape.Rest, 1)] }) == "1 shape: Rest" &&
              MouthShapesViews.Summary(keyed) == "7 shapes: A, Ee, O, Oo, M and 2 more",
            "mouth shapes: the summary names up to five shapes and counts the rest");
        check(MouthShapesViews.Chip(MouthShape.Rest) == "-" && MouthShapesViews.Chip(MouthShape.Ee) == "Ee" && MouthShapesViews.Label(MouthShape.Rest) == "Rest",
            "mouth shapes: a Rest chip is a dash, the others their letters");
        check(MouthShapesViews.Holds(waiting, ExpressionReadState.Reading, null) && MouthShapesViews.Holds(waiting, ExpressionReadState.Read, landed) &&
              !MouthShapesViews.Holds(waiting, ExpressionReadState.Missing, null) && !MouthShapesViews.Holds(waiting, ExpressionReadState.Failed, null) &&
              !MouthShapesViews.Holds(waiting, ExpressionReadState.Read, none) && !MouthShapesViews.Holds(waiting, ExpressionReadState.Read, null) &&
              !MouthShapesViews.Holds(keyed, ExpressionReadState.Reading, null) && !MouthShapesViews.Holds(keyed, ExpressionReadState.Read, landed),
            "mouth shapes: a waiting layer holds a save while its read runs or a landed read still fills it, not when it failed, never started or found no bases, and a filled one never does");
        check(!MouthShapesViews.StillHint.Contains("...", StringComparison.Ordinal) && !MouthShapesViews.StillHint.Contains('…'),
            "mouth shapes: the still face hint has no ellipsis");
    }
}
