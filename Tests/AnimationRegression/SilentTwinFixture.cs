using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;

/// <summary>
/// A clip's silent twin: its PAP with every sound (C063), effect (C012) and async effect (C173) taken out of each
/// embedded timeline, everything else and the Havok left as they were.
/// </summary>
internal static class SilentTwinFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        StripRemovesOnlySoundsAndEffects(check);
        StripNothingIsNull(check);
        StripTwiceStable(check);
    }

    private static readonly (string, short)[] Names = [("cbem_a", 0), ("cbem_b", 1), ("cbem_c", 2)];

    /// <summary>A timeline with a body motion and an async effect on its own track.</summary>
    private static byte[] AsyncEffect() => new TmbFileFixture.Tmb().Head(60, null, 2).Actor(2, 3, 4).Track(3, 5).Track(4, 6)
        .Motion(5, 60).Item("C173", 0x44, 6, 0).I32(12, 1).Text(20, "vfx/test/eff/async.avfx").Bind(24, 1, 0, -1).I32(28, 3).I32(32, 2)
        .Build();

    /// <summary>A timeline with only a body motion and a face.</summary>
    private static byte[] Quiet() => new TmbFileFixture.Tmb().Head(30, null, 2).Actor(2, 3, 4).Track(3, 5).Track(4, 6)
        .Motion(5, 30).Face(6, 0, 30, 1, 30, "cfxf_test").Build();

    private static byte[] Pap(params byte[][] timelines) => TmbFileFixture.BuildPap(Names[..timelines.Length], timelines, false, []);

    private static string[] Others(byte[] tmb) =>
        [.. TmbFile.Parse(tmb).Entries.Select(e => e.Magic).Where(m => !SilentTwin.Magics.Contains(m)).Order(StringComparer.Ordinal)];

    private static void StripRemovesOnlySoundsAndEffects(Action<bool, string> check)
    {
        var bytes = Pap(TmbFileFixture.Sample(), AsyncEffect(), Quiet());
        var original = new AnimationPap(bytes);
        var stripped = SilentTwin.Strip(bytes);
        check(SilentTwin.Has(bytes) && stripped != null, "a clip with sounds or effects has a silent twin");
        if (stripped == null) return;
        var twin = new AnimationPap(stripped);
        check(twin.Entries.SequenceEqual(original.Entries) &&
              Enumerable.Range(0, twin.Entries.Length).All(i =>
                  TmbFile.Parse(twin.TimelineBytes(i)).Entries.All(e => !SilentTwin.Magics.Contains(e.Magic))),
            "the silent twin's timelines hold no sound or effect");
        check(Enumerable.Range(0, twin.Entries.Length).All(i =>
                  Others(twin.TimelineBytes(i)).SequenceEqual(Others(original.TimelineBytes(i)))),
            "the silent twin keeps every other entry of each timeline");
        check(twin.Havok.SequenceEqual(original.Havok), "the silent twin keeps the clip's Havok as it was");
        check(twin.TimelineBytes(2).SequenceEqual(original.TimelineBytes(2)),
            "a timeline without sounds or effects stays byte for byte");
        check(twin.HavokOffset == original.HavokOffset && stripped.AsSpan(0, original.HavokOffset).SequenceEqual(bytes.AsSpan(0, original.HavokOffset)),
            "the PAP's header and entries stay byte for byte");
    }

    private static void StripNothingIsNull(Action<bool, string> check)
    {
        var bytes = Pap(Quiet());
        check(!SilentTwin.Has(bytes) && SilentTwin.Strip(bytes) == null, "a clip without sounds or effects has no silent twin");
    }

    private static void StripTwiceStable(Action<bool, string> check)
    {
        var stripped = SilentTwin.Strip(Pap(TmbFileFixture.Sample(), AsyncEffect()));
        check(stripped != null && !SilentTwin.Has(stripped) && SilentTwin.Strip(stripped) == null,
            "a silent twin has nothing left to strip");
    }
}
