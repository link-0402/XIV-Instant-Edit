using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Previews;

namespace InstantEdit.Ui.Material;

/// <summary>
/// What the Make dyeable popup and the builder's Edit parts popup draw alike: the previews (Parts, Diffuse, Shading) as
/// textures, the box shown while the parts are found, and the part list.
/// </summary>
internal static class DyeablePreview
{
    // Downscale halves until the edge fits: 256 keeps a 1024 or 2048 texture at 256 px, drawn in the 240 px box.
    private const int Edge = 256;

    public static async Task<IDalamudTextureWrap> Upload(ITextureProvider textures, byte[] bgra, int width, int height, string name)
    {
        var (small, w, h) = TextureDecoder.Downscale(bgra, width, height, Edge);
        return await textures.CreateFromRawAsync(RawImageSpecification.Bgra32(w, h), small, "InstantEdit.Material.Dyeable." + name).ConfigureAwait(false);
    }

    public static void DrawFindingParts(Vector2 box)
    {
        var position = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddRect(position, position + box, ImGui.GetColorU32(Theme.WithAlpha(Theme.Muted, .25f)), Theme.Scaled(3));
        const string text = "Finding parts";
        var row = ImGui.GetFrameHeight() + Theme.Gap + ImGui.CalcTextSize(text).X;
        ImGui.SetCursorScreenPos(position + new Vector2((box.X - row) / 2, (box.Y - ImGui.GetFrameHeight()) / 2));
        Lu.Spinner();
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, text);
        ImGui.SetCursorScreenPos(position);
        ImGui.Dummy(box);
    }

    /// <summary>The part count and one line per part: false colour, pair, row colour and hex (a mask part's mask name), inside and dye labels, share.</summary>
    public static void DrawParts(DyeableAnalysis analysis, bool keepShading, float left, float width)
    {
        ImGui.TextColored(Theme.Muted, DyeablePopupModel.PartCount(analysis.Parts.Count));
        var swatch = ImGui.GetTextLineHeight();
        var rowX = left + swatch + Theme.Gap + ImGui.CalcTextSize("Pair 16").X + Theme.Gap * 2;
        var hexX = rowX + swatch + Theme.Gap;
        foreach (var line in DyeablePopupModel.Lines(analysis, keepShading))
        {
            DrawSwatch(line.FalseColour, swatch);
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Text, line.PairLabel);
            ImGui.SameLine();
            ImGui.SetCursorPosX(rowX);
            DrawSwatch(line.RowSrgb, swatch);
            ImGui.SameLine();
            ImGui.SetCursorPosX(hexX);
            ImGui.TextColored(Theme.Label, line.Name);
            if (line.Inside != null)
            {
                ImGui.SameLine(0, Theme.Gap);
                ImGui.TextColored(Theme.Hint, line.Inside);
            }
            if (line.Dye != null)
            {
                ImGui.SameLine(0, Theme.Gap);
                ImGui.TextColored(Theme.Accent, line.Dye);
            }
            ImGui.SameLine();
            ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), left + width - ImGui.CalcTextSize(line.Share).X));
            ImGui.TextColored(Theme.Muted, line.Share);
        }
    }

    private static void DrawSwatch(Vector3 srgb, float size)
    {
        var position = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddRectFilled(position, position + new Vector2(size), ImGui.GetColorU32(new Vector4(srgb, 1)), Theme.Scaled(2));
        ImGui.Dummy(new Vector2(size));
    }
}
