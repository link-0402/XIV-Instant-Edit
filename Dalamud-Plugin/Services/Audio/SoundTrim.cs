using System.Collections.Immutable;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Audio;

/// <summary>
/// A sound's cut and fade (<see cref="TimelineSoundEdit.PlayFrom"/>, PlayTo and FadeOut): one cut for every
/// alternative, the lengths it leaves, and whether a sound can take it. The audio is cut in
/// <see cref="ScdGain.Apply(ScdModel, int, float, TimelineSoundEdit?)"/>. Dalamud-free.
/// </summary>
internal static class SoundTrim
{
    /// <summary>The shortest a cut leaves the sound, in seconds; a start cut stops this far before the shortest alternative ends.</summary>
    public const double MinSeconds = 0.1;

    public static bool IsSet(TimelineSoundEdit? edit) => edit is { PlayFrom: not null } or { PlayTo: not null } or { FadeOut: not null };

    /// <summary><paramref name="edit"/> without its cut and fade.</summary>
    public static TimelineSoundEdit? Without(TimelineSoundEdit? edit) => edit is null ? null : edit with { PlayFrom = null, PlayTo = null, FadeOut = null };

    /// <summary>How long an alternative of <paramref name="full"/> seconds plays after the cut; the fade doesn't change it.</summary>
    public static double Seconds(double full, TimelineSoundEdit? edit) =>
        Math.Max(0, Math.Min(full, edit?.PlayTo ?? full) - Math.Min(edit?.PlayFrom ?? 0, full));

    /// <summary><see cref="Seconds(double, TimelineSoundEdit?)"/> for each alternative.</summary>
    public static ImmutableArray<double> Seconds(ImmutableArray<double> full, TimelineSoundEdit? edit) =>
        full.IsDefault ? [] : [.. full.Select(f => Seconds(f, edit))];

    /// <summary>
    /// <paramref name="edit"/> with its cut inside the alternatives of <paramref name="full"/> seconds: the start at most
    /// <see cref="MinSeconds"/> before the shortest ends, the end at least that after the start and at most the longest,
    /// the fade at most the longest that still plays. A value at its natural edge becomes null. Lengths that aren't known
    /// (none above 0) leave the edit as it is.
    /// </summary>
    public static TimelineSoundEdit Clamp(TimelineSoundEdit edit, IReadOnlyList<double> full)
    {
        var known = full.Where(f => f > 0).ToArray();
        if (known.Length == 0)
            return edit;
        var (shortest, longest) = (known.Min(), known.Max());
        var from = Math.Min(Math.Max(edit.PlayFrom ?? 0, 0), Math.Max(0, shortest - MinSeconds));
        var to = Math.Min(Math.Max(edit.PlayTo ?? longest, from + MinSeconds), longest);
        float? playFrom = (float)from <= 0 ? null : (float)from;
        float? playTo = (float)to >= (float)longest ? null : (float)to;
        var cut = edit with { PlayFrom = playFrom, PlayTo = playTo, FadeOut = null };
        var played = known.Max(f => Seconds(f, cut));
        var fade = Math.Min(Math.Max(edit.FadeOut ?? 0, 0), played);
        return cut with { FadeOut = (float)fade <= 0 ? null : (float)fade };
    }

    /// <summary>
    /// Null when sound <paramref name="sound"/> of <paramref name="original"/> can be cut; else why not, for the UI.
    /// It needs what <see cref="ScdGain.Problem"/> needs, and no loop points other than a loop over the whole audio
    /// (the cut audio becomes the whole loop): the gain keeps other loop points, a cut can't.
    /// </summary>
    public static string? Problem(ScdModel original, int sound) => ScdGain.Problem(original, sound) switch
    {
        ScdGain.GainBlock.Kind => "This sound can't be cut.",
        ScdGain.GainBlock.Loops => ScdAudioCut.LoopProblem,
        ScdGain.GainBlock.Format => ScdAudioCut.FormatProblem,
        _ => ScdGain.Played(original, original.Sounds[sound]).Any(a => original.Audio[a].LoopEnd > 0 && !ScdGain.WholeLoop(original.Audio[a]))
            ? ScdAudioCut.LoopProblem : null,
    };
}
