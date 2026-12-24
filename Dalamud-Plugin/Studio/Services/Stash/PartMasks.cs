using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Services.Previews;

namespace InstantEdit.Studio.Services.Stash;

/// <summary>
/// Which of a pack's textures are part masks for Make dyeable: black-and-white images named as masks, each white area
/// one part of the diffuse ("Mask_Belt" beside a colour variant's diffuse). Dalamud-free.
/// </summary>
internal static class PartMasks
{
    /// <summary>The longest side a mask is looked at, sampled texel by texel so its edges stay black or white.</summary>
    private const int Side = 512;

    /// <summary>Luma times alpha / 255 at or below this is black, at or above <see cref="White"/> white.</summary>
    private const float Black = 16f, White = 239f;

    /// <summary>The share of texels that must be black or white, and the least and most of them white.</summary>
    private const double PlainShare = 0.98, LeastWhite = 0.001, MostWhite = 0.999;

    /// <summary>Words of a shader effect's or a cutout's mask (an outline's, a rim light's): no part of the diffuse.</summary>
    private static readonly HashSet<string> EffectWords = new(StringComparer.Ordinal)
        { "outline", "shadow", "shade", "matcap", "rim", "emission", "emissive", "glow", "dissolve", "normal", "bump", "specular",
          "transparent", "cutout" };

    private const string MaskWord = "mask", MasksWord = "masks";

    /// <summary>
    /// Whether the file is named as a part mask: a word of its name is "mask" or "masks", ends in either ("Coat_ButtonMasks") or starts
    /// with "mask" ("MaskBelt"), and no word is a shader effect's or a map's (see <see cref="MapNames.IsMapWord"/>), nor does the rest of
    /// such a word (before a trailing mask, after a leading one) start with one: "Outline_Mask", "ShadowStrengthMask", "AOMask" are not.
    /// </summary>
    public static bool NamedAsMask(string file)
    {
        var words = TexturePurposes.Words(Path.GetFileNameWithoutExtension(file));
        return words.Any(IsMaskWord) && !words.Any(w => NamesOther(w) || IsMaskWord(w) && RestNamesOther(w));
    }

    private static bool IsMaskWord(string word)
        => word.EndsWith(MaskWord, StringComparison.Ordinal) || word.EndsWith(MasksWord, StringComparison.Ordinal) || word.StartsWith(MaskWord, StringComparison.Ordinal);

    /// <summary>Whether the rest of a compound mask word (before a trailing mask, after a leading one) starts with an effect or map word.</summary>
    private static bool RestNamesOther(string word)
    {
        if (word is MaskWord or MasksWord)
            return false;
        var trailing = word.EndsWith(MasksWord, StringComparison.Ordinal) ? word[..^MasksWord.Length]
                     : word.EndsWith(MaskWord, StringComparison.Ordinal) ? word[..^MaskWord.Length] : null;
        if (trailing != null && Enumerable.Range(1, trailing.Length).Any(n => NamesOther(trailing[..n])))
            return true;
        var leading = word.StartsWith(MaskWord, StringComparison.Ordinal) ? word[MaskWord.Length..] : null;
        return leading != null && Enumerable.Range(1, leading.Length).Any(n => NamesOther(leading[..n]));
    }

    private static bool NamesOther(string word) => EffectWords.Contains(word) || MapNames.IsMapWord(word);

    /// <summary>
    /// Whether the image is black and white: looked at no larger than <see cref="Side"/> on its long side, at least 98% of
    /// its texels are black or white (luma times alpha), and white covers between 0.1% and 99.9% of them.
    /// </summary>
    public static bool IsBlackAndWhite(DecodedTexture image)
    {
        int width = image.Width, height = image.Height;
        if (width <= 0 || height <= 0)
            return false;
        double scale = Math.Min(1.0, (double)Side / Math.Max(width, height));
        int sampledW = Math.Max(1, (int)Math.Round(width * scale)), sampledH = Math.Max(1, (int)Math.Round(height * scale));
        long plain = 0, white = 0;
        for (int sy = 0; sy < sampledH; sy++)
        {
            int y = Math.Min(height - 1, (int)((sy + 0.5) * height / sampledH));
            for (int sx = 0; sx < sampledW; sx++)
            {
                int x = Math.Min(width - 1, (int)((sx + 0.5) * width / sampledW));
                int i = (y * width + x) * 4;
                var luma = (0.299f * image.Bgra[i + 2] + 0.587f * image.Bgra[i + 1] + 0.114f * image.Bgra[i]) * image.Bgra[i + 3] / 255f;
                if (luma >= White)
                    white++;
                if (luma <= Black || luma >= White)
                    plain++;
            }
        }
        double count = (double)sampledW * sampledH;
        return plain >= PlainShare * count && white >= LeastWhite * count && white <= MostWhite * count;
    }
}
