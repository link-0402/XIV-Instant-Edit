using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Painter;
using InstantEdit.Services.TextureEditor;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Ui.TextureEditing;

/// <summary> The Adjustments panel: one card per step of the stack, in order, the Add menu, and the live update its edits start. </summary>
internal sealed partial class TextureEditorWindow
{
    private const string AddPopup = "##texture-editor-add";

    // An adjustment changed this frame.
    private bool stackEdited;

    private static readonly (ChannelTarget Value, string Label)[] Targets =
        [(ChannelTarget.Rgb, "RGB"), (ChannelTarget.R, "R"), (ChannelTarget.G, "G"), (ChannelTarget.B, "B"), (ChannelTarget.A, "A")];

    private static readonly (Channel Value, string Label)[] Channels =
        [(Channel.R, "R"), (Channel.G, "G"), (Channel.B, "B"), (Channel.A, "A")];

    private static readonly (string Label, Func<TextureAdjustment> Make)[] Additions =
    [
        ("Levels", () => new LevelsAdjustment { Target = ChannelTarget.Rgb }),
        ("Threshold", () => new ThresholdAdjustment { Target = ChannelTarget.Rgb }),
        ("Invert", () => new InvertAdjustment { Target = ChannelTarget.Rgb }),
        ("Copy channel", () => new CopyChannelAdjustment { Target = Channel.A, Source = Channel.R }),
        ("Fill", () => new FillAdjustment { Target = ChannelTarget.A }),
        ("Hue", () => new HueSaturationAdjustment()),
    ];

    /// <summary>
    /// The stack's cards. An edit becomes one undo step with the stack as it was before it; a slider's step waits until the
    /// slider lets go, so one drag is one step.
    /// </summary>
    private void DrawAdjustments(TextureEditorDocument doc)
    {
        var frameStart = stackBefore ?? doc.Snapshot();
        stackEdited = false;
        Lu.SectionHeader("Adjustments");
        using (ImRaii.Disabled(!CanEdit || stroke != null))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Plus, "Add"))
                ImGui.OpenPopup(AddPopup);
            TourTargets.Mark(TourTargetIds.TexAdjustmentAdd);
            using (var popup = ImRaii.Popup(AddPopup))
            {
                if (popup.Success)
                {
                    foreach (var (label, make) in Additions)
                        if (ImGui.MenuItem(label))
                        {
                            doc.Stack.Add(make());
                            Changed();
                        }
                    // The card comes once the file is read.
                    if (ImGui.MenuItem("Overlay", string.Empty, false, overlayReading == null))
                        PickOverlay(null);
                }
            }
            if (overlayReading != null)
                ImGui.TextColored(Theme.Muted, TextureEditorStatus.ReadingOverlay(overlayReadingName));
            ImGui.Spacing();
            if (doc.Stack.Count == 0)
                Lu.HintWrapped("Add an adjustment to change the texture.");
            var remove = -1;
            for (var i = 0; i < doc.Stack.Count; i++)
                if (DrawCard(doc.Stack[i], i))
                    remove = i;
            if (remove >= 0)
            {
                doc.Stack.RemoveAt(remove);
                Changed();
            }
        }
        if (stackEdited)
            stackBefore = frameStart;
        if (stackBefore != null && !ImGui.IsAnyItemActive())
            FlushStackStep(doc);
    }

    /// <summary> One adjustment's card; true when its delete button was clicked. </summary>
    private bool DrawCard(TextureAdjustment adjustment, int index)
    {
        using var id = ImRaii.PushId(index);
        var drawList = ImGui.GetWindowDrawList();
        var style = ImGui.GetStyle();
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        // The card's background goes behind its controls once their height is known.
        drawList.ChannelsSplit(2);
        drawList.ChannelsSetCurrent(1);
        ImGui.SetCursorScreenPos(start + style.FramePadding);
        var deleted = false;
        var painting = paintTarget != null && adjustment is OverlayAdjustment overlay && overlay.Layer == paintTarget;
        using (ImRaii.Group())
        {
            var on = adjustment.Enabled;
            if (Lu.ToggleButton(on ? "On##enabled" : "Off##enabled", ref on))
            {
                adjustment.Enabled = on;
                Changed();
            }
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(adjustment.Enabled ? Theme.Text : Theme.Muted, adjustment.Name);
            if (painting)
            {
                ImGui.SameLine(0, Theme.Gap);
                ImGui.TextColored(Theme.Muted, "painting");
            }
            ImGui.SameLine(width - ImGui.GetFrameHeight() - style.FramePadding.X * 2);
            deleted = Lu.GhostIconButton("##delete", FontAwesomeIcon.Trash, "Delete");
            using (ImRaii.ItemWidth(width - style.FramePadding.X * 2))
                DrawSettings(adjustment);
        }
        var end = new Vector2(start.X + width, ImGui.GetItemRectMax().Y + style.FramePadding.Y);
        drawList.ChannelsSetCurrent(0);
        drawList.AddRectFilled(start, end, ImGui.GetColorU32(Theme.RowAlt), Theme.Scaled(4));
        if (painting)
            drawList.AddRect(start, end, ImGui.GetColorU32(Theme.Accent), Theme.Scaled(4), ImDrawFlags.None, Theme.Scaled(2));
        drawList.ChannelsMerge();
        ImGui.SetCursorScreenPos(new Vector2(start.X, end.Y + style.ItemSpacing.Y));
        ImGui.Dummy(Vector2.Zero);
        return deleted;
    }

    private void DrawSettings(TextureAdjustment adjustment)
    {
        switch (adjustment)
        {
            case LevelsAdjustment levels:
                TargetRow(levels);
                var black = levels.Black;
                if (SliderRow("Black", "##black", ref black, 0, 1)) { levels.Black = black; Changed(); }
                var white = levels.White;
                if (SliderRow("White", "##white", ref white, 0, 1)) { levels.White = white; Changed(); }
                var gamma = levels.Gamma;
                if (SliderRow("Gamma", "##gamma", ref gamma, 0.2f, 5)) { levels.Gamma = gamma; Changed(); }
                break;
            case ThresholdAdjustment threshold:
                TargetRow(threshold);
                var cut = threshold.Cut;
                if (SliderRow("Cutoff", "##cut", ref cut, 0, 1)) { threshold.Cut = cut; Changed(); }
                break;
            case FillAdjustment fill:
                TargetRow(fill);
                var value = fill.Value;
                if (SliderRow("Value", "##value", ref value, 0, 1)) { fill.Value = value; Changed(); }
                break;
            case ChannelAdjustment channel:
                TargetRow(channel);
                break;
            case CopyChannelAdjustment copy:
                var to = copy.Target;
                if (ComboRow("To", "##to", ref to, Channels)) { copy.Target = to; Changed(); }
                var from = copy.Source;
                if (ComboRow("From", "##from", ref from, Channels)) { copy.Source = from; Changed(); }
                break;
            case HueSaturationAdjustment hue:
                var turn = hue.Hue;
                if (SliderRow("Hue", "##hue", ref turn, -180, 180, "0")) { hue.Hue = turn; Changed(); }
                var saturation = hue.Saturation;
                if (SliderRow("Saturation", "##saturation", ref saturation, 0, 2)) { hue.Saturation = saturation; Changed(); }
                var brightness = hue.Brightness;
                if (SliderRow("Brightness", "##brightness", ref brightness, 0, 2)) { hue.Brightness = brightness; Changed(); }
                break;
            case OverlayAdjustment overlay:
                OverlayRows(overlay);
                break;
        }
    }

    private void TargetRow(ChannelAdjustment adjustment)
    {
        var target = adjustment.Target;
        if (ComboRow("Channel", "##channel", ref target, Targets))
        {
            adjustment.Target = target;
            Changed();
        }
    }

    private static float LabelWidth => Theme.Scaled(80);

    private static bool SliderRow(string label, string id, ref float value, float min, float max, string format = "0.00")
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, label);
        ImGui.SameLine(LabelWidth);
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(60), ImGui.CalcItemWidth() - LabelWidth));
        return Lu.Slider(id, ref value, min, max, format);
    }

    private static bool ComboRow<T>(string label, string id, ref T value, (T Value, string Label)[] choices) where T : struct, Enum
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, label);
        ImGui.SameLine(LabelWidth);
        ImGui.SetNextItemWidth(Theme.Scaled(90));
        var current = value;
        var changed = false;
        using (var combo = ImRaii.Combo(id, choices.First(choice => choice.Value.Equals(current)).Label))
        {
            if (combo.Success)
            {
                foreach (var choice in choices)
                    if (ImGui.Selectable(choice.Label, choice.Value.Equals(current)) && !choice.Value.Equals(current))
                    {
                        value = choice.Value;
                        changed = true;
                    }
            }
            else if (LinkUi.ComboWheel.Steps() is var steps and not 0
                     && LinkUi.ComboWheel.Pick(choices, choice => choice.Value.Equals(current), steps).Value is var picked && !picked.Equals(current))
            {
                value = picked;
                changed = true;
            }
        }
        return changed;
    }

    // ---- Live update ----

    /// <summary> Every frame: follows the swap, pushes a finished compose and starts the next one when due. </summary>
    private void PumpLive(TextureEditorDocument doc)
    {
        swap.Revalidate();
        if (composing is { IsCompleted: true } done)
        {
            composing = null;
            if (!done.IsCompletedSuccessfully)
            {
                log.Warning(done.Exception?.GetBaseException()!, "The Texture Editor could not compose the live view.");
                liveFailed = true;
            }
            // A newer edit set the schedule again, so its own compose follows instead of these pixels.
            else if (done.Result.Generation == generation && done.Result.Revision == doc.Revision && saving == null)
            {
                var watch = Stopwatch.StartNew();
                var bgra = done.Result.Bgra;
                if (!swap.Push(bgra.Width, bgra.Height, bgra.Pixels))
                    liveFailed = true;
                else if (swap.State == LiveSwapState.Shown)
                    liveFailed = false;
                log.Debug($"Texture Editor live view: pushed {bgra.Width} x {bgra.Height} in {watch.Elapsed.TotalMilliseconds:0.0} ms.");
            }
        }
        // A fill writes the texture on a worker: the next compose waits for it.
        if (composing != null || saving != null || filling != null || !schedule.TakeDue(Environment.TickCount64))
            return;
        var snapshot = doc.Snapshot();
        var revision = doc.Revision;
        var composed = generation;
        if (fullBuffer is null || fullBuffer.Width != doc.Original.Width || fullBuffer.Height != doc.Original.Height)
            fullBuffer = new RgbaImage(doc.Original.Width, doc.Original.Height);
        var buffer = fullBuffer;
        composing = Task.Run(() =>
        {
            doc.ComposeFullInto(snapshot, buffer);
            // The swap takes BGRA; turned here so the framework thread only makes and fills the texture.
            LiveTextureSwap.ToBgra(buffer.Pixels);
            return new Composed(composed, revision, buffer);
        });
    }

    /// <summary> An adjustment edit: the canvas shows it at once, the character a second after the last one. </summary>
    private void Changed()
    {
        if (document is not { } doc)
            return;
        stackEdited = true;
        doc.Touch();
        schedule.Changed(Environment.TickCount64);
        RecomposePreview();
    }
}
