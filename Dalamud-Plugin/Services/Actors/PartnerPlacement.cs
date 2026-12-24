using System.Numerics;

namespace InstantEdit.Services.Actors;

/// <summary>
/// A Partner's spot relative to you, in your own frame, so a save state puts it back beside you wherever you stand and
/// whichever way you face. The game's yaw turns about Y, and yaw 0 faces +Z.
/// </summary>
internal static class PartnerPlacement
{
    public static Vector3 ToLocal(Vector3 worldDelta, float yourYaw) => Vector3.Transform(worldDelta, Turn(-yourYaw));

    public static Vector3 ToWorld(Vector3 localOffset, float yourYaw) => Vector3.Transform(localOffset, Turn(yourYaw));

    public static Quaternion Turn(float yaw) => Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);

    /// <summary>
    /// Whether a partner's spot and facing relative to you are yours, give or take a centimetre and a degree. Both clips then share one
    /// character space in the scene too, as links, pins and Fix clipping always take them to.
    /// </summary>
    public static bool OnYourSpot(Vector3 offset, float yaw) => offset.Length() < .01f && MathF.Abs(MathF.IEEERemainder(yaw, MathF.Tau)) < MathF.PI / 180;

    /// <summary>
    /// An actor's drawn spot without the height of its draw offset: Simple Heels lifts you by your heels until a sitting
    /// clip holds them off, so a save and its load see you drawn at different heights.
    /// </summary>
    public static Vector3 Grounded(Vector3 drawn, Vector3 drawOffset) => drawn with { Y = drawn.Y - drawOffset.Y };
}
