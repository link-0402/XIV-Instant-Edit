using System.Numerics;

namespace InstantEdit.Services.Materials;

/// <summary> Colour maths for the dyeable index map: CIE L*a*b* (D65) and sRGB, ported from Resurface's indexmap.py. </summary>
internal static class DyeableColour
{
    private const float WhiteX = 0.95047f, WhiteY = 1.0f, WhiteZ = 1.08883f;
    private const double Epsilon = 216.0 / 24389.0;
    private const double Kappa = 24389.0 / 27.0;

    /// <summary> L*a*b* of an sRGB-encoded colour with channels 0 to 1. </summary>
    public static Vector3 SrgbToLab(Vector3 srgb01)
    {
        var r = SrgbToLinear(srgb01.X);
        var g = SrgbToLinear(srgb01.Y);
        var b = SrgbToLinear(srgb01.Z);
        var x = (0.4124564 * r + 0.3575761 * g + 0.1804375 * b) / WhiteX;
        var y = (0.2126729 * r + 0.7151522 * g + 0.0721750 * b) / WhiteY;
        var z = (0.0193339 * r + 0.1191920 * g + 0.9503041 * b) / WhiteZ;
        var fx = LabF(x);
        var fy = LabF(y);
        var fz = LabF(z);
        return new Vector3((float)(116.0 * fy - 16.0), (float)(500.0 * (fx - fy)), (float)(200.0 * (fy - fz)));
    }

    /// <summary> The sRGB-encoded colour (0 to 1, clipped to the gamut) of an L*a*b* colour. </summary>
    public static Vector3 LabToSrgb(Vector3 lab)
    {
        var linear = LabToLinear(lab);
        return new Vector3(LinearToSrgb(linear.X), LinearToSrgb(linear.Y), LinearToSrgb(linear.Z));
    }

    /// <summary> The linear colour (clipped to 0 to 1) of an L*a*b* colour. </summary>
    public static Vector3 LabToLinear(Vector3 lab)
    {
        var fy = (lab.X + 16.0) / 116.0;
        var fx = fy + lab.Y / 500.0;
        var fz = fy - lab.Z / 200.0;
        var x = LabFInverse(fx) * WhiteX;
        var y = LabFInverse(fy) * WhiteY;
        var z = LabFInverse(fz) * WhiteZ;
        var r = 3.2404542 * x - 1.5371385 * y - 0.4985314 * z;
        var g = -0.9692660 * x + 1.8760108 * y + 0.0415560 * z;
        var b = 0.0556434 * x - 0.2040259 * y + 1.0572252 * z;
        return Vector3.Clamp(new Vector3((float)r, (float)g, (float)b), Vector3.Zero, Vector3.One);
    }

    /// <summary> Rec. 709 luminance of the colour as the game lights it (<see cref="SrgbToRow"/>). </summary>
    public static float LinearLuminance(Vector3 srgb01)
    {
        var row = SrgbToRow(srgb01);
        return 0.2126f * row.X + 0.7152f * row.Y + 0.0722f * row.Z;
    }

    /// <summary> Scale an sRGB colour to a target game luminance, within gamut. Both the row colour
    /// and the mask's blue are squared in game, so the scale in sRGB is the square root of the ratio. </summary>
    public static Vector3 AtLuminance(Vector3 srgb01, float target)
    {
        var level = LinearLuminance(srgb01);
        return level > 0 ? Vector3.Min(Vector3.One, srgb01 * MathF.Sqrt(target / level)) : Vector3.Zero;
    }

    /// <summary>
    /// The colour as an index-map row value: each channel squared. Measured in game: a Compatibility-mode diffuse texel t
    /// lights like a native row of t squared, within 0.3 of 255 (plan Task 1).
    /// </summary>
    public static Vector3 SrgbToRow(Vector3 srgb01)
    {
        var c = Vector3.Clamp(srgb01, Vector3.Zero, Vector3.One);
        return c * c;
    }

    private static double SrgbToLinear(float c)
    {
        var v = Math.Clamp((double)c, 0.0, 1.0);
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    private static float LinearToSrgb(double c)
    {
        var v = Math.Clamp(c, 0.0, 1.0);
        return (float)(v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1.0 / 2.4) - 0.055);
    }

    private static double LabF(double t) => t > Epsilon ? Math.Cbrt(t) : (Kappa * t + 16.0) / 116.0;

    private static double LabFInverse(double f)
        => f > 6.0 / 29.0 ? f * f * f : 3.0 * (6.0 / 29.0) * (6.0 / 29.0) * (f - 4.0 / 29.0);
}
