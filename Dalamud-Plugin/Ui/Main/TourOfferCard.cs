using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Ui.Main;

/// <summary>
/// The card over the main window's tab that offers the first tour: after first-time setup, and once for users who set up
/// before tours existed. Any answer puts it away for good.
/// </summary>
internal sealed class TourOfferCard
{
    private const string Body = "Take a two-minute tour of the main window.";

    private readonly Configuration _config;
    private readonly Action _saveConfig;
    private TourOfferKind _kind;
    private Action? _start;
    private Action? _seeAll;
    private Action? _notNow;
    private Func<bool>? _touring;

    public TourOfferCard(Configuration config, Action saveConfig)
    {
        _config = config;
        _saveConfig = saveConfig;
        _kind = TourOffer.AtLoad(config.FirstTimeSetupCompleted, config.ToursOffered);
    }

    /// <summary> What the answers do: start the first tour, open the Tours window, point at the Tours button. </summary>
    public void Attach(Action start, Action seeAll, Action notNow, Func<bool> touring)
    {
        _start = start;
        _seeAll = seeAll;
        _notNow = notNow;
        _touring = touring;
    }

    /// <summary> The card waits for its answer. </summary>
    public bool Pending => _kind != TourOfferKind.None;

    /// <summary> First-time setup finished. </summary>
    public void OfferAfterSetup()
    {
        if (TourOffer.AfterSetup(_config.ToursOffered) is var kind and not TourOfferKind.None)
            _kind = kind;
    }

    /// <summary> Draws the card in the middle of the area the tab drew in. Hidden while a tour runs. </summary>
    public void Draw(Vector2 areaMin, Vector2 areaSize)
    {
        if (_kind == TourOfferKind.None || _start is null || _touring?.Invoke() == true)
            return;
        var style = ImGui.GetStyle();
        var pad = Theme.Scaled(14);
        var width = MathF.Min(Theme.Scaled(400), areaSize.X - Theme.Scaled(20));
        var inner = width - pad * 2;
        var height = pad * 2 + ImGui.GetTextLineHeight() + style.ItemSpacing.Y + ImGui.CalcTextSize(Body, false, inner).Y
                     + style.ItemSpacing.Y * 3 + ImGui.GetFrameHeight();
        var size = new Vector2(width, height);
        ImGui.SetCursorScreenPos(new Vector2(MathF.Floor(areaMin.X + (areaSize.X - width) / 2), MathF.Floor(areaMin.Y + (areaSize.Y - height) / 3)));
        using var background = ImRaii.PushColor(ImGuiCol.ChildBg, LinkUi.Theme.Current.Palette.Popup);
        using var border = ImRaii.PushColor(ImGuiCol.Border, LinkUi.Theme.Current.Palette.AccentBorder);
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(pad));
        using var card = ImRaii.Child("##tour-offer", size, true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!card.Success)
            return;
        ImGui.TextColored(Theme.Accent, _kind == TourOfferKind.SetUp ? "You're set up" : "New: tours");
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + inner);
        ImGui.TextUnformatted(Body);
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        ImGui.Spacing();

        const string notNow = "Not now";
        const string seeAll = "See all tours";
        const string start = "Start the tour";
        float ButtonWidth(string label) => ImGui.CalcTextSize(label).X + style.FramePadding.X * 2;
        var buttons = ButtonWidth(notNow) + ButtonWidth(seeAll) + ButtonWidth(start) + style.ItemSpacing.X * 2;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0, ImGui.GetContentRegionAvail().X - buttons));
        if (ImGui.Button(notNow))
            Answer(_notNow);
        ImGui.SameLine();
        if (ImGui.Button(seeAll))
            Answer(_seeAll);
        ImGui.SameLine();
        if (Lu.PrimaryButton(start))
            Answer(_start);
    }

    private void Answer(Action? then)
    {
        _kind = TourOfferKind.None;
        _config.ToursOffered = true;
        _saveConfig();
        then?.Invoke();
    }
}
