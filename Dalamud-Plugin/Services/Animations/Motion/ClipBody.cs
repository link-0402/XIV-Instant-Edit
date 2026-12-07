using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using InstantEdit.Services.Physics;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>A measured bone's place in the measured model space, and its nearest stored ancestor's name (empty at the top).</summary>
internal sealed record ClipBone(string Name, string Parent, Vector3 Position, Quaternion Rotation, Vector3 Scale);

/// <summary>What part of the character a measured point lies on. Saved as numbers.</summary>
internal enum ClipPart : byte
{
    Body,
    PalmL,
    PalmR,
    ForearmL,
    ForearmR,
    UpperL,
    UpperR,
}

/// <summary>
/// A measured point: its position and normal in the measured model space, the part it lies on, and up to four influences:
/// indexes into <see cref="ClipBody.Bones"/> and their weights in 1/255.
/// </summary>
internal readonly record struct ClipPoint(Vector3 Position, Vector3 Normal, ClipPart Part, ushort B0, ushort B1, ushort B2, ushort B3,
    byte W0, byte W1, byte W2, byte W3);

/// <summary>
/// The body a Fix clipping layer was measured on: the bones its points ride with their measured places, the Customize+ profile's
/// per-bone shaping and the bust scaling it was measured with, and its points packed (<see cref="Pack"/>), so a journal holds them
/// as one string.
/// </summary>
/// <param name="Version">The packing it was saved with; a body from a newer one is refused.</param>
/// <param name="Plus">The Customize+ profile's bones by name, null without a profile.</param>
/// <param name="Bust">The bust's scale on X, Y and Z.</param>
internal sealed record ClipBody(int Version, ImmutableArray<ClipBone> Bones, ImmutableDictionary<string, PhysicsPlusBone>? Plus, Vector3 Bust, byte[] Points)
{
    public const int CurrentVersion = 1;

    /// <summary>The bytes a packed point takes.</summary>
    public const int PointSize = 40;

    /// <summary>The most a Fix clipping layer's gap may be, in metres.</summary>
    public const float MaxGap = .03f;

    public ImmutableArray<ClipBone> Bones { get; init; } = Bones.IsDefault ? [] : Bones;
    public byte[] Points { get; init; } = Points ?? [];

    /// <summary>
    /// <paramref name="points"/> packed little-endian, <see cref="PointSize"/> bytes each: position (0) and normal (12) as three
    /// floats, the four bone indexes (24) as ushorts, the four weights (32), the part (36), and three zero bytes.
    /// </summary>
    public static byte[] Pack(ReadOnlySpan<ClipPoint> points)
    {
        var bytes = new byte[points.Length * PointSize];
        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];
            var at = bytes.AsSpan(i * PointSize, PointSize);
            WriteVector(at, point.Position);
            WriteVector(at[12..], point.Normal);
            BinaryPrimitives.WriteUInt16LittleEndian(at[24..], point.B0);
            BinaryPrimitives.WriteUInt16LittleEndian(at[26..], point.B1);
            BinaryPrimitives.WriteUInt16LittleEndian(at[28..], point.B2);
            BinaryPrimitives.WriteUInt16LittleEndian(at[30..], point.B3);
            at[32] = point.W0;
            at[33] = point.W1;
            at[34] = point.W2;
            at[35] = point.W3;
            at[36] = (byte)point.Part;
        }
        return bytes;
    }

    /// <summary>The points <see cref="Pack"/> packed. Throws for bytes that aren't whole points.</summary>
    public ClipPoint[] Unpack()
    {
        if (Points.Length % PointSize != 0)
            throw new InvalidDataException("A measured body's points can't be read.");
        var points = new ClipPoint[Points.Length / PointSize];
        for (var i = 0; i < points.Length; i++)
        {
            var at = Points.AsSpan(i * PointSize, PointSize);
            points[i] = new ClipPoint(ReadVector(at), ReadVector(at[12..]), (ClipPart)at[36],
                BinaryPrimitives.ReadUInt16LittleEndian(at[24..]), BinaryPrimitives.ReadUInt16LittleEndian(at[26..]),
                BinaryPrimitives.ReadUInt16LittleEndian(at[28..]), BinaryPrimitives.ReadUInt16LittleEndian(at[30..]),
                at[32], at[33], at[34], at[35]);
        }
        return points;
    }

    private static void WriteVector(Span<byte> at, Vector3 value)
    {
        BinaryPrimitives.WriteSingleLittleEndian(at, value.X);
        BinaryPrimitives.WriteSingleLittleEndian(at[4..], value.Y);
        BinaryPrimitives.WriteSingleLittleEndian(at[8..], value.Z);
    }

    private static Vector3 ReadVector(ReadOnlySpan<byte> at) =>
        new(BinaryPrimitives.ReadSingleLittleEndian(at), BinaryPrimitives.ReadSingleLittleEndian(at[4..]), BinaryPrimitives.ReadSingleLittleEndian(at[8..]));
}

/// <summary>A measure of your body for a Fix clipping layer, and whether your face's skin is in it (false when it couldn't be found or read).</summary>
internal sealed record ClipBodyMeasure(ClipBody Body, bool Face);

/// <summary>Measured bodies' points, unpacked once per body.</summary>
internal static class ClipBodies
{
    // Keyed by the body itself: a body's points never change, and a body no layer holds lets its points go.
    private static readonly ConditionalWeakTable<ClipBody, ClipPoint[]> Unpacked = new();

    /// <summary><paramref name="body"/>'s points (<see cref="ClipBody.Unpack"/>), the same array every time for the same body. Don't change it.</summary>
    public static ClipPoint[] Points(ClipBody body) => Unpacked.GetValue(body, static body => body.Unpack());
}
