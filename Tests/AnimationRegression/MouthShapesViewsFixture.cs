using System.Collections.Immutable;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The mouth shapes layer's read: which bones each base keeps from the change it is read from, and when a waiting layer holds a save.
/// </summary>
internal static class MouthShapesViewsFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Bases(check);
        Holds(check);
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
    }

    private static void Holds(Action<bool, string> check)
    {
        var filled = new MouthBases(Changes("j_f_dlip_01_l"), Changes("j_f_ago"), ImmutableDictionary<string, ImmutableArray<float>>.Empty,
            ImmutableDictionary<string, ImmutableArray<float>>.Empty, ImmutableDictionary<string, ImmutableArray<float>>.Empty);
        var waiting = MotionMouths.Default;
        var keyed = MotionMouths.Default with { Bases = filled, Keys = [new(10, MouthShape.A, 1)] };
        var landed = new MouthShapesRead(filled, []);
        var none = new MouthShapesRead(MouthBases.Empty, []);
        check(MouthShapesViews.Holds(waiting, ExpressionReadState.Reading, null) && MouthShapesViews.Holds(waiting, ExpressionReadState.Read, landed) &&
              !MouthShapesViews.Holds(waiting, ExpressionReadState.Missing, null) && !MouthShapesViews.Holds(waiting, ExpressionReadState.Failed, null) &&
              !MouthShapesViews.Holds(waiting, ExpressionReadState.Read, none) && !MouthShapesViews.Holds(waiting, ExpressionReadState.Read, null) &&
              !MouthShapesViews.Holds(keyed, ExpressionReadState.Reading, null) && !MouthShapesViews.Holds(keyed, ExpressionReadState.Read, landed),
            "mouth shapes: a waiting layer holds a save while its read runs or a landed read still fills it, not when it failed, never started or found no bases, and a filled one never does");
    }
}
