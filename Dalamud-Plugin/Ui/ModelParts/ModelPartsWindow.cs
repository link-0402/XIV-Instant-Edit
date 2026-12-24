using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.History;
using InstantEdit.Services.ModelParts;
using InstantEdit.Studio.Services.Resources;
using InstantEdit.Ui.Timeline;

namespace InstantEdit.Ui.ModelParts;

/// <summary>
/// The Model parts window: a worn model's parts, which can be hidden, removed, split and given toggles, saved into its mod or as a new one.
/// Opened from a model's row in On Screen. Draws on the framework thread; reads and saves run on tasks polled here.
/// </summary>
internal sealed partial class ModelPartsWindow : LinkUi.ToolWindow, IDisposable
{
    private const string WindowId = "###InstantEditModelParts";
    private const string SwitchPopup = "Unsaved changes##model-parts-switch";

    private readonly ModelPartsService service;
    private readonly ShortcutKeys keys;
    private readonly IPluginLog log;
    private readonly Action<ResourceView, ActorView> editInBlender;
    private readonly HistoryButton undo;

    // The row the model was opened from, and one to open once the user says so.
    private (ResourceView Row, ActorView Actor)? opened;
    private (ResourceView Row, ActorView Actor)? waiting;
    private bool openSwitch;

    private ModelPartsTarget? target;
    private Task<ModelPartsItem>? loading;
    private ModelPartsItem? item;
    private string loadError = string.Empty;
    private bool blenderCanEdit;

    // The item's other files, and how many of them the edit fits.
    private CancellationTokenSource? othersCancel;
    private Task<IReadOnlyList<ItemModel>>? readingOthers;
    private IReadOnlyList<ItemModel>? others;
    private Task<int>? matching;
    private int matchedRevision = -1;
    private int matches;

    private bool previewOn = true;
    private int previewedRevision = -1;
    private Task? previewing;
    private string previewError = string.Empty;

    private bool adding;
    private bool custom;
    private int letter;
    private string toggleName = string.Empty;
    private bool toggleOn = true;

    private float belowHeight;

    /// <param name="editInBlender">Sends a model to Blender, for the ones that can't be edited here.</param>
    internal ModelPartsWindow(ModelPartsService service, ShortcutKeys keys, HistoryLog history, Func<HistoryUndoFlow?> historyFlow, Action<ResourceView, ActorView> editInBlender,
        IPluginLog log)
        : base("Model parts" + WindowId)
    {
        this.service = service;
        this.keys = keys;
        this.editInBlender = editInBlender;
        this.log = log;
        undo = new HistoryButton(history, historyFlow, "model-parts-undo", UndoEnded);
        Size = new Vector2(480, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(420, 360), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
        AllowPinning = true;
        AllowBackgroundBlur = true;
    }

    // ── Opening ──────────────────────────────────────────────────────────────

    /// <summary> Opens the model of an On Screen row; unsaved changes to another one are asked about first. </summary>
    public void Open(ResourceView row, ActorView actor)
    {
        if (actor.Entity is not { } entity)
            return;
        IsOpen = true;
        BringToFront();
        // A save that ended while the window was closed.
        PollSave();
        if (Busy)
            return;
        if (item is { Draft.Changed: true } open)
        {
            // Closing the window keeps its edits for the same model. After a failed save the model may have to be read again.
            if (!saveFailed && open.Target.ObjectIndex == entity.ObjectIndex && string.Equals(open.Target.GamePath, row.GamePath, StringComparison.OrdinalIgnoreCase))
                return;
            waiting = (row, actor);
            openSwitch = true;
            return;
        }
        Begin(row, actor);
    }

    private void Begin(ResourceView row, ActorView actor)
    {
        opened = (row, actor);
        var model = actor.RootsByModel.SelectMany(root => root.Flattened)
            .FirstOrDefault(other => other.IsModel && string.Equals(other.GamePath, row.GamePath, StringComparison.OrdinalIgnoreCase)) ?? row;
        ClearResult();
        Load(new ModelPartsTarget(actor.Entity!.ObjectIndex, row.GamePath, UiText.Safe(row.DisplayName, "Model"), Resources(model)));
    }

    /// <summary> The game paths of the model's materials and textures. The body's stay the user's own. </summary>
    private static IReadOnlyList<string> Resources(ResourceView model)
        => [.. model.Children.Where(child => (child.Kinds & ResourceKinds.Material) != 0 && !ResourceViews.IsBodyMaterial(child) && SharedMaterials.NoteFor(child.GamePath) is null)
            .SelectMany(material => material.Children.Where(child => (child.Kinds & ResourceKinds.Texture) != 0).Prepend(material))
            .Select(row => row.GamePath).Where(path => path.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary> Reads the model as the character's collection has it now. </summary>
    private void Load(ModelPartsTarget next)
    {
        // The last preview goes first, with a redraw of the character it was on.
        var last = target?.ObjectIndex ?? next.ObjectIndex;
        Forget();
        target = next;
        Subtitle = next.ItemName;
        loading = Task.Run(async () =>
        {
            await service.StopAsync(last).ConfigureAwait(false);
            return await service.ReadAsync(next).ConfigureAwait(false);
        });
    }

    private void Forget()
    {
        othersCancel?.Cancel();
        othersCancel = null;
        StopPicking();
        (item, others, readingOthers, matching) = (null, null, null, null);
        (matches, matchedRevision, previewedRevision) = (0, -1, -1);
        outlines = new();
        loadError = previewError = string.Empty;
        blenderCanEdit = adding = savingAs = alsoOthers = saveFailed = false;
    }

    public override void OnClose()
    {
        StopPicking();
        // Also when a preview is still on its way: the stop waits for it.
        if (target is { } shown && saving == null)
            _ = service.StopAsync(shown.ObjectIndex).ContinueWith(task =>
            {
                if (task.Exception is { } e)
                    log.Warning(e.GetBaseException(), "Could not end the model parts preview.");
            }, TaskScheduler.Default);
        previewedRevision = -1;
        if (item is { Draft.Changed: false })
        {
            Forget();
            (target, opened) = (null, null);
        }
    }

    public void Dispose()
    {
        othersCancel?.Cancel();
        service.Dispose();
    }

    // ── Drawing ──────────────────────────────────────────────────────────────

    private bool Busy => saving != null || undo.Pending;

    protected override void DrawContent()
    {
        if (undo.Flow is { } flow)
            HistoryPrompt.Draw(flow, undo.Owner);
        undo.Poll();
        Poll();
        DrawSwitch();
        if (loading != null)
        {
            Lu.Hint("Reading the model.");
            return;
        }
        if (loadError.Length > 0)
        {
            Lu.HintWrapped(loadError);
            if (blenderCanEdit && opened is { } from && Lu.IconTextButton(FontAwesomeIcon.Cube, "Edit in Blender"))
                editInBlender(from.Row, from.Actor);
            DrawResult();
            return;
        }
        if (item is not { } open)
        {
            Lu.EmptyState(FontAwesomeIcon.PuzzlePiece, "No model open", "Open a model from its menu in On Screen.");
            return;
        }
        var draft = open.Draft;
        hovered = null;
        using (Lu.Disabled(Busy))
        {
            DrawTop(open);
            DrawList(draft, Math.Max(Theme.Scaled(130), ImGui.GetContentRegionAvail().Y - belowHeight));
            var top = ImGui.GetCursorPosY();
            DrawActions(draft);
            if (adding)
                DrawAdd(draft);
            DrawToggles(draft);
            DrawFooter(open);
            DrawResult();
            belowHeight = ImGui.GetCursorPosY() - top;
        }
        DrawPick(draft, !Busy);
        HandleShortcuts(draft);
        PumpMatches(open);
        PumpPreview(open);
        PumpSight(open);
    }

    private void Poll()
    {
        if (loading is { IsCompleted: true } read)
        {
            loading = null;
            if (read.IsCompletedSuccessfully)
            {
                item = read.Result;
                (custom, letter) = (item.Draft.FreeLetters.Count == 0, 0);
                othersCancel = new CancellationTokenSource();
                readingOthers = service.ReadOthersAsync(item, othersCancel.Token);
                BeginSaveAs(item);
            }
            else
            {
                var error = read.Exception?.GetBaseException();
                blenderCanEdit = error is NotSupportedException;
                loadError = error is NotSupportedException or IOException ? error.Message : "The model can't be read.";
                if (error is not (NotSupportedException or IOException))
                    log.Warning(error, "Could not open a model in the Model parts window.");
            }
        }
        if (readingOthers is { IsCompleted: true } listed)
        {
            readingOthers = null;
            if (listed.IsCompletedSuccessfully)
            {
                others = listed.Result;
                item?.Draft.Take(others.SelectMany(other => other.Tags ?? []));
            }
            else if (!listed.IsCanceled)
            {
                log.Warning(listed.Exception?.GetBaseException(), "Could not read the item's other models.");
                Say("The mod's other models can't be read, so it can only be saved as a new mod.", true);
            }
        }
        if (matching is { IsCompleted: true } counted)
        {
            matching = null;
            matches = counted.IsCompletedSuccessfully ? counted.Result : 0;
        }
        if (previewing is { IsCompleted: true } shown)
        {
            previewing = null;
            previewError = shown.IsCompletedSuccessfully ? string.Empty : shown.Exception?.GetBaseException().Message ?? "The preview can't be shown.";
        }
        PollSave();
    }

    private void DrawSwitch()
    {
        if (openSwitch)
        {
            openSwitch = false;
            ImGui.OpenPopup(SwitchPopup);
        }
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(SwitchPopup, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        ImGui.TextUnformatted($"{target?.ItemName} has unsaved changes.");
        ImGui.Spacing();
        if (waiting is not { } next)
            ImGui.CloseCurrentPopup();
        else if (Lu.DangerButton("Discard them"))
        {
            waiting = null;
            ImGui.CloseCurrentPopup();
            Begin(next.Row, next.Actor);
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
        {
            waiting = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void HandleShortcuts(ModelPartsDraft draft)
    {
        if (Busy || !ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            return;
        keys.Claim();
        if (keys.UndoRedo() is not { } back)
            return;
        if (back)
            draft.Undo();
        else
            draft.Redo();
    }

    private void DrawTop(ModelPartsItem open)
    {
        var draft = open.Draft;
        var frame = ImGui.GetFrameHeight();
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var buttons = ImGui.CalcTextSize("Pick on character").X + 2 * ImGui.GetStyle().FramePadding.X + 2 * (frame + spacing);
        var text = open.Mod is { } mod ? $"{open.Target.ItemName} in {mod.Name}" : $"{open.Target.ItemName}, game item";
        var start = ImGui.GetCursorScreenPos();
        var room = Math.Max(1, ImGui.GetContentRegionAvail().X - buttons - spacing);
        ImGui.AlignTextToFramePadding();
        ImGui.PushClipRect(start, start + new Vector2(room, frame), true);
        Lu.Muted(text);
        ImGui.PopClipRect();
        if (ImGui.CalcTextSize(text).X > room)
            Lu.Tooltip(text);
        ImGui.SetCursorScreenPos(start with { X = start.X + room + spacing });
        Lu.ToggleButton("Pick on character", ref picking);
        Lu.Tooltip("Click parts on the character. Esc stops.");
        ImGui.SameLine();
        if (Lu.IconButton("##model-parts-undo", FontAwesomeIcon.Undo, "Undo (Ctrl+Z)", draft.CanUndo))
            draft.Undo();
        ImGui.SameLine();
        if (Lu.IconButton("##model-parts-redo", FontAwesomeIcon.Redo, "Redo (Ctrl+Y)", draft.CanRedo))
            draft.Redo();
    }

    // ── Parts ────────────────────────────────────────────────────────────────

    private void DrawList(ModelPartsDraft draft, float height)
    {
        using var child = ImRaii.Child("##model-parts-list", new Vector2(0, height), true);
        if (!child.Success)
            return;
        var parts = draft.Parts.ToList();
        if (parts is [{ Removed: false } only] && draft.Pieces(only) > 1)
        {
            ImGui.AlignTextToFramePadding();
            Lu.Muted("The whole model is one part.");
            ImGui.SameLine();
            if (Lu.IconTextButton(FontAwesomeIcon.Cut, "Split into pieces"))
            {
                draft.Select(parts);
                draft.Split();
                parts = [.. draft.Parts];
            }
        }
        string? material = null;
        foreach (var part in parts)
        {
            if (part.Material != material)
            {
                if (material != null)
                    ImGui.Spacing();
                material = part.Material;
                Lu.Muted(ModelPartsViews.Material(material));
            }
            DrawPart(draft, part);
        }
    }

    private void DrawPart(ModelPartsDraft draft, DraftPart part)
    {
        using var id = ImRaii.PushId(part.Id);
        var frame = ImGui.GetFrameHeight();
        var hidden = draft.Hidden(part);
        if (Lu.GhostIconButton("##eye", hidden || part.Removed ? FontAwesomeIcon.EyeSlash : FontAwesomeIcon.Eye, part.Removed ? null : hidden ? "Show" : "Hide on the character", !part.Removed))
            draft.SetHidden(part, !hidden);
        if (ImGui.IsItemHovered())
            hovered = part;
        ImGui.SameLine();
        var start = ImGui.GetCursorScreenPos();
        if (ImGui.Selectable("##row", draft.Selected(part), ImGuiSelectableFlags.AllowItemOverlap, new Vector2(0, frame)))
            draft.Click(part, keys.Ctrl);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
            hovered = part;
        var below = ImGui.GetCursorScreenPos();

        ImGui.SetCursorScreenPos(start);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(part.Removed || hidden ? Theme.Muted : Theme.Text, part.Id);
        if (part.Removed)
        {
            var (min, max) = (ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
            var middle = (min.Y + max.Y) / 2;
            ImGui.GetWindowDrawList().AddLine(min with { Y = middle }, max with { Y = middle }, ImGui.GetColorU32(Theme.Muted));
        }
        ImGui.SameLine();
        ImGui.SetCursorScreenPos(start with { X = start.X + Theme.Scaled(52) });
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, FormattableString.Invariant($"{part.TriangleCount:N0} tris"));
        if (draft.Pieces(part) is > 1 and var pieces && !part.Removed)
        {
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Hint, $"{pieces} pieces");
        }
        if (part.Removed)
        {
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Error, "Removed");
        }
        else
        {
            foreach (var toggle in draft.Toggles.Where(toggle => part.Attributes.Contains(toggle.Tag)).ToList())
            {
                ImGui.SameLine(0, Theme.Gap);
                if (ImGui.SmallButton($"{toggle.Name}##{toggle.Tag}"))
                    draft.TakeOff(part, toggle);
                Lu.Tooltip("Click to take it off this part");
            }
            if (draft.AutoHides(part) is { } reason)
            {
                ImGui.SameLine(0, Theme.Gap);
                ImGui.TextColored(Theme.Hint, "auto-hide");
                Lu.Tooltip(reason);
            }
        }
        ImGui.SetCursorScreenPos(below);
    }

    private void DrawActions(ModelPartsDraft draft)
    {
        Lu.Hint(ModelPartsViews.Selection(draft));
        var problem = draft.ToggleProblem;
        if (Lu.IconTextButton(FontAwesomeIcon.Tag, "Add toggle", problem, enabled: problem == null))
            adding = !adding;
        ImGui.SameLine();
        if (draft.SelectionRemoved)
        {
            if (Lu.IconTextButton(FontAwesomeIcon.TrashRestore, "Restore"))
                draft.Restore();
        }
        else
        {
            var stays = draft.Selection.Count == 0 ? "Select a part first" : draft.RemoveProblem;
            if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove", stays, enabled: stays == null))
                draft.Remove();
        }
        ImGui.SameLine();
        if (Lu.IconTextButton(FontAwesomeIcon.Cut, "Split", "Splits a part into its loose pieces", enabled: draft.CanSplit))
            draft.Split();
    }

    // ── Toggles ──────────────────────────────────────────────────────────────

    private void DrawAdd(ModelPartsDraft draft)
    {
        ImGui.Spacing();
        using var id = ImRaii.PushId("add-toggle");
        if (draft.Toggles.Count > 0)
        {
            Lu.Label("Use");
            foreach (var toggle in draft.Toggles.ToList())
            {
                using (Lu.Disabled(draft.ToggleProblem != null))
                    if (ImGui.Button($"{toggle.Name}##{toggle.Tag}"))
                    {
                        draft.UseToggle(toggle);
                        adding = false;
                    }
                ImGui.SameLine();
                // The next one starts a new line when it wouldn't fit.
                if (ImGui.GetContentRegionAvail().X < Theme.Scaled(110))
                {
                    ImGui.NewLine();
                    Lu.Label(string.Empty);
                }
            }
            Lu.Muted("or make a new one");
        }
        var letters = draft.FreeLetters;
        var blocked = draft.RegularProblem ?? (letters.Count == 0 ? "No letter is free" : null);
        custom |= blocked != null;
        Lu.Label("Kind");
        using (Lu.Disabled(blocked != null))
            if (ImGui.RadioButton("Regular", !custom))
                custom = false;
        if (blocked == null)
            Lu.Tooltip("Uses the item's own variants, like the game's toggles");
        ImGui.SameLine();
        if (ImGui.RadioButton("Custom", custom))
            custom = true;
        Lu.Tooltip("Any number of them, needs Penumbra");
        if (blocked != null)
        {
            ImGui.SameLine();
            Lu.Hint(blocked);
        }
        if (!custom)
        {
            letter = Math.Clamp(letter, 0, letters.Count - 1);
            Lu.LabeledCombo("Letter", "##letter", ref letter, [.. letters.Select(free => char.ToUpperInvariant(free).ToString())], width: Theme.Scaled(70));
        }
        var tag = custom ? draft.CustomTag(toggleName) : draft.RegularPrefix + letters[letter];
        Lu.LabeledInput("Name", "##name", ref toggleName, 60, width: Math.Max(Theme.Scaled(80), ImGui.GetContentRegionAvail().X - Theme.LabelWidth - ImGui.CalcTextSize(tag).X - Theme.Scaled(12)));
        ImGui.SameLine();
        Lu.Hint(tag);
        Lu.Label(string.Empty);
        Lu.Checkbox("On by default", ref toggleOn);
        var problem = draft.ToggleProblem ?? draft.NameProblem(toggleName);
        if (Lu.PrimaryButton("Add toggle", enabled: problem == null))
        {
            draft.AddToggle(toggleName, custom ? null : letters[letter], toggleOn);
            (toggleName, toggleOn, adding, letter) = (string.Empty, true, false, 0);
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            adding = false;
        if (problem != null)
        {
            ImGui.SameLine();
            Lu.Hint(problem);
        }
    }

    private static void DrawToggles(ModelPartsDraft draft)
    {
        if (!draft.Supported)
            return;
        ImGui.Spacing();
        Lu.SectionHeader("Toggles");
        if (draft.Toggles.Count == 0)
        {
            Lu.Hint("No toggles yet");
            return;
        }
        using var table = ImRaii.Table("##model-parts-toggles", 4, ImGuiTableFlags.SizingFixedFit);
        if (!table.Success)
            return;
        ImGui.TableSetupColumn("##name", ImGuiTableColumnFlags.WidthStretch);
        foreach (var toggle in draft.Toggles.ToList())
        {
            using var id = ImRaii.PushId(toggle.Tag);
            var parts = draft.PartsOf(toggle).ToList();
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (ImGui.Selectable($"{toggle.Name}##select", false, ImGuiSelectableFlags.None, new Vector2(0, ImGui.GetFrameHeight())))
                draft.Select(parts);
            Lu.Tooltip($"{toggle.Tag}\nClick to select its parts");
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            Lu.Muted(ModelPartsViews.Parts(parts.Count));
            ImGui.TableNextColumn();
            var on = toggle.On;
            if (toggle.Ours && Lu.Checkbox("On by default", ref on))
                draft.SetOn(toggle, on);
            ImGui.TableNextColumn();
            if (Lu.GhostIconButton("##delete", FontAwesomeIcon.Times, "Delete toggle"))
                draft.DeleteToggle(toggle);
        }
    }

    // ── Preview ──────────────────────────────────────────────────────────────

    /// <summary> Counts the other files the edit fits, one count at a time. </summary>
    private void PumpMatches(ModelPartsItem open)
    {
        if (matching != null || others is not { Count: > 0 } files || matchedRevision == open.Draft.EditRevision || Busy)
            return;
        matchedRevision = open.Draft.EditRevision;
        if (!open.Draft.Changed)
        {
            matches = 0;
            return;
        }
        var writes = open.Draft.Writes();
        var token = othersCancel?.Token ?? default;
        matching = Task.Run(() => ModelPartsMod.Matches(open.Draft.File, writes, files, token), token);
    }

    /// <summary> Shows the edit on the character once no control is held, or takes the preview off when nothing is hidden. </summary>
    private void PumpPreview(ModelPartsItem open)
    {
        if (previewing != null || Busy || ImGui.IsAnyItemActive())
            return;
        var wanted = previewOn ? open.Draft.Revision : -1;
        if (wanted == previewedRevision)
            return;
        previewedRevision = wanted;
        if (previewOn && open.Draft.PreviewWrites() is { } writes)
            previewing = service.ShowAsync(open, writes);
        else if (service.Previewing)
            previewing = service.StopAsync(open.Target.ObjectIndex);
    }
}
