using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace InstantEdit.Services.Materials;

/// <summary>
/// Names a part of a dyeable diffuse so that it is found again once the colours are grouped another way: a part made by hand
/// (<paramref name="Hand"/>, its position in <see cref="DyeableEdits.Parts"/>), a region mask's part by the mask's name and its
/// place among the masks of that name (<paramref name="Nth"/>), or the automatic part at a point of the texture (0 to 1).
/// </summary>
public sealed record DyeableRef(int Hand = -1, string? Mask = null, int Nth = 0, float X = 0, float Y = 0);

/// <summary> Texels taken from their automatic part by hand: a part of their own, or part of the one <paramref name="Joins"/> names. </summary>
public sealed record DyeableHandPart(DyeableRef? Joins = null);

/// <summary> A region mask whose texels go to another part than its own. </summary>
public sealed record DyeableMaskMove(DyeableRef Mask, DyeableRef To);

/// <summary> The row pair (0 to 15) a part takes whatever its size. </summary>
public sealed record DyeablePin(int Pair, DyeableRef Part);

/// <summary>
/// What was changed by hand in a dyeable diffuse's parts. <see cref="Areas"/> holds a byte per texel at the size the parts are found
/// at (0: untouched, n: hand part n - 1), deflated, as base64. It stores texels rather than parts, so the edits stay when the
/// grouping changes. Never changed once made.
/// </summary>
public sealed class DyeableEdits
{
    /// <summary> The most hand parts a byte per texel can name. </summary>
    internal const int MaxHands = byte.MaxValue;

    private byte[]? _labels;
    private string? _key;

    [JsonConstructor]
    public DyeableEdits(int width, int height, string? areas, IReadOnlyList<DyeableHandPart>? parts, IReadOnlyList<DyeableMaskMove>? masks, IReadOnlyList<DyeablePin>? pins)
    {
        Width  = width;
        Height = height;
        Areas  = areas ?? string.Empty;
        // They come from a file: an entry that says nothing is left out, a part without one keeps its place.
        Parts  = (parts ?? []).Select(p => p ?? new DyeableHandPart()).ToList();
        Masks  = (masks ?? []).Where(m => m is { Mask.Mask: not null, To: not null }).ToList();
        Pins   = (pins ?? []).Where(p => p is { Part: not null }).ToList();
    }

    // The mod sidecar only stores properties that can be written, so these have a setter, for the reader alone.
    [JsonProperty]
    public int Width { get; private init; }

    [JsonProperty]
    public int Height { get; private init; }

    [JsonProperty]
    public string Areas { get; private init; }

    [JsonProperty]
    public IReadOnlyList<DyeableHandPart> Parts { get; private init; }

    [JsonProperty]
    public IReadOnlyList<DyeableMaskMove> Masks { get; private init; }

    [JsonProperty]
    public IReadOnlyList<DyeablePin> Pins { get; private init; }

    /// <summary>
    /// The edits with the hand parts nothing uses left out (no texel has them and no mask goes to them), or null when nothing
    /// is left. <paramref name="labels"/> is kept, and rewritten when hand parts are left out.
    /// </summary>
    internal static DyeableEdits? Create(int width, int height, byte[] labels, IReadOnlyList<DyeableHandPart> parts, IReadOnlyList<DyeableMaskMove> masks, IReadOnlyList<DyeablePin> pins)
    {
        var used = new bool[parts.Count];
        foreach (var label in labels)
            if (label > 0 && label <= parts.Count)
                used[label - 1] = true;
        foreach (var move in masks)
            if (move.To.Hand >= 0 && move.To.Hand < parts.Count)
                used[move.To.Hand] = true;

        var kept = new List<DyeableHandPart>();
        var newOf = new int[parts.Count];
        for (var h = 0; h < parts.Count; h++)
        {
            newOf[h] = used[h] ? kept.Count : -1;
            if (used[h])
                kept.Add(parts[h]);
        }
        DyeableRef? Renumbered(DyeableRef part) => part.Hand < 0 ? part
            : part.Hand < newOf.Length && newOf[part.Hand] >= 0 ? part with { Hand = newOf[part.Hand] } : null;
        if (kept.Count < parts.Count)
            for (var i = 0; i < labels.Length; i++)
                if (labels[i] > 0)
                    labels[i] = labels[i] <= newOf.Length ? (byte)(newOf[labels[i] - 1] + 1) : (byte)0;
        var newMasks = masks.Select(m => Renumbered(m.To) is { } to ? m with { To = to } : null).OfType<DyeableMaskMove>().ToList();
        var newPins = pins.Select(p => Renumbered(p.Part) is { } part ? p with { Part = part } : null).OfType<DyeablePin>().ToList();
        if (kept.Count == 0 && newMasks.Count == 0 && newPins.Count == 0)
            return null;
        return new DyeableEdits(width, height, labels.Any(l => l > 0) ? Packed(labels) : string.Empty, kept, newMasks, newPins) { _labels = labels };
    }

    /// <summary> The hand part label per texel at another size (nearest texel); all 0 when the areas can't be read. Not to be changed. </summary>
    internal byte[] LabelsAt(int width, int height)
    {
        // The size comes from a file: never more than the work size there is.
        if (Width is < 1 or > DyeableParts.WorkLimit || Height is < 1 or > DyeableParts.WorkLimit)
            return new byte[width * height];
        var own = _labels ??= Unpacked(Areas, Width, Height);
        if (width == Width && height == Height)
            return own;
        var sized = new byte[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                sized[y * width + x] = own[y * Height / height * Width + x * Width / width];
        return sized;
    }

    /// <summary> Everything the edits say, as a short text: the same for the same edits. </summary>
    internal string Key() => _key ??= Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(this)))).ToLowerInvariant();

    private static string Packed(byte[] labels)
    {
        using var stream = new MemoryStream();
        using (var deflate = new DeflateStream(stream, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(labels);
        return Convert.ToBase64String(stream.ToArray());
    }

    private static byte[] Unpacked(string areas, int width, int height)
    {
        var labels = new byte[width * height];
        if (areas.Length == 0)
            return labels;
        try
        {
            using var deflate = new DeflateStream(new MemoryStream(Convert.FromBase64String(areas)), CompressionMode.Decompress);
            deflate.ReadExactly(labels);
            return labels;
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or EndOfStreamException)
        {
            return new byte[width * height];
        }
    }
}
