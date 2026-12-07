using System.Numerics;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Ui;

namespace InstantEdit.Services.Materials;

/// <summary>
/// Shows on the character where a material is drawn while its On Screen row is hovered: a material
/// with colour rows has every row pulse yellow, one whose shader reads a glow colour (skin, eyes)
/// pulses its glow, and one with neither (hair) blinks through its alpha cutoff. The places are
/// found once per hover, so a redraw ends it until the row is hovered again. What was written is put
/// back the first frame the row isn't hovered, and also when the windows stop drawing (the game hides
/// the plugin UI for cutscenes or a hidden HUD). A material a Material window shows is left alone:
/// both would write into the same loaded material. Framework thread only.
/// </summary>
internal sealed class MaterialHighlight : IDisposable
{
    private const uint EmissiveColor = 0x38A64362;
    private const uint AlphaThreshold = 0x29AC0223;
    // Over any alpha, so the whole part is cut.
    private const float CutAll = 2f;
    private static readonly Vector3 Colour = new(1f, 0.85f, 0.2f);

    private readonly IObjectTable objects;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly Func<ResourceView, bool> shownElsewhere;
    private readonly LiveMaterial live;
    private readonly LiveColorTable table;
    private Target? requested;
    private Target? shown;
    private Mode mode;
    private float[] cutoff = [];
    // Framework updates since the last Pump: Pump runs with the windows' Draw, which stops while the game hides the plugin UI.
    private int idleUpdates;
    private const int IdleLimit = 3;

    private readonly record struct Target(int ObjectIndex, string GamePath, string? File);

    private enum Mode
    {
        None,
        Rows,
        Glow,
        Blink,
    }

    /// <param name="shownElsewhere">Whether an open Material window shows the row's material.</param>
    public MaterialHighlight(IObjectTable objects, IFramework framework, IPluginLog log, Func<ResourceView, bool> shownElsewhere)
    {
        this.objects = objects;
        this.framework = framework;
        this.log = log;
        this.shownElsewhere = shownElsewhere;
        live = new LiveMaterial(objects, log);
        table = new LiveColorTable(objects, log);
        framework.Update += Watch;
    }

    // Puts the material back once Pump hasn't run for a few frames, as no row can be hovered then.
    private void Watch(IFramework _)
    {
        if (shown == null)
            return;
        if (++idleUpdates >= IdleLimit)
            Clear();
    }

    /// <summary>Asks for the row's material on the object to be lit this frame; call while the row is hovered.</summary>
    public void Show(int objectIndex, ResourceView row)
    {
        if (shownElsewhere(row))
            return;
        requested = new Target(objectIndex, PathRules.NormalizeGamePath(row.GamePath),
            row.SourceState == ResourceSourceState.GameData ? null : row.ActualPath);
    }

    /// <summary>Puts the material back now, before a Material window opens on it.</summary>
    public void Clear()
    {
        requested = null;
        Restore();
    }

    /// <summary>Lights the material asked for this frame, or puts the last one back; call every frame after the windows draw.</summary>
    public void Pump()
    {
        idleUpdates = 0;
        var wanted = requested;
        requested = null;
        if (wanted != shown)
        {
            Restore();
            if (wanted is { } target)
                Bind(target);
        }
        var seconds = Environment.TickCount64 % 1_000_000 / 1000f;
        switch (mode)
        {
            case Mode.Rows:
                table.Update(seconds);
                break;
            case Mode.Glow:
                var glow = Colour * ColorTablePacking.Pulse(seconds);
                live.SetConstant(EmissiveColor, [glow.X, glow.Y, glow.Z]);
                break;
            case Mode.Blink:
                live.SetConstant(AlphaThreshold, seconds % 1f < .5f ? [CutAll] : cutoff);
                break;
        }
    }

    private void Bind(Target target)
    {
        shown = target;
        var found = LiveMaterial.Find(objects, target.ObjectIndex, MaterialPathMatch.Candidates(target.GamePath, target.File, null));
        if (found.Count == 0)
            return;
        // One file loads with one shader everywhere it sits, so the first place decides for all.
        if (table.Bind(found) > 0)
        {
            mode = Mode.Rows;
            table.SetSolid(Colour);
            return;
        }
        live.Bind(found);
        if (live.ReadConstant(EmissiveColor) != null)
            mode = Mode.Glow;
        else if (live.ReadConstant(AlphaThreshold) is { } values)
        {
            mode = Mode.Blink;
            cutoff = values;
        }
        else
            live.Restore();
    }

    private void Restore()
    {
        if (shown == null)
            return;
        table.Restore();
        live.Restore();
        shown = null;
        mode = Mode.None;
        cutoff = [];
    }

    public void Dispose()
    {
        framework.Update -= Watch;
        try
        {
            if (framework.IsInFrameworkUpdateThread)
                Clear();
            else
                framework.RunOnFrameworkThread(Clear).Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not put the hovered material back while unloading.");
        }
    }
}
