using System.Globalization;

namespace InstantEdit.Services.Physics;

/// <summary> Which level of the physics file hierarchy is currently selected in the Physics window. </summary>
internal enum PhysicsFocusKind
{
    None,
    Area,
    Chain,
    Point,
    Shape,
}

/// <summary>
/// Single unified selection for the Physics window: an area, a chain inside an area, a point inside a
/// chain (with an optional link row clicked on the character), or a collision shape.
/// </summary>
internal sealed record PhysicsFocus(
    PhysicsFocusKind Kind,
    int Area = -1,
    int Chain = -1,
    int Node = -1,
    string? Shape = null,
    PhysicsLink? Row = null)
{
    public static readonly PhysicsFocus Empty = new(PhysicsFocusKind.None);

    public static PhysicsFocus ForArea(int area) => new(PhysicsFocusKind.Area, Area: area);

    public static PhysicsFocus ForChain(int area, int chain) => new(PhysicsFocusKind.Chain, Area: area, Chain: chain);

    public static PhysicsFocus ForPoint(PhysicsPoint point, PhysicsLink? row = null)
        => new(PhysicsFocusKind.Point, Area: point.Simulator, Chain: point.Chain, Node: point.Node, Row: row);

    public static PhysicsFocus ForShape(string name) => new(PhysicsFocusKind.Shape, Shape: name);

    public PhysicsPoint? Point => Kind == PhysicsFocusKind.Point ? new PhysicsPoint(Area, Chain, Node) : null;
}

/// <summary>
/// What the sticky header at the top of the Physics inspector shows: what is selected, its plain title
/// and raw subtitle, a plain-English summary of what edits affect, and whether L/R mirroring applies.
/// </summary>
internal sealed record PhysicsScopeInfo(
    string KindLabel,
    string Title,
    string Subtitle,
    string Affects,
    bool CanMirror,
    bool MirrorActive,
    bool Excluded);

/// <summary> Value range of one slider knob across multiple targeted chains. </summary>
internal readonly record struct PhysicsKnobRange(float First, float Min, float Max, bool Varies, int Count);

/// <summary>
/// Pure, Dalamud-free navigation, plain naming, target resolution, and scope description for the
/// Physics window. Tested directly in <c>Tests/ExportContextRegression</c>.
/// </summary>
internal static class PhysicsNavigation
{
    private const float VaryEpsilon = 1e-4f;

    /// <summary> Initial focus when opening a file: first area, else first shape, else empty. </summary>
    public static PhysicsFocus Default(PhybFile file)
    {
        if (file.Simulators.Count > 0)
            return PhysicsFocus.ForArea(0);
        var firstShape = file.Collision.Names.FirstOrDefault()?.Text;
        return firstShape is { Length: > 0 } ? PhysicsFocus.ForShape(firstShape) : PhysicsFocus.Empty;
    }

    /// <summary> Converts an overlay hit selection into a unified focus. </summary>
    public static PhysicsFocus FromSelection(PhysicsSelection selection)
    {
        if (selection.Point is { } point)
            return PhysicsFocus.ForPoint(point, selection.Row);
        if (selection.Shape is { Length: > 0 } shape)
            return PhysicsFocus.ForShape(shape);
        return PhysicsFocus.Empty;
    }

    /// <summary> Converts a unified focus back to a legacy <see cref="PhysicsSelection"/> when a point or shape is focused. </summary>
    public static PhysicsSelection? ToSelection(PhysicsFocus focus) => focus.Kind switch
    {
        PhysicsFocusKind.Point => new PhysicsSelection(new PhysicsPoint(focus.Area, focus.Chain, focus.Node), null, focus.Row),
        PhysicsFocusKind.Shape when focus.Shape is { Length: > 0 } => new PhysicsSelection(null, focus.Shape, null),
        _ => null,
    };

    /// <summary>
    /// Keeps a focus valid after edits, undo, or deletions by falling back cleanly up the hierarchy
    /// (Point -> Chain -> Area -> first Area / Shape -> Empty).
    /// </summary>
    public static PhysicsFocus Validate(PhybFile file, PhysicsFocus focus)
    {
        switch (focus.Kind)
        {
            case PhysicsFocusKind.Area:
                if (focus.Area >= 0 && focus.Area < file.Simulators.Count)
                    return focus;
                return Default(file);

            case PhysicsFocusKind.Chain:
                if (focus.Area >= 0 && focus.Area < file.Simulators.Count)
                {
                    if (focus.Chain >= 0 && focus.Chain < file.Simulators[focus.Area].Chains.Count)
                        return focus;
                    return PhysicsFocus.ForArea(focus.Area);
                }
                return Default(file);

            case PhysicsFocusKind.Point:
                if (focus.Point is { } point && PhysicsLinks.Exists(file, point))
                {
                    if (focus.Row is { } row && !PhysicsLinks.Ends(file, row).Contains(point))
                        return focus with { Row = null };
                    return focus;
                }
                if (focus.Area >= 0 && focus.Area < file.Simulators.Count)
                {
                    if (focus.Chain >= 0 && focus.Chain < file.Simulators[focus.Area].Chains.Count)
                        return PhysicsFocus.ForChain(focus.Area, focus.Chain);
                    return PhysicsFocus.ForArea(focus.Area);
                }
                return Default(file);

            case PhysicsFocusKind.Shape:
                if (focus.Shape is { Length: > 0 } name && file.Collision.Names.Any(existing => existing.Text == name))
                    return focus;
                var fallbackShape = file.Collision.Names.FirstOrDefault()?.Text;
                return fallbackShape is { Length: > 0 } ? PhysicsFocus.ForShape(fallbackShape) : Default(file);

            default:
                return Default(file);
        }
    }

    /// <summary>
    /// Whether L/R mirroring has a twin to act on for <paramref name="focus"/>:
    /// on a Chain or Point, when its mirror exists; on an Area, only when a chain mirrors into a different area
    /// (such as separate left/right front-hair areas).
    /// </summary>
    public static bool CanMirror(PhybFile file, PhysicsFocus focus) => focus.Kind switch
    {
        PhysicsFocusKind.Chain when ValidChain(file, focus.Area, focus.Chain)
            => PhysicsAreas.MirrorChain(file, focus.Area, focus.Chain) is { } m && ValidChain(file, m.Simulator, m.Chain),
        PhysicsFocusKind.Point when focus.Point is { } p
            => PhysicsLinks.Twin(file, p) is not null,
        PhysicsFocusKind.Area when focus.Area >= 0 && focus.Area < file.Simulators.Count
            => Enumerable.Range(0, file.Simulators[focus.Area].Chains.Count)
                .Any(c => PhysicsAreas.MirrorChain(file, focus.Area, c) is { } m && m.Simulator != focus.Area && ValidChain(file, m.Simulator, m.Chain)),
        _ => false,
    };

    /// <summary>
    /// The chains an edit at <paramref name="focus"/> writes to. On an Area: all movable chains in that area
    /// (plus cross-area mirrors when <paramref name="mirrorSides"/> is on). On a Chain or Point: that chain
    /// (plus its mirror chain when <paramref name="mirrorSides"/> is on).
    /// </summary>
    public static List<(int Simulator, int Chain)> Targets(PhybFile file, PhysicsFocus focus, bool mirrorSides)
    {
        var result = new List<(int Simulator, int Chain)>();
        void Add(int s, int c)
        {
            if (ValidChain(file, s, c) && !result.Contains((s, c)))
                result.Add((s, c));
        }
        switch (focus.Kind)
        {
            case PhysicsFocusKind.Area when focus.Area >= 0 && focus.Area < file.Simulators.Count:
                var count = file.Simulators[focus.Area].Chains.Count;
                for (var c = 0; c < count; c++)
                {
                    Add(focus.Area, c);
                    if (mirrorSides && PhysicsAreas.MirrorChain(file, focus.Area, c) is { } m)
                        Add(m.Simulator, m.Chain);
                }
                break;
            case PhysicsFocusKind.Chain:
            case PhysicsFocusKind.Point:
                Add(focus.Area, focus.Chain);
                if (mirrorSides && PhysicsAreas.MirrorChain(file, focus.Area, focus.Chain) is { } mirror)
                    Add(mirror.Simulator, mirror.Chain);
                break;
        }
        return result;
    }

    /// <summary>
    /// The sibling chains of the selected chain's area that are not among <paramref name="activeTargets"/>,
    /// drawn faint in the 3D overlay so the selected chain stands out clearly in context.
    /// </summary>
    public static List<(int Simulator, int Chain)> SiblingChains(PhybFile file, PhysicsFocus focus, IReadOnlyList<(int Simulator, int Chain)> activeTargets)
    {
        var result = new List<(int Simulator, int Chain)>();
        if (focus.Kind is not (PhysicsFocusKind.Chain or PhysicsFocusKind.Point) || focus.Area < 0 || focus.Area >= file.Simulators.Count)
            return result;
        var area = file.Simulators[focus.Area];
        if (area.Excluded)
            return result;
        for (var c = 0; c < area.Chains.Count; c++)
            if (area.Chains[c].Nodes.Count >= 2 && !activeTargets.Contains((focus.Area, c)))
                result.Add((focus.Area, c));
        return result;
    }

    /// <summary> The point(s) highlighted with a selection ring on the character: the selected point and its twin when mirrored. </summary>
    public static List<PhysicsPoint> SelectedPoints(PhybFile file, PhysicsFocus focus, bool mirrorSides)
    {
        var points = new List<PhysicsPoint>();
        if (focus.Point is not { } point || !PhysicsLinks.Exists(file, point))
            return points;
        points.Add(point);
        if (mirrorSides && PhysicsLinks.Twin(file, point) is { } twin && twin != point)
            points.Add(twin);
        return points;
    }

    /// <summary> Measures a knob's value range across <paramref name="targets"/> so multi-chain sliders can flag differing values. </summary>
    public static PhysicsKnobRange KnobRange(PhybFile file, IReadOnlyList<(int Simulator, int Chain)> targets, PhysicsKnob knob)
    {
        float? first = null;
        var min = float.MaxValue;
        var max = float.MinValue;
        var count = 0;
        foreach (var (s, c) in targets)
        {
            if (s < 0 || s >= file.Simulators.Count)
                continue;
            if (PhysicsKnobs.Read(file.Simulators[s], c, knob) is not { } value || !float.IsFinite(value))
                continue;
            first ??= value;
            if (value < min) min = value;
            if (value > max) max = value;
            count++;
        }
        if (first is not { } f)
            return new PhysicsKnobRange(0, 0, 0, false, 0);
        return new PhysicsKnobRange(f, min, max, count > 1 && max - min > VaryEpsilon, count);
    }

    /// <summary> Builds the sticky header and "Affects" scope summary for <paramref name="focus"/>. </summary>
    public static PhysicsScopeInfo DescribeScope(PhybFile file, PhysicsFocus focus, bool mirrorSides, PhysicsSkeleton? skeleton)
    {
        var areaLabels = PhysicsAreas.Labels(file);
        var canMirror = CanMirror(file, focus);
        var mirrorActive = canMirror && mirrorSides;

        switch (focus.Kind)
        {
            case PhysicsFocusKind.Area when focus.Area >= 0 && focus.Area < file.Simulators.Count:
            {
                var sim = file.Simulators[focus.Area];
                var title = areaLabels[focus.Area];
                var chains = ChainLabels(sim);
                var movable = Enumerable.Range(0, sim.Chains.Count).Where(c => sim.Chains[c].Nodes.Count >= 2).ToList();
                var subtitle = $"{sim.Chains.Count} chain{(sim.Chains.Count == 1 ? "" : "s")}";
                string affects;
                if (movable.Count == 0)
                    affects = "No movable chains in this area";
                else if (mirrorActive)
                {
                    var mirrorAreas = Targets(file, focus, true).Select(t => t.Simulator).Distinct().Select(s => areaLabels[s]).ToList();
                    affects = $"Affects {string.Join(" and ", mirrorAreas)} (mirrored)";
                }
                else if (movable.Count == 1)
                    affects = $"Affects {chains[movable[0]]}";
                else if (movable.Count <= 3)
                    affects = $"Affects all {movable.Count} chains ({string.Join(", ", movable.Select(c => chains[c]))})";
                else
                    affects = $"Affects all {movable.Count} chains in {title}";
                return new PhysicsScopeInfo("Area", title, subtitle, affects, canMirror, mirrorActive, sim.Excluded);
            }

            case PhysicsFocusKind.Chain when ValidChainAnyLength(file, focus.Area, focus.Chain):
            {
                var sim = file.Simulators[focus.Area];
                var chain = sim.Chains[focus.Chain];
                var labels = ChainLabels(sim);
                var title = labels[focus.Chain];
                var rootBone = chain.Nodes.Count > 0 ? chain.Nodes[0].Bone.Text : string.Empty;
                var subtitle = rootBone.Length > 0 ? $"{rootBone} · {chain.Nodes.Count} points" : $"{chain.Nodes.Count} points";
                string affects;
                if (mirrorActive && PhysicsAreas.MirrorChain(file, focus.Area, focus.Chain) is { } mirror)
                {
                    var mirrorLabel = ChainLabels(file.Simulators[mirror.Simulator])[mirror.Chain];
                    affects = $"Affects {title} and {mirrorLabel} (mirrored)";
                }
                else
                    affects = $"Affects {title} only";
                return new PhysicsScopeInfo("Chain", title, subtitle, affects, canMirror, mirrorActive, sim.Excluded);
            }

            case PhysicsFocusKind.Point when focus.Point is { } point && PhysicsLinks.Exists(file, point):
            {
                var sim = file.Simulators[point.Simulator];
                var chain = sim.Chains[point.Chain];
                var chainName = ChainLabels(sim)[point.Chain];
                var pointName = PointLabel(chain, point.Node);
                var bone = chain.Nodes[point.Node].Bone.Text;
                var pos = $"Point {point.Node + 1} of {chain.Nodes.Count}";
                var subtitle = bone.Length > 0 ? $"{bone} · {pos}" : pos;
                string affects;
                if (mirrorActive && PhysicsLinks.Twin(file, point) is { } twin)
                {
                    var twinChain = ChainLabels(file.Simulators[twin.Simulator])[twin.Chain];
                    affects = $"Affects {pointName} on {chainName} and {twinChain} (mirrored)";
                }
                else
                    affects = $"Affects {pointName} on {chainName} only";
                return new PhysicsScopeInfo(point.Node == 0 ? "Root" : "Point", pointName, subtitle, affects, canMirror, mirrorActive, sim.Excluded);
            }

            case PhysicsFocusKind.Shape when focus.Shape is { Length: > 0 } shapeName:
            {
                var collision = file.Collision;
                var capsule = collision.Capsules.FirstOrDefault(s => s.Name.Text == shapeName);
                var sphere = collision.Spheres.FirstOrDefault(s => s.Name.Text == shapeName);
                var kind = capsule != null ? "Capsule" : sphere != null ? "Sphere" : "Shape";
                var title = ShapeDisplayName(collision, shapeName, skeleton);
                var subtitle = capsule != null
                    ? $"{shapeName} · {BonePlainName(capsule.StartBone.Text)} to {BonePlainName(capsule.EndBone.Text)}"
                    : sphere != null
                        ? $"{shapeName} · on {BonePlainName(sphere.Bone.Text)}"
                        : shapeName;
                var users = ShapeUsers(file, shapeName);
                var affects = users.Count == 0
                    ? "Not used by any active area"
                    : $"Collides with {string.Join(", ", users)}";
                return new PhysicsScopeInfo(kind, title, subtitle, affects, false, false, false);
            }

            default:
                return new PhysicsScopeInfo("", "Nothing selected", "", "Pick an area, chain, point or shape from the outline", false, false, false);
        }
    }

    // ---- Plain human-readable names (raw IDs stay in subtitles and tooltips) ----

    /// <summary> Distinct plain labels for every chain of a simulator, numbered when two chains share a name. </summary>
    public static IReadOnlyList<string> ChainLabels(PhybSimulator simulator)
    {
        var raw = new List<string>(simulator.Chains.Count);
        for (var c = 0; c < simulator.Chains.Count; c++)
            raw.Add(ChainPlainName(simulator.Chains[c], c));
        return Disambiguate(raw);
    }

    /// <summary> Plain name for a single chain from its root bone (e.g. "Left breast", "Front skirt, left", "Hair strand 1"). </summary>
    public static string ChainPlainName(PhybChain chain, int index)
    {
        if (chain.Nodes.Count == 0 || chain.Nodes[0].Bone.IsEmpty)
            return $"Chain {index + 1}";
        return BonePlainName(chain.Nodes[0].Bone.Text);
    }

    /// <summary> Plain name for a point along a chain: "Root", "Tip", "Point N", or "Extra point" past the tip. </summary>
    public static string PointLabel(PhybChain chain, int node)
    {
        if (node == 0)
            return "Root";
        var tip = PhysicsKnobs.TipIndex(chain);
        if (node == tip)
            return "Tip";
        if (node > tip)
            return chain.Nodes[node].Bone.IsEmpty ? $"Extra point {node - tip}" : $"Extra ({BonePlainName(chain.Nodes[node].Bone.Text)})";
        return $"Point {node + 1}";
    }

    /// <summary> Plain name for a bone without its raw ID: "Left breast", "Front skirt, left", "Left forearm". </summary>
    public static string BonePlainName(string bone)
    {
        if (string.IsNullOrEmpty(bone))
            return "Unnamed";
        if (bone.StartsWith("j_sk_", StringComparison.Ordinal))
            return SkirtBoneName(bone);
        if (bone.StartsWith("j_ex_hair_", StringComparison.Ordinal))
            return CustomHairBoneName(bone);
        if (bone.StartsWith("j_ex_earring_", StringComparison.Ordinal))
            return SidedPrefix(bone, "Earring");
        if (bone.StartsWith("n_sippo_", StringComparison.Ordinal))
            return "Tail";
        if (bone.StartsWith("iv_ochinko_", StringComparison.Ordinal))
            return "Penis";
        if (bone.StartsWith("iv_funyachin_phy_", StringComparison.Ordinal))
            return "Penis (flaccid)";
        if (bone is "iv_kougan_l" or "iv_kintama_phys_l")
            return "Left testicle";
        if (bone is "iv_kougan_r" or "iv_kintama_phys_r")
            return "Right testicle";
        if (bone == "iv_kuritto")
            return "Clitoris";
        if (bone == "j_kami_a")
            return "Back hair";
        if (bone == "j_kami_b")
            return "Lower back hair";
        if (bone == "j_kami_f_l")
            return "Front hair, left";
        if (bone == "j_kami_f_r")
            return "Front hair, right";
        if (bone is "n_ear_a_l" or "n_ear_b_l")
            return "Left earring";
        if (bone is "n_ear_a_r" or "n_ear_b_r")
            return "Right earring";
        if (bone.StartsWith("j_ex_h", StringComparison.Ordinal))
            return HairExBoneName(bone);

        var sided = PhysicsShapeNames.Sided(bone);
        return sided.Length == 0 ? bone : char.ToUpperInvariant(sided[0]) + sided[1..];
    }

    /// <summary> Plain display name for a collision shape without appending its raw ID (raw ID goes in tooltip/subtitle). </summary>
    public static string ShapeDisplayName(PhybCollision collision, string name, PhysicsSkeleton? skeleton)
        => PhysicsShapeNames.Part(collision, name, skeleton) is { Length: > 0 } part ? part : name;

    /// <summary> Distinct plain display names for a list of collision shape names, numbered when duplicates exist. </summary>
    public static IReadOnlyDictionary<string, string> ShapeDisplayNames(PhybCollision collision, IReadOnlyList<string> names, PhysicsSkeleton? skeleton)
    {
        var raw = names.Select(name => ShapeDisplayName(collision, name, skeleton)).ToList();
        var unique = Disambiguate(raw);
        var map = new Dictionary<string, string>(names.Count, StringComparer.Ordinal);
        for (var i = 0; i < names.Count; i++)
            map[names[i]] = unique[i];
        return map;
    }

    /// <summary> Active areas that reference <paramref name="shapeName"/>. </summary>
    public static IReadOnlyList<string> ShapeUsers(PhybFile file, string shapeName)
    {
        var labels = PhysicsAreas.Labels(file);
        var users = new List<string>();
        for (var s = 0; s < file.Simulators.Count; s++)
        {
            var sim = file.Simulators[s];
            if (sim.Excluded)
                continue;
            if (UsesShape(sim, shapeName))
                users.Add(labels[s]);
        }
        return users;
    }

    /// <summary> Whether any active or inactive simulator references <paramref name="shapeName"/>. </summary>
    public static bool AnyAreaUsesShape(PhybFile file, string shapeName)
        => file.Simulators.Any(sim => UsesShape(sim, shapeName));

    /// <summary> Mirror shape name if one exists in the file (e.g. "asi_l_a" <-> "asi_r_a" or "arm_l" <-> "arm_r"). </summary>
    public static string? MirrorShape(PhybCollision collision, string name)
    {
        var names = collision.Names.Select(n => n.Text).ToHashSet(StringComparer.Ordinal);
        if (PhysicsAreas.Mirror(name) is { } endMirror && names.Contains(endMirror))
            return endMirror;
        var swapped = SwapMiddleSide(name);
        return swapped != null && names.Contains(swapped) ? swapped : null;
    }

    private static string? SwapMiddleSide(string name)
    {
        if (name.Contains("_l_", StringComparison.Ordinal))
            return name.Replace("_l_", "_r_", StringComparison.Ordinal);
        if (name.Contains("_r_", StringComparison.Ordinal))
            return name.Replace("_r_", "_l_", StringComparison.Ordinal);
        return null;
    }

    private static bool UsesShape(PhybSimulator simulator, string name)
        => simulator.Collisions.Concat(simulator.CollisionConnectors).Concat(simulator.Chains.SelectMany(c => c.Collisions)).Any(r => r.Name.Text == name) ||
           simulator.PostAlignments.Any(a => a.CollisionName.Text == name);

    private static string SkirtBoneName(string bone)
    {
        var parts = bone.Split('_');
        var region = parts.Length >= 3 ? parts[2] switch
        {
            "f" => "Front skirt",
            "s" => "Side skirt",
            "b" => "Back skirt",
            _ => "Skirt",
        } : "Skirt";
        return SidedSuffix(bone, region);
    }

    private static string CustomHairBoneName(string bone)
    {
        // j_ex_hair_01_a / j_ex_hair_01_a_l
        var parts = bone.Split('_', StringSplitOptions.RemoveEmptyEntries);
        var label = parts.Length >= 4 && int.TryParse(parts[3], CultureInfo.InvariantCulture, out var num)
            ? $"Hair strand {num}"
            : "Hair strand";
        return SidedSuffix(bone, label);
    }

    private static string HairExBoneName(string bone)
    {
        // e.g. j_ex_h0138_ke_f, j_ex_h0138_ke_l, j_ex_h0138_ke_r, j_ex_h0138_ke_b
        var parts = bone.Split('_', StringSplitOptions.RemoveEmptyEntries);
        var tail = parts.Length > 0 ? parts[^1] : "";
        return tail switch
        {
            "f" => "Front hair",
            "b" => "Back hair",
            "l" => "Left hair",
            "r" => "Right hair",
            "s" => "Side hair",
            _ => SidedSuffix(bone, "Hair strand"),
        };
    }

    private static string SidedPrefix(string bone, string stem) => bone.EndsWith("_l", StringComparison.Ordinal) ? $"Left {stem.ToLowerInvariant()}"
        : bone.EndsWith("_r", StringComparison.Ordinal) ? $"Right {stem.ToLowerInvariant()}" : stem;

    private static string SidedSuffix(string bone, string stem) => bone.EndsWith("_l", StringComparison.Ordinal) ? $"{stem}, left"
        : bone.EndsWith("_r", StringComparison.Ordinal) ? $"{stem}, right" : stem;

    private static List<string> Disambiguate(List<string> labels)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var label in labels)
            counts[label] = counts.GetValueOrDefault(label) + 1;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new List<string>(labels.Count);
        foreach (var label in labels)
        {
            if (counts[label] <= 1)
            {
                result.Add(label);
                continue;
            }
            var n = seen[label] = seen.GetValueOrDefault(label) + 1;
            result.Add($"{label} ({n})");
        }
        return result;
    }

    private static bool ValidChain(PhybFile file, int s, int c)
        => s >= 0 && s < file.Simulators.Count && c >= 0 && c < file.Simulators[s].Chains.Count && file.Simulators[s].Chains[c].Nodes.Count >= 2;

    private static bool ValidChainAnyLength(PhybFile file, int s, int c)
        => s >= 0 && s < file.Simulators.Count && c >= 0 && c < file.Simulators[s].Chains.Count;
}
