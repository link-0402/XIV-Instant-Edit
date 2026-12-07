using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Studio.Models;

namespace InstantEdit.Services.Animations;

/// <summary>What a motion's body bone lengths say about the race its PAP header names (see <see cref="RaceFit.Judge"/>).</summary>
internal enum RaceFitVerdict { Unknown, Fits, Mismatch, NoFit }

/// <summary>A <see cref="RaceFitVerdict"/> and the races the motion is built for (within <see cref="RaceFit.ExactWithin"/>), lowest code first.</summary>
internal sealed record RaceFitResult(RaceFitVerdict Verdict, ImmutableArray<ushort> Fitting);

/// <summary>
/// The body bone rest lengths of the playable races' vanilla skeletons, by race code (101 for c0101), and the character's
/// race: what a save measures its motion against. No Dalamud dependencies.
/// </summary>
internal sealed record RaceRests(ImmutableDictionary<ushort, ImmutableDictionary<string, float>> Races, ushort? Actor);

/// <summary>
/// Which race a motion is built for, from the lengths of its body bones. The game converts a motion from the race its PAP
/// header names to the character's, so a motion built for one race under another's header is converted twice and the body
/// comes out 11-20 % short (measured in game 2026-11-18). Body bone rest lengths come in 7 race groups, identical within a
/// group; IVCS and IVCS + YAS have the vanilla lengths for these bones. No Dalamud dependencies.
/// </summary>
internal static class RaceFit
{
    /// <summary>
    /// The body bones measured: spine, neck, head, arms and legs. Weapon, skirt, armour, hair, face and ex bones move off
    /// rest in vanilla clips, and j_kosi and j_sebo_a have no rest length.
    /// </summary>
    public static readonly ImmutableArray<string> BodyBones =
    [
        "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_sako_l", "j_sako_r", "j_ude_a_l", "j_ude_a_r", "j_ude_b_l", "j_ude_b_r",
        "j_te_l", "j_te_r", "j_asi_a_l", "j_asi_a_r", "j_asi_b_l", "j_asi_b_r", "j_asi_c_l", "j_asi_c_r", "j_asi_d_l", "j_asi_d_r",
        "j_asi_e_l", "j_asi_e_r",
    ];

    // Measured 2026-11-18 on the vanilla base skeletons: the closest two race groups (c0201, c0801) differ by a median of
    // about 5.6 %, c0101 and c0801 by 21-28 % on the spine and neck. A motion within 2.5 % of its header race fits it; one
    // more than 2.5 % off is built for another race only when that race is within 1 %, which no other group comes near.

    /// <summary>How far off its header race's lengths a motion may be and still fit it (median |ln ratio|).</summary>
    public const double FitsWithin = .025;

    /// <summary>How close to another race's lengths a motion off its header race must be to count as built for it.</summary>
    public const double ExactWithin = .01;

    /// <summary>How long a bone's rest must be to be measured, in metres: shorter ones swing too much in ratio.</summary>
    public const float MinRest = .01f;

    /// <summary>How many bones must be measured for a verdict.</summary>
    public const int MinBones = 6;

    /// <summary>The body bone rest lengths of <paramref name="skeleton"/>, by name.</summary>
    public static ImmutableDictionary<string, float> Rests(SkeletonDescription skeleton)
    {
        var rests = ImmutableDictionary.CreateBuilder<string, float>(StringComparer.Ordinal);
        foreach (var bone in skeleton.Bones)
            if (BodyBones.Contains(bone.Name))
                rests[bone.Name] = bone.Reference.Position.Length();
        return rests.ToImmutable();
    }

    /// <summary>
    /// The body bone lengths of <paramref name="clip"/>, by name: the median over its samples of each tracked body bone's
    /// translation. Untracked bones play at the character's rest whatever the header says, so they say nothing. None for an
    /// additive clip, whose samples sit on whichever skeleton decoded it.
    /// </summary>
    public static ImmutableDictionary<string, float> Lengths(MotionClip clip)
    {
        if (clip.BlendHint != 0)
            return ImmutableDictionary<string, float>.Empty;
        var samples = new RaceFitSamples(clip.Skeleton, clip.SourceTracks);
        for (var s = 0; s < clip.Samples; s++)
            samples.Add(b => clip.Get(s, b).Position);
        return samples.Lengths();
    }

    /// <summary>
    /// How far <paramref name="lengths"/> are from <paramref name="rests"/>: the median of |ln(length / rest)| over the bones both
    /// have whose rest is at least <see cref="MinRest"/>. Null when fewer than <see cref="MinBones"/> are measured.
    /// </summary>
    public static double? Error(IReadOnlyDictionary<string, float> lengths, IReadOnlyDictionary<string, float> rests)
    {
        var errors = new List<double>();
        foreach (var (bone, length) in lengths)
            if (rests.TryGetValue(bone, out var rest) && rest >= MinRest)
                errors.Add(Math.Abs(Math.Log(Math.Max(length, 1e-6f) / rest)));
        return errors.Count < MinBones ? null : Median(errors);
    }

    /// <summary>
    /// What <paramref name="lengths"/> say about <paramref name="header"/>, the race a PAP header names: Fits within
    /// <see cref="FitsWithin"/>; else Mismatch when another race is within <see cref="ExactWithin"/>, NoFit when none is.
    /// Unknown for a header naming no playable race or one without rests, and when too few bones are measured.
    /// </summary>
    public static RaceFitResult Judge(IReadOnlyDictionary<string, float> lengths, ushort header, RaceRests rests)
    {
        if (!RaceInfo.IsPlayableCode(header) || !rests.Races.TryGetValue(header, out var own) || Error(lengths, own) is not { } error)
            return new(RaceFitVerdict.Unknown, []);
        ImmutableArray<ushort> fitting = [.. rests.Races.Where(race => Error(lengths, race.Value) < ExactWithin).Select(race => race.Key).Order()];
        return new(error <= FitsWithin ? RaceFitVerdict.Fits : fitting.IsEmpty ? RaceFitVerdict.NoFit : RaceFitVerdict.Mismatch, fitting);
    }

    /// <summary>
    /// The race a header is set to among <paramref name="fitting"/>: the race of the skeleton the motion was written on
    /// (<paramref name="written"/>), else the character's (<paramref name="actor"/>), else the lowest code.
    /// </summary>
    public static ushort Pick(ImmutableArray<ushort> fitting, ushort? written, ushort? actor) =>
        written is { } own && fitting.Contains(own) ? own : actor is { } character && fitting.Contains(character) ? character : fitting.Min();

    /// <summary>
    /// The race a save's output names in its header in place of <paramref name="header"/> (the race it was going to name),
    /// or null when that stays. A motion built for another race (Mismatch) gets that race: the motion is already built for it,
    /// so this is exact. When <paramref name="holdsOthers"/> the header names their race too, so it stays and the save goes on
    /// as before: the body plays as it already did. A motion that fits no race is refused when <paramref name="source"/>, the
    /// motion the save started from (null when none was read: an import), fit one, so the save itself would deform it; except
    /// for a save that <paramref name="retargets"/> (a rebuild or repair) a source fitting its header, which moves each bone's
    /// offset from rest unscaled, so a source a little off its race can come out further off a much smaller one. A source that
    /// fit none (custom proportions) saves as before. <paramref name="sourceHeader"/> is the race the source's header names,
    /// <paramref name="written"/> the race of the skeleton the motion was written on. Null without <paramref name="rests"/> or
    /// for a header of another model type.
    /// </summary>
    /// <exception cref="InvalidDataException">The save would deform the body.</exception>
    public static ushort? SavedModel(ushort header, byte modelType, bool holdsOthers, IReadOnlyDictionary<string, float> output,
        IReadOnlyDictionary<string, float>? source, ushort sourceHeader, RaceRests? rests, ushort? written, bool retargets = false)
    {
        if (rests == null || modelType != 0)
            return null;
        var fit = Judge(output, header, rests);
        if (fit.Verdict == RaceFitVerdict.Mismatch)
            return holdsOthers ? null : Pick(fit.Fitting, written, rests.Actor);
        if (fit.Verdict != RaceFitVerdict.NoFit)
            return null;
        var before = source == null ? RaceFitVerdict.Fits : Judge(source, sourceHeader, rests).Verdict;
        if (before == RaceFitVerdict.Mismatch || before == RaceFitVerdict.Fits && !(retargets && source != null))
            throw new InvalidDataException(Deforms);
        return null;
    }

    /// <summary>
    /// The race a file whose header names <paramref name="header"/> is read as: the race its motion is built for when that is
    /// another (Mismatch), the character's within its group first. Null when the header's race stands.
    /// </summary>
    public static ushort? ReadAs(IReadOnlyDictionary<string, float> lengths, ushort header, RaceRests rests) =>
        Judge(lengths, header, rests) is { Verdict: RaceFitVerdict.Mismatch } fit ? Pick(fit.Fitting, null, rests.Actor) : null;

    /// <summary>The Timeline's line for a file read as <paramref name="race"/> (see <see cref="ReadAs"/>).</summary>
    public static string ReadAsNote(ushort race) => $"Reading as {RaceInfo.NameOf(race)}, which this motion was built for.";


    /// <summary>Why a save that would leave the body fitting no race is refused.</summary>
    public const string Deforms = "This save would deform the body. Nothing was saved.";

    /// <summary>The save footer's line when the header was set to <paramref name="race"/>, the race the motion is built for.</summary>
    public static string HeaderNote(ushort race) => $"Header set to {RaceInfo.NameOf(race)} to match the motion.";

    /// <summary>The <see cref="HeaderNote"/> a save's message ends with; null when it has none.</summary>
    public static string? NoteIn(string message) =>
        message.IndexOf("Header set to ", StringComparison.Ordinal) is var at and >= 0 ? message[at..] : null;

    /// <summary>The race code of a model such as "c0801" (801); null for anything else.</summary>
    public static ushort? Code(string? model) =>
        model is ['c', .. var digits] && digits.Length == 4 && ushort.TryParse(digits, out var code) ? code : null;

    internal static float Median(List<float> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }
}

/// <summary>
/// Gathers the translation lengths of a skeleton's tracked body bones (<see cref="RaceFit.BodyBones"/>) sample by sample, for
/// <see cref="RaceFit.Lengths(MotionClip)"/> and the bake. No Dalamud dependencies.
/// </summary>
internal sealed class RaceFitSamples
{
    private readonly (string Name, int Bone)[] bones;
    private readonly List<float>[] lengths;

    public RaceFitSamples(SkeletonDescription skeleton, IEnumerable<short> tracks)
    {
        var tracked = tracks.Select(track => (int)track).ToHashSet();
        bones = [.. Enumerable.Range(0, skeleton.Bones.Length)
            .Where(b => tracked.Contains(b) && RaceFit.BodyBones.Contains(skeleton.Bones[b].Name))
            .Select(b => (skeleton.Bones[b].Name, b))];
        lengths = [.. bones.Select(_ => new List<float>())];
    }

    /// <summary>Takes one sample: <paramref name="translation"/> gives a bone's local translation by its index.</summary>
    public void Add(Func<int, Vector3> translation)
    {
        for (var i = 0; i < bones.Length; i++)
            lengths[i].Add(translation(bones[i].Bone).Length());
    }

    /// <summary>Each measured bone's median length, by name; bones in <paramref name="skip"/> (by index) left out.</summary>
    public ImmutableDictionary<string, float> Lengths(IEnumerable<int>? skip = null)
    {
        var skipped = skip?.ToHashSet() ?? [];
        var result = ImmutableDictionary.CreateBuilder<string, float>(StringComparer.Ordinal);
        for (var i = 0; i < bones.Length; i++)
            if (lengths[i].Count > 0 && !skipped.Contains(bones[i].Bone))
                result[bones[i].Name] = RaceFit.Median([.. lengths[i]]);
        return result.ToImmutable();
    }
}

/// <summary>
/// Motions' body bone lengths as measured (see <see cref="RaceFit"/>), by the file, the clip's binding and the skeleton it was
/// sampled on (<see cref="Key"/>), so opening a file again doesn't sample it again. Keeps the newest <see cref="Capacity"/>; a
/// measure that fails is never kept. Thread-safe. No Dalamud dependencies.
/// </summary>
internal sealed class MeasuredLengths
{
    /// <summary>How many measures are kept.</summary>
    public const int Capacity = 64;

    private readonly object gate = new();
    private readonly Dictionary<string, ImmutableDictionary<string, float>> known = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();

    /// <summary>The key of a measure of the binding <paramref name="binding"/> (<paramref name="fingerprint"/>) in the file hashed <paramref name="fileHash"/>, on the skeleton hashed <paramref name="skeletonHash"/>.</summary>
    public static string Key(string fileHash, int binding, string fingerprint, string skeletonHash) => $"{fileHash}|{binding}|{fingerprint}|{skeletonHash}";

    /// <summary>The lengths kept for <paramref name="key"/>, else <paramref name="measure"/>'s, kept once it succeeds.</summary>
    public async Task<ImmutableDictionary<string, float>> GetOrMeasureAsync(string key, Func<Task<ImmutableDictionary<string, float>>> measure)
    {
        lock (gate)
            if (known.TryGetValue(key, out var kept))
                return kept;
        var lengths = await measure();
        lock (gate)
            if (known.TryAdd(key, lengths))
            {
                order.Enqueue(key);
                while (order.Count > Capacity)
                    known.Remove(order.Dequeue());
            }
        return lengths;
    }

    /// <summary>How many measures are kept now.</summary>
    public int Count
    {
        get { lock (gate) return known.Count; }
    }
}
