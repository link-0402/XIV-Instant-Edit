using System.Collections.Immutable;
using InstantEdit.Services.Audio;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// Which audio lips made from a sound follow: the alternative the sound is pinned to, else its first, and whether that audio can
/// be read (PCM, MS-ADPCM or Vorbis). Dalamud-free.
/// </summary>
internal static class LipSyncSource
{
    /// <summary>The alternative lips follow: <paramref name="pin"/>'s place among <paramref name="ids"/>, else the first.</summary>
    public static int Alternative(ImmutableArray<string> ids, string? pin) =>
        pin != null && !ids.IsDefault && ids.IndexOf(pin) is >= 0 and var index ? index : 0;

    /// <summary>The audio alternative <paramref name="alternative"/> of sound <paramref name="sound"/> plays; null when there is none.</summary>
    public static ScdModelAudio? AudioOf(ScdModel model, int sound, int alternative)
    {
        if (sound < 0 || sound >= model.Sounds.Count)
            return null;
        var entries = model.Sounds[sound].Entries;
        if (entries.Count == 0)
            return null;
        var audio = entries[Math.Clamp(alternative, 0, entries.Count - 1)].Audio;
        return audio >= 0 && audio < model.Audio.Count ? model.Audio[audio] : null;
    }

    /// <summary>Whether <paramref name="audio"/> holds audio lips can be made from.</summary>
    public static bool Readable(ScdModelAudio? audio) =>
        audio is { Null: false, Data.Length: > 0 } && audio.Codec is ScdCodec.Pcm or ScdCodec.MsAdpcm or ScdCodec.Vorbis;
}
