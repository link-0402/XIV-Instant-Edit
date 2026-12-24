namespace InstantEdit.Services.Skeletons;

/// <summary>
/// One node's physics: radius in metres, attract-by-animation, wind, gravity and the cone in degrees, and
/// whether the cone narrows on chains longer than the preset's reference length.
/// </summary>
internal sealed record HairNodePreset(float Radius, float AttractByAnimation, float WindScale, float GravityScale, float ConeDegrees,
    bool Narrows = true);

/// <summary>
/// A chain kind's physics: its dampening, the length its cones are measured for, the root (first
/// bone), middle (other bones) and tip (the extra end node) presets, and its friction.
/// </summary>
internal sealed record HairPhysicsPreset(float Dampening, float ReferenceLength, HairNodePreset Root, HairNodePreset Middle, HairNodePreset Tip,
    float Friction = HairPhysicsPresets.Friction);

/// <summary>
/// Chain presets from the medians of comparable vanilla hair chains, with the PhysicsGroup rows and
/// collision shapes vanilla hair uses per kind. Shapes come from the race's h0182 physics, which every
/// player race has and which carries all of them.
/// </summary>
internal static class HairPhysicsPresets
{
    public const int DonorSkeletonId = 182;

    /// <summary>The presets' version, kept with each hair skeleton; physics written under an older one starts from these.</summary>
    public const int Version = 2;

    /// <summary>
    /// The largest radius a node grows to when the hair it carries reaches past it toward the body (<see cref="HairSkeletonChainRequest.Reach"/>).
    /// The presets' radii are the smallest.
    /// </summary>
    public const float MaxRadius = 0.03f;

    // Every vanilla hair chain has these.
    public const float MaxSpeed = 4;
    public const float Friction = 0;
    public const float CollisionDampening = 0;
    public const float RepulsionStrength = 1;

    private static readonly HairPhysicsPreset Bangs = new(0.01f, 0.12f,
        new(0.01f, 0, 0.01f, 1, 20), new(0.01f, 0, 0.01f, 1, 10), new(0.01f, 0.02f, 0.003f, 0.7f, 180));

    private static readonly HairPhysicsPreset Side = new(0.1f, 0.25f,
        new(0.01f, 0, 0.01f, 1, 30), new(0.02f, 0, 0.005f, 1, 180), new(0.02f, 0.005f, 0.005f, 0.825f, 180));

    // Thin and free of the head, so the back hair lies along the back (tested in game, 2026-11-07).
    private static readonly HairPhysicsPreset Back = new(0.05f, 0.30f,
        new(0.01f, 0, 0.01f, 1, 40), new(0.005f, 0, 0.005f, 0.5f, 40), new(0.005f, 0, 0.005f, 0.5f, 180));

    // Tuned in game on a long ponytail (2026-11-30): 40 degree cones, narrowed further on a long tail, held the strands
    // into the back when the head dropped, so the bones swing 90 degrees on any length. Light points with Dampening
    // 0.05 stay calm in motion (0.02 bounced) and Friction 0.5 is what the tested tail had.
    private static readonly HairPhysicsPreset Ponytail = new(0.05f, 0.40f,
        new(0.02f, 0, 0.01f, 1, 90, Narrows: false), new(0.02f, 0, 0.004f, 0.25f, 90, Narrows: false), new(0.02f, 0, 0.004f, 0.2f, 180),
        Friction: 0.5f);

    // First values for a bun or topknot on a short upright chain (2026-12-10, not yet tested in game): weightless and pulled
    // back to the animated pose like vanilla tails (attract 0.05 / 0.025, gravity 0, dampening 0.15), so it springs upright
    // instead of falling to the edge of its cone. Narrow cones, as the bun's mesh tears beyond about 20 degrees of total swing
    // (measured in Blender: worst edge 1.41x at 8 degrees, 2.09x at 20).
    private static readonly HairPhysicsPreset Bun = new(0.15f, 0.05f,
        new(0.02f, 0, 0.002f, 0, 10, Narrows: false), new(0.02f, 0.05f, 0.002f, 0, 10, Narrows: false), new(0.02f, 0.025f, 0.002f, 0, 180));

    private static readonly string[] BackShapes = ["backhair_nplane", "hair_capsule_sako_l", "hair_capsule_sako_r"];
    private static readonly string[] LeftShapes = ["sidehair_nplane", "hair_sphere_kao_l", "sidehair_capsule_sako_l"];
    private static readonly string[] RightShapes = ["sidehair_nplane", "hair_sphere_kao_r", "sidehair_capsule_sako_r"];

    public static HairPhysicsPreset For(string kind) => kind switch
    {
        "bangs" => Bangs,
        "side" => Side,
        "back" => Back,
        "ponytail" => Ponytail,
        "bun" => Bun,
        _ => throw Unknown(kind),
    };

    /// <summary>The PhysicsGroup row: 3 for front hair, 23 for back hair (ponytails and buns too), 24 and 25 for left and right side hair.</summary>
    public static byte Group(string kind, bool left) => kind switch
    {
        "bangs" => 3,
        "back" or "ponytail" or "bun" => 23,
        "side" => left ? (byte)24 : (byte)25,
        _ => throw Unknown(kind),
    };

    /// <summary>The donor shapes a kind collides with, in vanilla's order; front hair and buns collide with none.</summary>
    public static IReadOnlyList<string> Shapes(string kind, bool left) => kind switch
    {
        "bangs" or "bun" => [],
        "back" or "ponytail" => BackShapes,
        "side" => left ? LeftShapes : RightShapes,
        _ => throw Unknown(kind),
    };

    public static string DonorPath(int genderRace) => HairPhysicsBuilder.PhysicsPath(genderRace, DonorSkeletonId);

    private static ArgumentException Unknown(string kind) => new($"\"{kind}\" isn't a hair chain kind.", nameof(kind));
}
