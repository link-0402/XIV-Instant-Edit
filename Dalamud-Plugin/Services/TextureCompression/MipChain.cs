using System.Globalization;
using System.Runtime.InteropServices;
using InstantEdit.Services.Materials;
using InstantEdit.Ui;

namespace InstantEdit.Services.TextureCompression;

/// <summary>
/// Fills in a BGRA32 texture's smaller levels by what its channels mean. Every level is the plain 2 × 2
/// average of the one above, except where averaging breaks what the shader reads: an index map takes the
/// row pair most common in the area, and a cut-out keeps the share of pixels it draws. Measured against
/// vanilla's chains on 2026-12-22: the game averages colours, masks and hair as they are, and normals
/// averaged as vectors came out further from its own, so those stay plain. Dalamud-free.
/// </summary>
internal static class MipChain
{
    /// <summary>Raised when an index map's or a cut-out's levels come out differently, so cached textures are made again (see <see cref="KeyOf"/>).</summary>
    private const int Version = 1;

    /// <summary>From this level on an index map's pairs are added up from the level above instead of counted again.</summary>
    private const int TalliedLevel = 4;

    /// <summary>A cut-out's level stays plain while the share it draws is within this much of the full-size one's.</summary>
    private const double CutoutSlack = 0.02;

    /// <summary>Whether a texture read like this gets levels other than plain averages.</summary>
    public static bool HasOwnFilter(IReadOnlyList<TextureUse> uses) => IsIndex(uses) || CutoutOf(uses) is not null;

    /// <summary>What the levels add to a conversion's cache key: empty for plain averages, so those stay cached.</summary>
    public static string KeyOf(IReadOnlyList<TextureUse> uses)
        => IsIndex(uses) ? $"mips{Version}:index"
            : CutoutOf(uses) is { } cutout ? string.Create(CultureInfo.InvariantCulture, $"mips{Version}:cutout{cutout.Byte}/{cutout.Level}")
            : string.Empty;

    /// <summary>The bytes <paramref name="levels"/> levels of a BGRA32 texture take.</summary>
    public static int SizeOf(int width, int height, int levels) => checked((int)TextureCost.Vram(TextureCost.Bgra8, width, height, levels));

    /// <summary>
    /// Writes the levels below the full-size one, which starts at <paramref name="offset"/>; each follows the one above.
    /// A texture its uses read in different ways gets plain averages.
    /// </summary>
    public static void Fill(byte[] pixels, int offset, int width, int height, int levels, IReadOnlyList<TextureUse> uses)
    {
        var index = IsIndex(uses);
        var cutout = CutoutOf(uses);
        var drawn = cutout is { } read ? DrawnShare(pixels.AsSpan(offset, SizeOf(width, height, 1)), read) : 0;
        var above = offset;
        uint[] tallies = [];
        for (var level = 1; level < levels; level++)
        {
            var at = offset + SizeOf(width, height, level);
            Average(pixels, above, Math.Max(1, width >> (level - 1)), Math.Max(1, height >> (level - 1)), at);
            if (index)
                tallies = CommonPairs(pixels, offset, width, height, level, at, tallies);
            above = at;
        }
        // Last, so each level above was averaged from plain ones.
        if (cutout is { } keep && drawn > 0)
            for (var level = 1; level < levels; level++)
                KeepDrawn(pixels.AsSpan(offset + SizeOf(width, height, level), SizeOf(Math.Max(1, width >> level), Math.Max(1, height >> level), 1)), keep, drawn);
    }

    /// <summary>A BGRA32 image halved <paramref name="times"/> times, as the level of its chain that size.</summary>
    public static byte[] Halved(ReadOnlySpan<byte> bgra, int width, int height, int times, IReadOnlyList<TextureUse> uses)
    {
        var pixels = new byte[SizeOf(width, height, times + 1)];
        bgra[..SizeOf(width, height, 1)].CopyTo(pixels);
        Fill(pixels, 0, width, height, times + 1, uses);
        return pixels[SizeOf(width, height, times)..];
    }

    private static bool IsIndex(IReadOnlyList<TextureUse> uses) => uses.Count > 0 && uses.All(use => use.Role == TextureRole.Index);

    /// <summary>
    /// The channel a cut-out reads (its byte in BGRA order) and the lowest level it draws, when every use cuts out the same way.
    /// Stockings, glass and occlusion materials can carry a threshold their shaders never read: those don't cut out.
    /// </summary>
    private static (int Byte, int Level)? CutoutOf(IReadOnlyList<TextureUse> uses)
    {
        if (uses.Count == 0 || !uses.All(use => use.CutsOut && use.OpacityChannel == uses[0].OpacityChannel && use.AlphaThreshold == uses[0].AlphaThreshold &&
                                                ShaderPackages.Get(use.ShaderPackage)?.ReadConstants.Contains(TextureUse.AlphaThresholdConstant) == true))
            return null;
        return (CompressionCheck.ByteOf(uses[0].OpacityChannel), (int)MathF.Ceiling(Math.Clamp(uses[0].AlphaThreshold, 0f, 1f) * 255f));
    }

    /// <summary>Each pixel the rounded average of the 2 × 2 above it, all four channels as they are.</summary>
    private static void Average(byte[] pixels, int above, int width, int height, int at)
    {
        int w = Math.Max(1, width / 2), h = Math.Max(1, height / 2), step = width > 1 ? 1 : 0, down = height > 1 ? 1 : 0;
        Parallel.For(0, h, y =>
        {
            var top = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan(above + 2 * y * width * 4, width * 4));
            var bottom = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan(above + (2 * y + down) * width * 4, width * 4));
            var row = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan(at + y * w * 4, w * 4));
            for (var x = 0; x < w; x++)
            {
                // Two channels at once: four bytes and the rounding fit in each half's 16 bits.
                const uint half = 0x00FF00FF, round = 0x00020002;
                uint a = top[2 * x], b = top[2 * x + step], c = bottom[2 * x], d = bottom[2 * x + step];
                var low = (a & half) + (b & half) + (c & half) + (d & half) + round;
                var high = (a >> 8 & half) + (b >> 8 & half) + (c >> 8 & half) + (d >> 8 & half) + round;
                row[x] = low >> 2 & half | (high >> 2 & half) << 8;
            }
        });
    }

    /// <summary>
    /// Red as the row pair most of the full-size pixels under each one pick, and green averaged over those alone.
    /// Pairs aren't in any order, so an average would pick one nobody painted. Returns each pixel's 16 counts and
    /// 16 sums of green for the next level, none above <see cref="TalliedLevel"/>. A pixel stands for at most
    /// 4096 × 4096, whose green still fits a uint.
    /// </summary>
    private static uint[] CommonPairs(byte[] pixels, int offset, int width, int height, int level, int at, uint[] above)
    {
        int w = Math.Max(1, width >> level), h = Math.Max(1, height >> level);
        int aboveWidth = Math.Max(1, width >> (level - 1)), aboveHeight = Math.Max(1, height >> (level - 1));
        var tallies = level < TalliedLevel ? [] : new uint[w * h * 32];
        Parallel.For(0, h, y =>
        {
            Span<uint> own = stackalloc uint[32];
            for (var x = 0; x < w; x++)
            {
                var tally = level < TalliedLevel ? own : tallies.AsSpan((y * w + x) * 32, 32);
                tally.Clear();
                uint most = 0;
                var common = 0;
                if (level <= TalliedLevel)
                {
                    // The first pair to get there wins a tie.
                    for (var sourceY = y << level; sourceY < Math.Min(height, (y + 1) << level); sourceY++)
                    {
                        var source = pixels.AsSpan(offset + (sourceY * width + (x << level)) * 4, (Math.Min(width, (x + 1) << level) - (x << level)) * 4);
                        for (var i = 0; i < source.Length; i += 4)
                        {
                            var pair = CompressionCheck.Pair(source[i + 2]);
                            tally[16 + pair] += source[i + 1];
                            if (++tally[pair] > most)
                                (most, common) = (tally[pair], pair);
                        }
                    }
                }
                else
                {
                    for (var sourceY = 2 * y; sourceY < Math.Min(aboveHeight, 2 * y + 2); sourceY++)
                    for (var sourceX = 2 * x; sourceX < Math.Min(aboveWidth, 2 * x + 2); sourceX++)
                    for (var i = 0; i < 32; i++)
                        tally[i] += above[(sourceY * aboveWidth + sourceX) * 32 + i];
                    for (var pair = 0; pair < 16; pair++)
                        if (tally[pair] > most)
                            (most, common) = (tally[pair], pair);
                }
                var pixel = at + (y * w + x) * 4;
                pixels[pixel + 1] = (byte)((tally[16 + common] + most / 2) / most);
                pixels[pixel + 2] = (byte)(common * 17);
            }
        });
        return tallies;
    }

    private static double DrawnShare(ReadOnlySpan<byte> pixels, (int Byte, int Level) cutout)
    {
        long drawn = 0;
        for (var i = cutout.Byte; i < pixels.Length; i += 4)
            if (pixels[i] >= cutout.Level)
                drawn++;
        return drawn / (pixels.Length / 4.0);
    }

    /// <summary>
    /// Moves a level's opacity so about <paramref name="share"/> of its pixels are drawn again: the value that many reach
    /// becomes the material's threshold, and those on either side stretch to fit, with 0 and 255 kept.
    /// </summary>
    private static void KeepDrawn(Span<byte> pixels, (int Byte, int Level) cutout, double share)
    {
        Span<int> counts = stackalloc int[256];
        counts.Clear();
        for (var i = cutout.Byte; i < pixels.Length; i += 4)
            counts[pixels[i]]++;
        double wanted = share * (pixels.Length / 4.0), slack = wanted * CutoutSlack;
        var drawn = 0;
        foreach (var count in counts[cutout.Level..])
            drawn += count;
        var nearest = Math.Abs(drawn - wanted);
        if (nearest <= slack)
            return;
        // Hard edges leave few values to cut at: a level that draws too much stays so rather than drawing too little.
        var least = drawn > wanted ? wanted - slack : 0;
        int reached = 0, cut = 0;
        for (var value = 255; value > 0; value--)
        {
            reached += counts[value];
            if (reached >= least && Math.Abs(reached - wanted) < nearest)
                (nearest, cut) = (Math.Abs(reached - wanted), value);
        }
        if (cut == 0)
            return;

        Span<byte> moved = stackalloc byte[256];
        for (var value = 0; value < 256; value++)
            moved[value] = (byte)(value >= cut
                ? cut == 255 ? 255 : cutout.Level + (value - cut) * (255 - cutout.Level) / (255 - cut)
                : cut == 1 ? 0 : value * (cutout.Level - 1) / (cut - 1));
        for (var i = cutout.Byte; i < pixels.Length; i += 4)
            pixels[i] = moved[pixels[i]];
    }
}
