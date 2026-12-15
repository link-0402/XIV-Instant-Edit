using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations;

/// <summary>
/// The emotes the game plays from another file without a target: /dote alone plays emote_sp/sp04_no_target, not sp04 (Emote rows 146 and 147;
/// read in game 2026-12-14). Only five keys end in <see cref="Suffix"/>, each beside its with-target key, and the two files hold the same motion
/// with their own timelines. A save of one also writes the other (its pair) with the saved motion, keeping the pair's own timeline. No Dalamud dependencies.
/// </summary>
internal static class NoTargetPairs
{
    /// <summary>What the game's no-target timeline keys end with.</summary>
    public const string Suffix = "_no_target";

    private const string Folder = "/bt_common/";

    /// <summary>The timeline key a body clip's file plays (emote_sp/sp04 for .../bt_common/emote_sp/sp04.pap); null outside <c>bt_common</c>.</summary>
    public static string? Key(string gamePath) =>
        RaceCopies.InCommonFolder(gamePath) && gamePath.IndexOf(Folder, StringComparison.Ordinal) is var at and >= 0
            ? gamePath[(at + Folder.Length)..^".pap".Length] : null;

    /// <summary>The other key of a pair: X_no_target for X, X for X_no_target.</summary>
    public static string PairKey(string key) => key.EndsWith(Suffix, StringComparison.Ordinal) ? key[..^Suffix.Length] : key + Suffix;

    /// <summary>
    /// The file the game plays for the other half of <paramref name="gamePath"/>'s pair: only when the game has both timeline keys
    /// (<paramref name="hasKey"/>), never a guess from the name. For an actor of race <paramref name="actor"/> (such as "c0801") the file the load
    /// table gives that race for the pair's key (<paramref name="resolve"/>), which may be another race's than the edited file's; without either
    /// the file beside <paramref name="gamePath"/>. Null for every other file, and when the table gives a file of another key.
    /// </summary>
    public static string? PairPath(string gamePath, Func<string, bool> hasKey, string? actor = null, Func<string, string>? resolve = null)
    {
        if (Key(gamePath) is not { Length: > 0 } key || PairKey(key) is not { Length: > 0 } pair || pair.EndsWith('/') || !hasKey(key) || !hasKey(pair))
            return null;
        var beside = gamePath[..^(key.Length + ".pap".Length)] + pair + ".pap";
        if (RaceFit.Code(actor) is not { } race || resolve == null)
            return beside;
        var played = resolve($"chara/human/c{race:D4}/{beside.Split('/', 4)[3]}");
        return Key(played) == pair ? played : null;
    }

    /// <summary>Whether <paramref name="saved"/>, the edited file as saved, holds another motion than <paramref name="original"/>, the file as it was.</summary>
    public static bool MotionChanged(byte[] original, byte[] saved) => !new AnimationPap(original).Havok.AsSpan().SequenceEqual(new AnimationPap(saved).Havok);

    /// <summary>
    /// Whether saving <paramref name="document"/> changes when things happen in the motion: a new length, cuts, a stretch or a repeat. The
    /// pair's own timeline is timed for the motion as it was, so it then keeps its own file.
    /// </summary>
    public static bool TimingChanged(TimelineDocument document) =>
        document.LengthChanged || document.Cut || document.Stretched || document.Motion.Any(layer => layer.Enabled && layer.Kind == MotionLayerKind.Repeat);

    /// <summary>
    /// Whether the pair (<paramref name="pair"/>, its file as the save reads it) can take the saved motion: one entry, on the edited clip's binding
    /// <paramref name="binding"/>, a motion as long as the saved one in frames, and an edit that kept the timing.
    /// </summary>
    public static bool Fits(AnimationPap pair, int binding, int? pairFrames, int? savedFrames, bool timingChanged) =>
        !timingChanged && pair.Entries is [{ } only] && only.Binding == binding && pairFrames is { } frames && frames == savedFrames;

    /// <summary>
    /// The pair's file as the save writes it: <paramref name="pairSource"/> with the motion and the header race of <paramref name="saved"/>, the
    /// edited file as saved. Its entries and timeline stay its own.
    /// </summary>
    public static byte[] Build(byte[] pairSource, byte[] saved)
    {
        var motion = new AnimationPap(saved);
        var pair = new AnimationPap(pairSource);
        var result = new AnimationPap(pair.ReplaceHavok(motion.Havok)).WithModel(motion.ModelId, motion.ModelType);
        AnimationEditService.CheckTimelineOutput(pairSource, result, 0, pair.TimelineBytes(0), false, motion.ModelId);
        return result;
    }

    /// <summary>
    /// A pair's name for the save's note: the emote's name for the with-target key, and that name with "(no target)" for the other.
    /// <paramref name="nameOf"/> gives a key's name from the game's sheets, null when it has none.
    /// </summary>
    public static string Name(string key, Func<string, string?> nameOf)
    {
        var noTarget = key.EndsWith(Suffix, StringComparison.Ordinal);
        var withTarget = noTarget ? key[..^Suffix.Length] : key;
        var name = nameOf(withTarget) ?? nameOf(key) ?? AnimationLibrary.TimelineName(withTarget);
        return noTarget ? NoTargetName(name) : name;
    }

    /// <summary>A no-target emote's name: its with-target emote's, "Dote (no target)".</summary>
    public static string NoTargetName(string name) => $"{name} (no target)";

    /// <summary>The save's note when the pair named <paramref name="name"/> isn't written.</summary>
    public static string KeptNote(string name) => $"{name} kept its own: open it to edit it.";
}
