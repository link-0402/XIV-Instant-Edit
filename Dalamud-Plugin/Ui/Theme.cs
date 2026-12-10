using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace InstantEdit.Ui;

/// <summary>
/// The plugin's design tokens: every colour and size the windows use. The generic colours come from
/// LinkUi's palette, so they are only valid inside a draw; the colours only Instant Edit uses (kinds,
/// texture roles, tracks, layers, sources and states) stay here. Sizes go through Dalamud's global
/// scale so the UI follows the user's font scaling.
/// </summary>
internal static class Theme
{
    private static LinkUi.Palette P => LinkUi.Theme.Current.Palette;

    // Text
    public static Vector4 Accent => P.Accent;
    public static Vector4 Label => P.Muted;
    public static Vector4 Text => P.Text;
    public static Vector4 Muted => P.Muted;
    public static Vector4 Hint => P.Hint;
    public static Vector4 Faint => P.Hint;
    public static Vector4 Inactive => P.Disabled;

    // Meaning
    public static Vector4 Success => P.Success;
    public static Vector4 Warning => P.Warning;
    public static Vector4 Error => P.Error;
    public static Vector4 Info => P.Info;
    public static Vector4 Good => P.Success;
    public static Vector4 Warn => P.Warning;
    public static Vector4 Bad => P.Error;
    /// <summary> Ties, connectors and pins between physics points, on the character and in the Physics window. </summary>
    public static readonly Vector4 Link = new(.70f, .55f, .96f, 1);
    public static readonly Vector4 Highlight = new(1f, .82f, .35f, 1);
    public static readonly Vector4 Important = new(1f, .52f, .38f, 1);

    // Sources and states
    public static readonly Vector4 ModSource = new(.3f, .9f, .35f, 1);
    public static readonly Vector4 GameSource = new(.45f, .7f, .95f, 1);
    public static readonly Vector4 Online = new(.3f, .78f, .5f, 1);
    public static readonly Vector4 Mismatch = new(1f, .65f, .1f, 1);
    public static readonly Vector4 Offline = new(.9f, .45f, .32f, 1);
    public static readonly Vector4 Paused = new(.95f, .78f, .35f, 1);
    public static readonly Vector4 Watching = new(.65f, .83f, .7f, 1);
    public static readonly Vector4 Conflict = new(1f, .45f, .35f, 1);

    // Resource kinds and texture roles: row glyphs, faint row tints and the kind chips' swatches.
    // Normal maps take the lavender they look like; other textures stay neutral.
    public static readonly Vector4 ModelKind = new(.36f, .80f, .84f, 1);
    public static readonly Vector4 MaterialKind = new(.90f, .52f, .88f, 1);
    public static readonly Vector4 AnimationKind = new(.98f, .84f, .42f, 1);
    public static readonly Vector4 BaseTexture = new(1f, .66f, .40f, 1);
    public static readonly Vector4 NormalTexture = new(.58f, .62f, 1f, 1);
    public static readonly Vector4 MaskTexture = new(.76f, .88f, .40f, 1);
    public static readonly Vector4 IndexTexture = new(1f, .50f, .60f, 1);
    public static readonly Vector4 OtherTexture = new(.66f, .70f, .78f, 1);

    /// <summary> Opacity of a row's tint: enough to tell neighbouring rows apart, not to compete with their text. </summary>
    public const float KindTintAlpha = .10f;

    /// <summary> The resource tree's guide lines between a row and its children. </summary>
    public static readonly Vector4 TreeLine = new(.42f, .45f, .53f, 1);

    public static Vector4 TextureRoleColour(TextureRole role)
        => role switch
        {
            TextureRole.Base => BaseTexture,
            TextureRole.Normal => NormalTexture,
            TextureRole.Mask => MaskTexture,
            TextureRole.Index => IndexTexture,
            _ => OtherTexture,
        };

    // Surfaces
    public static Vector4 PanelBg => P.Panel;
    /// <summary> A neutral overlay that lifts alternate rows on any grey. </summary>
    public static Vector4 RowAlt => new(1, 1, 1, .035f);
    public static Vector4 Selection => P.Selection;
    public static Vector4 SuccessBg => P.SuccessTint;
    public static Vector4 WarningBg => P.WarningTint;
    public static Vector4 ErrorBg => P.ErrorTint;
    public static Vector4 InfoBg => P.InfoTint;

    /// <summary>Subtle fill behind the status bar and panel headers.</summary>
    public static readonly Vector4 Band = new(1f, 1f, 1f, 0.04f);

    /// <summary>Row highlight for the object the inspector is showing.</summary>
    public static Vector4 Focus => Accent with { W = 0.22f };

    /// <summary>A tile at rest, hovered, and selected.</summary>
    public static readonly Vector4 Tile = new(1f, 1f, 1f, 0.035f);
    public static readonly Vector4 TileHovered = new(1f, 1f, 1f, 0.075f);
    public static Vector4 TileSelected => Accent with { W = 0.20f };
    public static readonly Vector4 TileBorder = new(1f, 1f, 1f, 0.07f);

    // Timeline lanes reuse the kind palette: the motion keeps the animation colour.
    public static readonly Vector4 TrackMotion = AnimationKind;
    public static readonly Vector4 TrackExpression = MaterialKind;
    public static readonly Vector4 TrackLipSync = IndexTexture;
    public static readonly Vector4 TrackSound = ModelKind;
    public static readonly Vector4 TrackEffect = NormalTexture;
    public static readonly Vector4 TrackProp = MaskTexture;
    public static readonly Vector4 TrackOther = OtherTexture;

    /// <summary> Bone layer kinds past the kind palette: a repeat, a balance, a copy motion, an expression mix and a penetration. </summary>
    public static readonly Vector4 RepeatLayer = new(.70f, .52f, 1f, 1);
    public static readonly Vector4 BalanceLayer = new(.95f, .70f, .45f, 1);
    public static readonly Vector4 CopyMotionLayer = new(.45f, .85f, .80f, 1);
    public static readonly Vector4 ExpressionLayer = new(.96f, .57f, .72f, 1);
    public static readonly Vector4 PenetrationLayer = new(.86f, .38f, .52f, 1);
    public static readonly Vector4 MouthLayer = new(.98f, .48f, .40f, 1);
    public static readonly Vector4 ImpactLayer = new(.98f, .84f, .36f, 1);
    public static readonly Vector4 JiggleLayer = new(.66f, .86f, .36f, 1);
    public static readonly Vector4 TailLayer = new(.84f, .60f, .36f, 1);
    /// <summary> Offset and idle layers: their own colours, so the layer palette doesn't move with LinkUi's. </summary>
    public static readonly Vector4 OffsetLayer = new(.45f, .7f, .95f, 1);
    public static readonly Vector4 IdleLayer = new(.35f, .85f, .55f, 1);

    /// <summary> The timeline's current frame: its line and the marker on the ruler. </summary>
    public static Vector4 Playhead => Accent;

    /// <summary> The Timeline's Preview button once a preview was built for the open clip. </summary>
    public static readonly Vector4 PreviewBuilt = RepeatLayer;

    /// <summary> The line a timeline drag sticks to. </summary>
    public static Vector4 SnapGuide => Info;

    /// <summary> Shade over the part of a timeline past its end, where nothing plays. </summary>
    public static readonly Vector4 PastEnd = new(0, 0, 0, .38f);

    public static float Scale => ImGuiHelpers.GlobalScale;
    public static float Scaled(float value) => value * ImGuiHelpers.GlobalScale;
    public static Vector2 Scaled(float x, float y) => ImGuiHelpers.ScaledVector2(x, y);

    /// <summary>Scales a 100%-authored pixel size by the user's global UI scale.</summary>
    public static float S(float px) => px * ImGuiHelpers.GlobalScale;

    /// <summary>The user's tile size setting, applied on top of the UI scale (set from the config each frame).</summary>
    public static float TileScale { get; set; } = 1f;

    /// <summary>Scales a tile dimension by the UI scale and the tile size setting.</summary>
    public static float T(float px) => S(px * TileScale);

    /// <summary> Horizontal gap between related controls. </summary>
    public static float Gap => Scaled(6);

    /// <summary> Width of the small expand/collapse arrow button in the resource tree. </summary>
    public static float ArrowWidth => Scaled(22);

    /// <summary> Indent per tree level. </summary>
    public static float TreeIndent => Scaled(18);

    /// <summary> Square icon size that matches a text row. </summary>
    public static float IconSize => ImGui.GetFrameHeight();

    /// <summary> Thumbnail edge used by session cards and hover previews. </summary>
    public static float ThumbSize => Scaled(64);

    /// <summary>Side length of a texture thumbnail in the material inspector.</summary>
    public static float TileThumbSize => S(40);

    /// <summary>Width of the label gutter in label/field rows.</summary>
    public static float LabelWidth => S(112);

    /// <summary>Width of the item browser on first use.</summary>
    public const float DefaultBrowserWidth = 300;

    /// <summary>Width of the inspector on first use.</summary>
    public const float DefaultInspectorWidth = 460;

    /// <summary>Width of the contents pane on first use.</summary>
    public const float DefaultContentsWidth = 330;

    public const float MinPaneWidth = 180;

    /// <summary>Thickness of the draggable splitter between regions.</summary>
    public static float SplitterWidth => S(6);

    /// <summary>Corner rounding of tiles.</summary>
    public static float TileRounding => S(6);

    /// <summary> Accent, background and glyph for a banner or status line of the given severity. </summary>
    public static (Vector4 Accent, Vector4 Background, string Icon) Severity(FeedbackSeverity severity)
        => severity switch
        {
            FeedbackSeverity.Warning => (Warning, WarningBg, "⚠"),
            FeedbackSeverity.Error => (Error, ErrorBg, "✕"),
            FeedbackSeverity.Info => (Info, InfoBg, "i"),
            _ => (Success, SuccessBg, "✓"),
        };

    /// <summary> A colour with its alpha replaced, for tinted fills behind text. </summary>
    public static Vector4 WithAlpha(Vector4 colour, float alpha) => new(colour.X, colour.Y, colour.Z, alpha);
}
