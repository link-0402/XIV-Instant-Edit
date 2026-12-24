namespace InstantEdit.Services.TextureEditor;

/// <summary>
/// An adjustment's settings as values: how a project file keeps a card, and what two cards are compared by. A setting the
/// kind doesn't have is null. <see cref="Layer"/> is the overlay's place among the project's layers.
/// </summary>
internal sealed record LayerCard
{
    public required string Kind { get; init; }
    public bool Enabled { get; init; }
    public ChannelTarget? Target { get; init; }
    public Channel? To { get; init; }
    public Channel? From { get; init; }
    public float? Black { get; init; }
    public float? White { get; init; }
    public float? Gamma { get; init; }
    public float? Cut { get; init; }
    public float? Value { get; init; }
    public float? Hue { get; init; }
    public float? Saturation { get; init; }
    public float? Brightness { get; init; }
    public int? Layer { get; init; }
    public float? Opacity { get; init; }
    public OverlayBlend? Blend { get; init; }
    public OverlayMirror? Mirror { get; init; }
    public ChannelMask? Paints { get; init; }
    public bool? NormalMap { get; init; }
    public bool? MirrorShared { get; init; }

    /// <param name="layer">An overlay's place among the project's layers.</param>
    public static LayerCard Of(TextureAdjustment adjustment, Func<OverlayLayer, int> layer) => adjustment switch
    {
        LevelsAdjustment a => new() { Kind = "levels", Enabled = a.Enabled, Target = a.Target, Black = a.Black, White = a.White, Gamma = a.Gamma },
        ThresholdAdjustment a => new() { Kind = "threshold", Enabled = a.Enabled, Target = a.Target, Cut = a.Cut },
        InvertAdjustment a => new() { Kind = "invert", Enabled = a.Enabled, Target = a.Target },
        FillAdjustment a => new() { Kind = "fill", Enabled = a.Enabled, Target = a.Target, Value = a.Value },
        CopyChannelAdjustment a => new() { Kind = "copy-channel", Enabled = a.Enabled, To = a.Target, From = a.Source },
        HueSaturationAdjustment a => new() { Kind = "hue", Enabled = a.Enabled, Hue = a.Hue, Saturation = a.Saturation, Brightness = a.Brightness },
        OverlayAdjustment a => new()
        {
            Kind = "overlay", Enabled = a.Enabled, Layer = layer(a.Layer), Opacity = a.Opacity, Blend = a.Blend, Mirror = a.Mirror, Paints = a.Paints,
            NormalMap = a.NormalMap, MirrorShared = a.MirrorShared,
        },
        _ => throw new InvalidOperationException($"Unknown adjustment {adjustment.GetType().Name}."),
    };

    /// <summary> The adjustment again; an <see cref="InvalidDataException"/> when a setting is missing or the kind is unknown. </summary>
    public TextureAdjustment ToAdjustment(IReadOnlyList<OverlayLayer> layers) => Kind switch
    {
        "levels" => new LevelsAdjustment { Enabled = Enabled, Target = Need(Target), Black = Need(Black), White = Need(White), Gamma = Need(Gamma) },
        "threshold" => new ThresholdAdjustment { Enabled = Enabled, Target = Need(Target), Cut = Need(Cut) },
        "invert" => new InvertAdjustment { Enabled = Enabled, Target = Need(Target) },
        "fill" => new FillAdjustment { Enabled = Enabled, Target = Need(Target), Value = Need(Value) },
        "copy-channel" => new CopyChannelAdjustment { Enabled = Enabled, Target = Need(To), Source = Need(From) },
        "hue" => new HueSaturationAdjustment { Enabled = Enabled, Hue = Need(Hue), Saturation = Need(Saturation), Brightness = Need(Brightness) },
        "overlay" when Need(Layer) is var index && index >= 0 && index < layers.Count => new OverlayAdjustment(layers[index])
        {
            Enabled = Enabled, Opacity = Need(Opacity), Blend = Need(Blend), Mirror = Need(Mirror), Paints = Need(Paints), NormalMap = Need(NormalMap),
            MirrorShared = Need(MirrorShared),
        },
        _ => throw new InvalidDataException($"The project has an adjustment this version doesn't know ({Kind})."),
    };

    /// <summary>
    /// Whether two stacks hold the same cards with the same settings, over the same overlay layers. What the model says about the texture
    /// counts only where an overlay shows it: it isn't an edit.
    /// </summary>
    public static bool Same(IReadOnlyList<TextureAdjustment> a, IReadOnlyList<TextureAdjustment> b)
        => a.Count == b.Count && a.Zip(b).All(pair => (pair.First as OverlayAdjustment)?.Layer == (pair.Second as OverlayAdjustment)?.Layer
                                                      && Compared(pair.First) == Compared(pair.Second));

    private static LayerCard Compared(TextureAdjustment adjustment)
    {
        var card = Of(adjustment, _ => 0);
        if (adjustment is not OverlayAdjustment overlay)
            return card;
        return card with
        {
            MirrorShared = overlay.Mirror == OverlayMirror.Off ? null : card.MirrorShared,
            // It turns the red of a mirrored copy.
            NormalMap = overlay.ShownMirror == OverlayMirror.Off || (overlay.Paints & ChannelMask.R) == 0 ? null : card.NormalMap,
        };
    }

    private T Need<T>(T? value) where T : struct => value ?? throw new InvalidDataException($"A setting of the project's {Kind} adjustment is missing.");
}
