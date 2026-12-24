using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.Panels;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// Build mode's Build view: where the mod goes, the build's progress, and then the report — every
/// file it wrote or could not write, as tiles that jump to the set-up that produced them. The
/// inspector beside it is the pre-flight checklist.
/// </summary>
internal sealed class BuildView
{
    private readonly StudioHost _host;
    private readonly PortSession _session;
    private readonly BuildController _builds;
    private bool _problemsOnly;

    private const string ConfirmBuildId = "Build anyway?##StudioConfirmBuild";
    private bool _openAsk;
    private bool _askAgain;

    public BuildView(StudioHost host, PortSession session, BuildController builds)
    {
        _host  = host;
        _session = session;
        _builds  = builds;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Canvas
    // ─────────────────────────────────────────────────────────────────────────

    public void DrawCanvas()
    {
        if (_session.IsBlank)
        {
            Lu.Icon(FontAwesomeIcon.ArrowLeft, Theme.Muted);
            ImGui.SameLine();
            Lu.HintWrapped("Add an item with \"Add from game\", or name the mod to build it empty.");
            if (Lu.IconTextButton(FontAwesomeIcon.Tshirt, "Add from game"))
                _session.GoToStage(StageId.Browse);
            ImGui.SameLine();
            if (Lu.IconTextButton(FontAwesomeIcon.Pen, "Name the mod"))
                _session.GoToStage(StageId.ModInfo);
            return;
        }

        DrawTarget();
        ImGui.Spacing();
        DrawControls();
        ImGui.Spacing();
        ImGui.Spacing();

        var report = _builds.LastReport;
        if (report == null)
        {
            Lu.HintWrapped("No build yet. Building writes the modpack as a new Penumbra mod.");
            ImGui.Spacing();
            Lu.HintWrapped("Each build creates a standard Penumbra mod. To edit it later, open it from the library.");
            return;
        }

        DrawReport(report);
    }

    /// <summary>The mod the build makes, as a tile: its name and the folder it is written to.</summary>
    private void DrawTarget()
    {
        var name = PortSession.SanitizeFolderName(string.IsNullOrWhiteSpace(_session.ModName)
            ? _session.DefaultModName() : _session.ModName.Trim());
        var root = _host.PenumbraIpc.IsAvailable ? _host.PenumbraIpc.GetModDirectory() : null;
        bool known = !string.IsNullOrEmpty(root);

        var result = Tile.Draw(new TileSpec
        {
            Id          = "target",
            Title       = name,
            Subtitle    = _session.Items.Count == 0 ? "No items: builds a mod to fill later."
                        : $"{_session.Items.Count} item(s): {string.Join(", ", _session.Items.Select(i => i.Subject.DisplayName))}",
            Detail      = known ? Path.Combine(root!, name) : "Penumbra is not available, so the mod folder is unknown.",
            DetailColor = known ? null : Theme.Bad,
            Icon        = FontAwesomeIcon.BoxOpen,
            IconColor   = Theme.Accent,
            Actions     = new[] { new TileAction(FontAwesomeIcon.Pen, "Edit mod name and details", () => _session.GoToStage(StageId.ModInfo)) },
            Tooltip     = "All items are built into this mod folder.",
        }, new Vector2(ImGui.GetContentRegionAvail().X, Tile.Height(detail: true)));
        if (result.Clicked)
            _session.GoToStage(StageId.ModInfo);
    }

    private void DrawControls()
    {
        var job = _builds.Running;
        if (job != null)
        {
            var p = job.Progress;
            ImGui.ProgressBar(p.Fraction, new Vector2(-(Theme.S(90) + ImGui.GetStyle().ItemSpacing.X), 0),
                p.Total > 0 ? $"{p.Done}/{p.Total}" : "");
            ImGui.SameLine();
            if (Lu.IconTextButton(FontAwesomeIcon.Stop, "Cancel", "Stops after the current file.", Theme.S(90)))
                job.Cancel();
            ImGui.TextColored(Theme.Muted, p.Current);
            return;
        }

        var block = _builds.Blocked(out var reason);
        using (Lu.Disabled(block != BuildBlock.None))
        {
            if (Lu.PrimaryButton("Build mod", FontAwesomeIcon.Hammer, width: Theme.S(160)))
                AskBuild();
        }
        if (block != BuildBlock.None)
        {
            // A reason can be a sentence long (the folder this one would build into is already there).
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Warn);
            ImGui.TextWrapped(reason);
            ImGui.PopStyleColor();
            ImGui.PushID("block");
            DrawWayOn(block);
            ImGui.PopID();
            return;
        }

        int errors = PortValidator.Count(_session.Issues, Severity.Error);
        if (errors > 0)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Bad, $"{errors} problem(s) will break the build. See the checklist.");
        }
    }

    /// <summary>The buttons under a refusal: what to do about it.</summary>
    private void DrawWayOn(BuildBlock block)
    {
        switch (block)
        {
            case BuildBlock.NothingSetUp when _session.Items.Count > 0:
                if (Lu.IconTextButton(FontAwesomeIcon.Sitemap, "Open the set-up"))
                    _session.Focus(new Target(TargetKind.Item, _session.Items[0].Key));
                break;
            case BuildBlock.BuiltHere:
                if (Lu.IconTextButton(FontAwesomeIcon.Edit, "Edit built mod", "Opens the built mod in its own window to edit its files."))
                    _builds.OpenFolderMod();
                // Only while the mod is as this modpack's last build left it: a build never replaces anything else.
                if (_builds.BuiltUnchanged)
                {
                    ImGui.SameLine();
                    var why = _host.PenumbraIpc.GetModDirectory() is { Length: > 0 } root ? _host.WhyNotReplace(Path.Combine(root, _builds.FolderName)) : null;
                    using (Lu.Disabled(why != null))
                    {
                        if (Lu.IconTextButton(FontAwesomeIcon.Hammer, "Build again"))
                            AskBuild(again: true);
                    }
                    Lu.Tooltip(why ?? "Replaces the built mod with a new build.");
                }
                ImGui.SameLine();
                DrawFreeName();
                break;
            case BuildBlock.NameTaken:
                if (Lu.IconTextButton(FontAwesomeIcon.Edit, "Open that mod", "Opens the mod with this name in its own window."))
                    _builds.OpenFolderMod();
                ImGui.SameLine();
                if (Lu.IconTextButton(FontAwesomeIcon.Pen, "Rename this mod", "Opens the Overview, where the name is."))
                    _session.GoToStage(StageId.ModInfo);
                ImGui.SameLine();
                DrawFreeName();
                break;
        }
    }

    private void DrawFreeName()
    {
        if (Lu.IconTextButton(FontAwesomeIcon.Magic, "Use a free name", "Adds a number to this mod's name."))
            _builds.UseFreeName();
    }

    /// <summary>Starts a build, or, while the checklist has errors, asks first. <paramref name="again"/> replaces the mod built before.</summary>
    public void AskBuild(bool again = false)
    {
        _askAgain = again;
        if (PortValidator.Count(_session.Issues, Severity.Error) > 0)
            _openAsk = true;
        else
            StartBuild();
    }

    private void StartBuild()
    {
        if (_askAgain) _builds.BuildAgain();
        else           _builds.Start();
    }

    /// <summary>Draws the question before a build with errors; called once per frame at the window root.</summary>
    public void DrawPopups()
    {
        if (_openAsk)
        {
            _openAsk = false;
            ImGui.OpenPopup(ConfirmBuildId);
        }

        Confirm.Modal(ConfirmBuildId, () =>
        {
            ImGui.TextUnformatted($"{PortValidator.Count(_session.Issues, Severity.Error)} problem(s) will break parts of the mod.");
            if (Lu.IconTextButton(FontAwesomeIcon.ListUl, "Show problems", "Opens the checklist in the Build view."))
            {
                _session.GoToStage(StageId.Build);
                ImGui.CloseCurrentPopup();
            }
        }, "Build anyway", StartBuild);
    }

    private void DrawReport(BuildReport report)
    {
        var color = report.FatalError != null || report.Failed > 0 ? Theme.Bad
                  : report.Cancelled || report.Skipped > 0         ? Theme.Warn
                  : Theme.Good;
        var icon  = color == Theme.Good ? FontAwesomeIcon.CheckCircle
                  : color == Theme.Warn ? FontAwesomeIcon.ExclamationTriangle
                  : FontAwesomeIcon.TimesCircle;

        Lu.Icon(icon, color);
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.TextWrapped(report.Summary());
        ImGui.PopStyleColor();

        if (report.AddModResult != null)
        {
            if (report.RegisteredWithPenumbra)
                ImGui.TextColored(Theme.Muted, report.Replaced ? "Replaced in Penumbra. Redraw to see it." : "Added to Penumbra. Turn it on and redraw to see it.");
            else
                ImGui.TextColored(Theme.Warn, $"Penumbra did not add it ({report.AddModResult}). Rediscover mods in Penumbra.");
        }

        ImGui.Spacing();
        bool built = report.FatalError == null && !report.Cancelled && Directory.Exists(report.ModPath);
        var whyTurn = built ? _host.Jobs.WhyNotTurn(report.ModPath) : "There is no built mod.";
        using (Lu.Disabled(whyTurn != null))
            if (Lu.IconTextButton(FontAwesomeIcon.PowerOff, "Turn on"))
                _host.Jobs.SetOn(report.ModPath, true);
        Lu.Tooltip(whyTurn ?? $"Turns the mod on in {_host.Library.PlayerCollection()?.Name}, your character's collection.");
        ImGui.SameLine();
        using (Lu.Disabled(!built))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Edit, "Edit built mod",
                    "Opens the built mod in its own window to edit its files."))
            {
                if (!_host.OpenMod(report.ModPath, out var error))
                    _session.Notify($"Could not open the mod: {error}", Severity.Error);
            }
        }
        ImGui.SameLine();
        var whyExport = built ? _host.Jobs.WhyNotRead(report.ModPath) : "There is no built mod.";
        using (Lu.Disabled(whyExport != null))
            if (Lu.IconTextButton(FontAwesomeIcon.FileExport, "Export as .pmp"))
                _host.Jobs.AskExport(report.ModPath, report.ModName);
        Lu.Tooltip(whyExport ?? "Saves the mod as one file to share.");

        if (Lu.IconTextButton(FontAwesomeIcon.Clipboard, "Copy report"))
        {
            ImGui.SetClipboardText(report.ToClipboardText());
            _session.Notify("Build report copied to the clipboard.", Severity.Info);
        }
        ImGui.SameLine();
        using (Lu.Disabled(!Directory.Exists(report.ModPath)))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.FolderOpen, "Open mod folder"))
                OpenFolder(report.ModPath);
        }
        ImGui.SameLine();
        Lu.AlignRight(ImGui.GetFrameHeight() + ImGui.CalcTextSize("Problems only").X + ImGui.GetStyle().ItemInnerSpacing.X);
        Lu.Checkbox("Problems only", ref _problemsOnly);

        ImGui.Spacing();
        var entries = _problemsOnly ? report.Entries.Where(e => e.Outcome != BuildOutcome.Ok).ToList() : report.Entries;
        if (entries.Count == 0)
        {
            Lu.Hint(_problemsOnly ? "No skipped or failed files." : "The build produced no files.");
            return;
        }

        // Headings between items and categories, then one compact tile per file.
        var rows = new List<(BuildEntry? Entry, string? Heading, bool Item)>();
        uint? lastKey = null;
        BuildCategory? lastCategory = null;
        foreach (var e in entries)
        {
            if (lastKey != e.SubjectKey)
            {
                lastKey = e.SubjectKey;
                lastCategory = null;
                if (!string.IsNullOrEmpty(e.ItemName))
                    rows.Add((null, e.ItemName, true));
            }
            if (e.Category != lastCategory)
            {
                lastCategory = e.Category;
                rows.Add((null, CategoryTitle(e.Category), false));
            }
            rows.Add((e, null, false));
        }

        if (!ImGui.BeginChild("##report", new Vector2(-1, -1), false))
        {
            ImGui.EndChild();
            return;
        }

        float width = ImGui.GetContentRegionAvail().X;
        float tileH = Tile.Height();
        var heights = rows.Select(r => r.Entry != null ? tileH : ImGui.GetTextLineHeightWithSpacing() + Theme.S(4)).ToList();
        VirtualRows.Draw(heights, i =>
        {
            var row = rows[i];
            if (row.Entry == null)
            {
                ImGui.Dummy(new Vector2(0, Theme.S(4)));
                ImGui.TextColored(row.Item ? Theme.Accent : Theme.Muted, row.Heading);
                return;
            }

            var e = row.Entry;
            var (glyph, tint) = e.Outcome switch
            {
                BuildOutcome.Ok      => (FontAwesomeIcon.Check, Theme.Good),
                BuildOutcome.Skipped => (FontAwesomeIcon.Minus, Theme.Warn),
                _                    => (FontAwesomeIcon.Times, Theme.Bad),
            };
            var result = Tile.Draw(new TileSpec
            {
                Id            = $"entry{i}",
                Title         = e.Label,
                Subtitle      = string.IsNullOrEmpty(e.Detail) ? e.GamePath : e.Detail,
                SubtitleColor = e.Outcome == BuildOutcome.Failed ? Theme.Bad : null,
                Icon          = glyph,
                IconColor     = tint,
                Tooltip       = (e.GamePath ?? e.Label) + (e.Source != null ? "\n\nClick to open its set-up." : string.Empty),
            }, new Vector2(width, tileH));
            if (result.Clicked && _builds.TargetOf(e) is { } target)
                _session.Focus(target);
        });
        ImGui.EndChild();
    }

    private static string CategoryTitle(BuildCategory category) => category switch
    {
        BuildCategory.Model    => "Models",
        BuildCategory.Texture  => "Textures",
        BuildCategory.Variant  => "Variants",
        BuildCategory.Material  => "Materials",
        BuildCategory.Animation => "Animations",
        BuildCategory.Effect    => "Effects",
        BuildCategory.File      => "Files and swaps",
        _                       => "Mod metadata",
    };

    private void OpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _session.Notify($"Could not open the folder: {ex.Message}", Severity.Error);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Inspector — pre-flight checklist
    // ─────────────────────────────────────────────────────────────────────────

    public void DrawInspector()
    {
        Lu.SectionHeader("Checklist");
        Lu.Tooltip("Checked against your set-up and the files on disk. Click a line to go to it.");

        int errors   = PortValidator.Count(_session.Issues, Severity.Error);
        int warnings = PortValidator.Count(_session.Issues, Severity.Warning);
        if (errors + warnings > 0)
        {
            ImGui.TextColored(errors > 0 ? Theme.Bad : Theme.Warn, $"{errors} error(s), {warnings} warning(s)");
            ImGui.Spacing();
        }

        IssueList.Draw(_session.Issues, _session.Focus);

        ImGui.Spacing();
        ImGui.Spacing();
        Lu.SectionHeader("What gets built");
        var items = _session.Items;
        int models    = items.Sum(i => i.Models.Count);
        int materials = items.Sum(i => i.Materials.Count);
        int mtrls     = items.Sum(i => i.Materials.Count * i.Subject.MaterialRaces(i.Models).Count);
        int textures  = items.Sum(i => i.Materials.Sum(m => m.Textures.Count));
        int variants  = items.Sum(i => i.Materials.Sum(m => m.Textures.Count(t => t.UseVariants && !t.UseWhiteDummy)));
        Row(FontAwesomeIcon.Boxes,   $"{items.Count} item(s)");
        Row(FontAwesomeIcon.Cube,    $"{models} race model(s)");
        Row(FontAwesomeIcon.Palette, $"{mtrls} material file(s) from {materials} material(s)");
        Row(FontAwesomeIcon.Image,   $"{textures} texture slot(s){(variants > 0 ? $", {variants} with variants" : "")}");
        var groups = _session.Groups.Where(g => PortSession.PickNames(g).Any()).ToList();
        Row(FontAwesomeIcon.ListUl,  groups.Count == 0
            ? "Default files only, no option groups"
            : $"{groups.Count} group(s) with {groups.Sum(g => PortSession.PickNames(g).Count())} option(s): {string.Join(", ", groups.Select(g => g.Name))}");
    }

    private static void Row(FontAwesomeIcon icon, string text)
    {
        Lu.Icon(icon, Theme.Muted);
        ImGui.SameLine(Theme.S(28));
        ImGui.TextUnformatted(text);
    }
}
