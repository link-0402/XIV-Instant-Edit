using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Audio;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// Names and audio of lips made from a sound: a clip's name comes from the sound and Mouth open only, so one lip event finds its clip
/// in every face folder's library; the bake key adds the face and its bases, so faces that differ are baked apart. Dalamud-free.
/// </summary>
internal static class LipSyncNames
{
    private const int StemLength = 14, HashLength = 10;

    /// <summary>"cfxl_", the sound's file name cleaned to a-z, 0-9 and _ (14 at most), "_" and the first 10 hex digits of <paramref name="hash"/>.</summary>
    public static string For(string soundPath, ReadOnlySpan<byte> hash)
    {
        var stem = new StringBuilder();
        foreach (var c in Path.GetFileNameWithoutExtension(soundPath.Replace('\\', '/')).ToLowerInvariant())
        {
            if (stem.Length == StemLength)
                break;
            var kept = c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '_';
            if (kept != '_' || stem.Length > 0 && stem[^1] != '_')
                stem.Append(kept);
        }
        var name = stem.ToString().TrimEnd('_');
        return "cfxl_" + (name.Length > 0 ? name + "_" : "") + Convert.ToHexString(hash)[..HashLength].ToLowerInvariant();
    }

    /// <summary>
    /// What a generated lip's name stands for: the audio analysed, Mouth open and the lips' <paramref name="weights"/>
    /// (<c>LipWeights.BakeText</c>, "" for none), the same for every face. Lips without points hash as they did before points.
    /// </summary>
    public static byte[] AudioHash(ReadOnlySpan<float> samples, int sampleRate, float mouthOpen, string weights = "")
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(MemoryMarshal.AsBytes(samples));
        hash.AppendData(Encoding.UTF8.GetBytes(Joined([sampleRate.ToString(CultureInfo.InvariantCulture),
            mouthOpen.ToString("R", CultureInfo.InvariantCulture), LipSyncClip.Version.ToString(CultureInfo.InvariantCulture)], weights)));
        return hash.GetHashAndReset();
    }

    /// <summary>
    /// What a generated lip's bake stands for: the audio analysed, Mouth open, the face folder, its Mouth shapes bases, the recipes and
    /// evening they play by (<see cref="MouthRecipes.Signature"/>), the template entry and the lips' weights.
    /// </summary>
    public static byte[] BakeKey(ReadOnlySpan<float> samples, int sampleRate, float mouthOpen, string race, string face, MouthBases bases, string templateFingerprint,
        string weights = "")
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(MemoryMarshal.AsBytes(samples));
        hash.AppendData(Encoding.UTF8.GetBytes(Joined([sampleRate.ToString(CultureInfo.InvariantCulture),
            mouthOpen.ToString("R", CultureInfo.InvariantCulture), race, face, templateFingerprint, LipSyncClip.Version.ToString(CultureInfo.InvariantCulture),
            MouthRecipes.Signature], weights)));
        foreach (var shape in new[] { bases.Open, bases.Jaw, bases.Round, bases.Wide, bases.Press })
        {
            hash.AppendData([0x1e]);
            foreach (var (bone, change) in shape.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                hash.AppendData(Encoding.UTF8.GetBytes(bone));
                hash.AppendData(MemoryMarshal.AsBytes(change.AsSpan()));
            }
        }
        return hash.GetHashAndReset();
    }

    /// <summary>
    /// A face folder's lip for one sound: its name (<see cref="For"/> over the sound's <paramref name="audioHash"/>, <see cref="AudioHash"/>
    /// taken once per sound, the same on every face) and its bake key (<see cref="BakeKey"/> in hex, this face's own).
    /// </summary>
    public static (string Name, string BakeKey) NameAndKey(string soundPath, ReadOnlySpan<byte> audioHash, ReadOnlySpan<float> samples, int sampleRate,
        float mouthOpen, string race, string face, MouthBases bases, string templateFingerprint, string weights = "") =>
        (For(soundPath, audioHash), Convert.ToHexString(BakeKey(samples, sampleRate, mouthOpen, race, face, bases, templateFingerprint, weights)));

    // The weights go last and only when there are any, so a lip without points keeps the name and key it had before them.
    private static string Joined(string[] parts, string weights) =>
        string.Join('\u001f', weights.Length == 0 ? parts : [.. parts, weights]);

    /// <summary>
    /// The audio lips follow: alternative <paramref name="alternative"/> of sound <paramref name="sound"/> of <paramref name="model"/>.
    /// </summary>
    /// <exception cref="IOException">That audio can't be read; the message names <paramref name="fileName"/>.</exception>
    public static AudioClip Decode(ScdModel model, int sound, int alternative, string fileName)
    {
        var audio = LipSyncSource.AudioOf(model, sound, alternative);
        if (!LipSyncSource.Readable(audio))
            throw new IOException(Unreadable(fileName));
        try
        {
            return ScdAudioCut.Decode(audio!);
        }
        catch (InvalidDataException e)
        {
            throw new IOException(Unreadable(fileName), e);
        }
    }

    public static string Unreadable(string fileName) => $"{fileName} can't be read for lip sync.";
}
