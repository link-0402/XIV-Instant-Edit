using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The layer panel's rows for a swing, noise, jiggle or tail layer's settings and a smooth motion layer's window, drawn in its facts
/// table. A slider's changes until it is left are one undo step; a checkbox or button click is one.
/// </summary>
internal static class SwingFields
{
    /// <summary>
    /// A swing layer's rhythm, direction, size, follow, shape and twist, its twin tick, and the ends it holds (none while
    /// <paramref name="skeleton"/> is unknown).
    /// </summary>
    public static void Draw(TimelineEditor current, MotionLayer layer, SkeletonDescription? skeleton)
    {
        if (layer.Swing is not { } swing)
            return;
        var count = Whole("Swings", "##swing-count", "How many times it swings back and forth over the layer.", swing.Count, 1, MotionSwings.MaxCount, "%d");
        LayerPanel.TrackLayer(current, count != null, count is { } swings ? layer with { Swing = swing with { Count = swings } } : null);
        Slider(current, layer, "Direction", "##swing-direction", "0° side to side, 90° front to back.", swing.Direction, -180, 180, "%.0f°", 1,
            value => layer with { Swing = swing with { Direction = value } });
        Slider(current, layer, "Tilt", "##swing-tilt", "How far each chain swings.", swing.Tilt, 0, MotionSwings.MaxAngle, "%.0f°", 1,
            value => layer with { Swing = swing with { Tilt = value } });
        Slider(current, layer, "Follow", "##swing-follow", "How far the lower bones trail the top one.", swing.Follow, 0, 1, "%.0f%%", 100,
            value => layer with { Swing = swing with { Follow = value } });
        Slider(current, layer, "Shape", "##swing-shape", "Higher values linger longer at each end.", swing.Shape, 0, 1, "%.0f%%", 100,
            value => layer with { Swing = swing with { Shape = value } });
        Slider(current, layer, "Twist", "##swing-twist", "How far the bones twist along their length.", swing.Twist, 0, MotionSwings.MaxAngle, "%.0f°", 1,
            value => layer with { Swing = swing with { Twist = value } });
        TimelineUi.Fact("");
        var opposite = swing.TwinsOpposite;
        if (ImGui.Checkbox("Twins opposite##swing-twins", ref opposite))
            current.Commit(MotionEdits.Replace(current.Document, layer with { Swing = swing with { TwinsOpposite = opposite } }));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("The right side runs half a swing behind.");
        if (skeleton != null)
            DrawHolds(current, layer, swing, skeleton);
    }

    /// <summary> A swing's Hold boxes: each foot and hand the skeleton has that can stay put while the bones above it swing. </summary>
    private static void DrawHolds(TimelineEditor current, MotionLayer layer, MotionSwing swing, SkeletonDescription skeleton)
    {
        var first = true;
        foreach (var (bone, label) in DragHolds.Ends)
        {
            var hold = MotionSwings.HoldBones.First(end => end.Bone == bone).Hold;
            if (HipSolver.Candidates(skeleton, [bone]).Count == 0)
                continue;
            if (first)
                TimelineUi.Fact("Hold");
            else
                ImGui.SameLine(0, Theme.Scaled(10));
            first = false;
            var on = swing.Holds.HasFlag(hold);
            if (ImGui.Checkbox(label + "##swing-hold-" + bone, ref on))
                current.Commit(MotionEdits.Replace(current.Document, layer with { Swing = swing with { Holds = on ? swing.Holds | hold : swing.Holds & ~hold } }));
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Stays in place while the bones swing.");
        }
    }

    /// <summary> A smooth motion layer's window in frames. </summary>
    public static void DrawWindow(TimelineEditor current, MotionLayer layer)
    {
        var window = Whole("Window", "##smooth-window", "How many frames it averages over. Wider is softer.", layer.Window,
            MotionSmoothing.MinWindow, MotionSmoothing.MaxWindow, "%d frames");
        LayerPanel.TrackLayer(current, window != null, window is { } frames ? layer with { Window = frames } : null);
    }

    /// <summary> A noise layer's sizes, speed and seed, with a button for another seed. </summary>
    public static void DrawNoise(TimelineEditor current, MotionLayer layer)
    {
        if (layer.Noise is not { } noise)
            return;
        Slider(current, layer, "Tilt", "##noise-tilt", "Maximum angle the bones lean.", noise.Tilt, 0, MotionNoises.MaxAngle, "%.0f°", 1,
            value => layer with { Noise = noise with { Tilt = value } });
        Slider(current, layer, "Twist", "##noise-twist", "Maximum angle the bones twist.", noise.Twist, 0, MotionNoises.MaxAngle, "%.0f°", 1,
            value => layer with { Noise = noise with { Twist = value } });
        Slider(current, layer, "Slide", "##noise-slide", "Maximum distance the top bone moves.", noise.Slide, 0, MotionNoises.MaxSlide, "%.1f cm", 100,
            value => layer with { Noise = noise with { Slide = value } });
        Slider(current, layer, "Speed", "##noise-speed", "Roughly how many times per second it changes direction.", noise.Speed, MotionNoises.MinSpeed, MotionNoises.MaxSpeed,
            "%.1f", 1, value => layer with { Noise = noise with { Speed = value } }, ImGuiSliderFlags.Logarithmic);
        TimelineUi.Fact("Seed");
        var seed = noise.Seed;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(60), ImGui.GetContentRegionAvail().X - Theme.Scaled(56)));
        var changed = ImGui.InputInt("##noise-seed", ref seed, 0, 0);
        LayerPanel.TrackLayer(current, changed, changed ? layer with { Noise = noise with { Seed = Math.Clamp(seed, 1, MotionNoises.MaxSeed) } } : null);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Each seed produces a different wobble pattern.");
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.Button("New##noise-seed-new"))
            current.Commit(MotionEdits.Replace(current.Document, layer with { Noise = noise with { Seed = MotionNoises.NewSeed(noise.Seed) } }));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Pick another seed.");
    }

    /// <summary>
    /// A jiggle layer's parts, each a tick and its own strength, and its settle. A part <paramref name="skeleton"/> has no bones for is
    /// greyed with why; while the skeleton is unknown every part shows.
    /// </summary>
    public static void DrawJiggle(TimelineEditor current, MotionLayer layer, SkeletonDescription? skeleton)
    {
        if (layer.Jiggle is not { } jiggle)
            return;
        foreach (var area in MotionJiggles.Areas)
        {
            var part = MotionJiggles.Part(jiggle, area);
            var name = JigglePartName(area);
            var missing = skeleton != null && !BodyJiggleBones.Has(skeleton, area);
            TimelineUi.Fact(name);
            using (ImRaii.Disabled(missing))
            {
                var on = part.On;
                if (ImGui.Checkbox("##jiggle-on-" + area, ref on))
                    current.Commit(MotionEdits.Replace(current.Document, layer with { Jiggle = MotionJiggles.WithPart(jiggle, part with { On = on }) }));
                TimelineUi.Tip(missing ? $"This skeleton has no {JiggleBoneWord(area)} bones." : $"Bounce the {name.ToLowerInvariant()}.");
                ImGui.SameLine(0, Theme.Gap);
                using (ImRaii.Disabled(!part.On))
                {
                    var shown = part.Strength * 100;
                    ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
                    var changed = ImGui.SliderFloat("##jiggle-strength-" + area, ref shown, 0, MotionJiggles.MaxPart * 100, "%.0f%%");
                    LayerPanel.TrackLayer(current, changed,
                        changed ? layer with { Jiggle = MotionJiggles.WithPart(jiggle, part with { Strength = Math.Clamp(shown / 100, 0, MotionJiggles.MaxPart) }) } : null);
                    if (!missing)
                        TimelineUi.Tip("How much this part bounces. Ctrl+click to type.");
                }
            }
        }
        Slider(current, layer, "Settle", "##jiggle-settle", "Low keeps bouncing, high settles at once.", jiggle.Settle, 0, 1, "%.0f%%", 100,
            value => layer with { Jiggle = jiggle with { Settle = value } });
    }

    /// <summary>A tail layer's trail and settle, greyed on a <paramref name="skeleton"/> without a tail; while it is unknown they show.</summary>
    public static void DrawTail(TimelineEditor current, MotionLayer layer, SkeletonDescription? skeleton)
    {
        if (layer.Tail is not { } tail)
            return;
        using (ImRaii.Disabled(skeleton != null && MotionTails.Plan(skeleton).Length == 0))
        {
            Slider(current, layer, "Trail", "##tail-trail", "How far the tail lags behind the body.", tail.Trail, 0, 1, "%.0f%%", 100,
                value => layer with { Tail = tail with { Trail = value } });
            Slider(current, layer, "Settle", "##tail-settle", "Low keeps swinging, high settles at once.", tail.Settle, 0, 1, "%.0f%%", 100,
                value => layer with { Tail = tail with { Settle = value } });
        }
    }

    /// <summary>A jiggle part's name, as its panel row shows it.</summary>
    public static string JigglePartName(JiggleArea area) => area switch
    {
        JiggleArea.Breasts => "Breasts",
        JiggleArea.Butt => "Butt",
        JiggleArea.Thighs => "Thighs",
        _ => "Belly",
    };

    /// <summary>A jiggle part as a bone's kind: "This skeleton has no breast bones."</summary>
    public static string JiggleBoneWord(JiggleArea area) => area switch
    {
        JiggleArea.Breasts => "breast",
        JiggleArea.Butt => "butt",
        JiggleArea.Thighs => "thigh",
        _ => "belly",
    };

    /// <summary>
    /// Under a swing's or noise's bone list: what to do when it has none, and a reminder that moved hips carry the feet, unless
    /// the swing holds both feet.
    /// </summary>
    public static void DrawNotes(MotionLayer layer)
    {
        if (layer.Bones.IsEmpty)
            Lu.HintWrapped(layer.Kind == MotionLayerKind.Noise ? "Select bones to wobble." : "Select bones to swing.");
        else if ((layer.Bones.Contains("j_kosi") || layer.Bones.Contains(MotionHold.Body)) &&
                 layer.Swing?.Holds.HasFlag(SwingHolds.FootL | SwingHolds.FootR) != true)
            Lu.HintWrapped("Add Pin feet after this layer to keep the feet planted.");
    }

    /// <summary> A labelled slider row whose value shows as <paramref name="scale"/> times the setting. </summary>
    private static void Slider(TimelineEditor current, MotionLayer layer, string label, string id, string tooltip, float value, float min, float max,
        string format, float scale, Func<float, MotionLayer> with, ImGuiSliderFlags flags = ImGuiSliderFlags.None)
    {
        TimelineUi.Fact(label);
        var shown = value * scale;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.SliderFloat(id, ref shown, min * scale, max * scale, format, flags);
        LayerPanel.TrackLayer(current, changed, changed ? with(Math.Clamp(shown / scale, min, max)) : null);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip + " Ctrl+click to type.");
    }

    /// <summary> A labelled whole-number slider row; its new value while it changes, else null. Its caller tracks the edit. </summary>
    private static int? Whole(string label, string id, string tooltip, int value, int min, int max, string format)
    {
        TimelineUi.Fact(label);
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.SliderInt(id, ref value, min, max, format);
        // A tooltip is no item, so the caller's tracking still reads the slider.
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip + " Ctrl+click to type.");
        return changed ? Math.Clamp(value, min, max) : null;
    }
}
