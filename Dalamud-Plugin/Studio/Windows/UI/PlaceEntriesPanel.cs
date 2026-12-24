using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Ui;
using ResourceKinds = InstantEdit.Studio.Models.Resources.ResourceKinds;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>
/// The file swaps and metadata entries of an option (and in the build window its loose files), in the inspectors of both
/// windows: a list with a search, and a box to add or change each kind.
/// </summary>
internal sealed class PlaceEntriesPanel(GameDataService gameData)
{
    private const string FileBoxId = "File##StudioEntryFile";
    private const string SwapBoxId = "File swap##StudioEntrySwap";
    private const string MetaBoxId = "Metadata##StudioEntryMeta";

    /// <summary>A mod can have thousands of entries: past this many the search finds the rest.</summary>
    private const int MostShown = 60;

    private string _search = string.Empty;
    private string? _readId;
    private int _readRevision;
    private string _readSearch = string.Empty;
    private IReadOnlyList<PlaceEntry> _all = [];
    private List<PlaceEntry> _shown = [];

    // The box that is open: the place and the entry it changes (null for a new one), and what is typed.
    private string? _openBox;
    private IPlaceEntries? _place;
    private string? _was;
    private string? _refused;
    private string _path = string.Empty;
    private string _target = string.Empty;

    // Dropped files no game path is sure for, asked about one after the other.
    private readonly Queue<PackFile> _ask = new();
    private string _source = string.Empty;

    private readonly MetaEntryEditor _meta = new(gameData);

    // What the game has at the path being typed, looked up once per text.
    private string _checked = string.Empty;
    private bool _checkedThere;

    /// <summary>The entries of <paramref name="place"/>, under a header of their own.</summary>
    public void Draw(IPlaceEntries place)
    {
        ImGui.PushID("placeentries");
        Read(place);

        Lu.SectionHeader(place.TakesFiles ? "Files, swaps and metadata" : "File swaps and metadata", _all.Count > 0 ? _all.Count.ToString() : null);
        if (_all.Count > 8 || _search.Length > 0)
            Lu.SearchBox("##entrysearch", ref _search, "Search these entries");
        foreach (var entry in _shown.Take(MostShown))
            DrawRow(place, entry);
        if (_shown.Count > MostShown)
            Lu.Hint($"{_shown.Count - MostShown} more. Search to find them.");
        else if (_shown.Count == 0 && _search.Length > 0)
            Lu.Hint("No matches.");

        ImGui.Spacing();
        if (place.TakesFiles)
        {
            var zone = DropZone.Draw("entryfiles", "Drop files here to add them, or click to browse", FontAwesomeIcon.Plus,
                new Vector2(ImGui.GetContentRegionAvail().X, Theme.T(44)), new FileDropRule(FileDrop.RejectForAdding, _ => { }));
            if (zone.Dropped is { } dropped)
                AddFiles(place, dropped.All);
            else if (zone.Clicked)
                LocalWidgets.Dialogs.OpenFileDialog("Add files to the mod", ".*", (ok, picked) => { if (ok) AddFiles(place, picked); }, 64);
        }
        float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2;
        if (Lu.IconTextButton(FontAwesomeIcon.ExchangeAlt, "Add file swap", "Loads another game file in place of one.", half))
            OpenSwap(place, null);
        ImGui.SameLine();
        if (Lu.IconTextButton(FontAwesomeIcon.SlidersH, "Add metadata", "What a piece hides, race models, variants, body sizes and more.", half))
            OpenMetadata(place, null);

        if (_openBox == null && _ask.Count > 0 && !ImGui.IsPopupOpen(FileBoxId))
            AskNext();
        if (_openBox != null)
        {
            ImGui.OpenPopup(_openBox);
            _openBox = null;
        }
        DrawFileBox();
        DrawSwapBox();
        DrawMetadataBox();
        ImGui.PopID();
    }

    /// <summary>Adds dropped files to a place; the ones without a sure game path are asked about.</summary>
    public void AddFiles(IPlaceEntries place, IEnumerable<string> dropped)
    {
        _place = place;
        foreach (var file in place.AddFiles(dropped, gameData.VanillaFiles.Exists))
            _ask.Enqueue(file);
    }

    private void Read(IPlaceEntries place)
    {
        bool other = _readId != place.Id;
        if (other)
        {
            _search = string.Empty;
            _ask.Clear();
        }
        if (!other && _readRevision == place.Revision && _readSearch == _search)
            return;
        if (other || _readRevision != place.Revision)
            _all = place.Read();
        (_readId, _readRevision, _readSearch) = (place.Id, place.Revision, _search);
        _shown = _all.Where(e => e.Matches(_search)).ToList();
    }

    private void DrawRow(IPlaceEntries place, PlaceEntry entry)
    {
        ImGui.PushID($"{entry.Kind}{entry.Key}");
        var icon = entry.Kind switch
        {
            PlaceEntryKind.File => FontAwesomeIcon.File,
            PlaceEntryKind.Swap => FontAwesomeIcon.ExchangeAlt,
            _                   => FontAwesomeIcon.SlidersH,
        };
        Lu.Icon(icon, entry.Problem != null ? Theme.Bad : Theme.Muted);
        ImGui.SameLine(Theme.S(28));

        float trash = ImGui.GetFrameHeight();
        var at = ImGui.GetCursorScreenPos();
        float width = Math.Max(Theme.S(60), ImGui.GetContentRegionAvail().X - trash - ImGui.GetStyle().ItemSpacing.X);
        bool changes = entry.Owner == null && (entry.Json == null || MetaEntryForm.CanEdit(entry.Json));
        if (ImGui.Selectable("##row", false, ImGuiSelectableFlags.None, new Vector2(width, trash)) && changes)
            Open(place, entry);
        Lu.Tooltip(Describe(entry, changes));
        if (ImGui.BeginPopupContextItem("##rowmenu"))
        {
            if (ImGui.MenuItem("Edit", string.Empty, false, changes))
                Open(place, entry);
            if (entry.Kind == PlaceEntryKind.File && ImGui.MenuItem("Pick another file"))
                LocalWidgets.Dialogs.OpenFileDialog($"Replace {entry.Title}", ResourceKinds.DialogFilter(entry.Key),
                    (ok, picked) => { if (ok && picked.Count > 0) PutFile(place, entry.Key, picked[0]); }, 1);
            if (entry.Json == null && ImGui.MenuItem("Copy game path"))
                ImGui.SetClipboardText(entry.Key);
            if (ImGui.MenuItem("Remove", string.Empty, false, entry.Owner == null))
                place.Remove(entry);
            ImGui.EndPopup();
        }

        float text = at.Y + (trash - ImGui.GetTextLineHeight()) / 2;
        var draw = ImGui.GetWindowDrawList();
        var title = ResourceStyle.Fit(entry.Title, width);
        draw.AddText(new Vector2(at.X, text), ImGui.GetColorU32(ImGuiCol.Text), title);
        float used = ImGui.CalcTextSize(title).X + Theme.S(8);
        if (width - used > Theme.S(30))
            draw.AddText(new Vector2(at.X + used, text), ImGui.GetColorU32(entry.Problem != null ? Theme.Bad : Theme.Muted),
                ResourceStyle.Fit(entry.Problem ?? entry.Detail, width - used));

        ImGui.SameLine();
        if (Lu.GhostIconButton("remove", FontAwesomeIcon.Trash, entry.Owner == null ? "Remove" : null, entry.Owner == null))
            place.Remove(entry);
        ImGui.PopID();
    }

    private static string Describe(PlaceEntry entry, bool changes)
    {
        var what = entry.Kind == PlaceEntryKind.Metadata
            ? $"{MetaEntryForm.LabelOf(MetaEntryForm.TypeOf(entry.Json!))}\n{entry.Title}: {entry.Detail}"
            : $"{entry.Key}\n{entry.Detail[..entry.Detail.IndexOf(' ')]} {entry.Source}";
        return entry.Owner != null ? $"{what}\n\nSet by {entry.Owner}. Change it on the item."
             : changes ? $"{what}\n\nClick to edit."
             : $"{what}\n\nThis entry can only be removed here.";
    }

    // ── The boxes ────────────────────────────────────────────────────────────

    private void Open(IPlaceEntries place, PlaceEntry entry)
    {
        switch (entry.Kind)
        {
            case PlaceEntryKind.Swap:
                OpenSwap(place, entry);
                break;
            case PlaceEntryKind.Metadata:
                OpenMetadata(place, entry);
                break;
            default:
                Begin(place, entry.Key, FileBoxId);
                (_path, _source) = (entry.Key, entry.Source);
                break;
        }
    }

    /// <summary>Takes another file for an entry; one it can't take is shown in the entry's box, with the reason.</summary>
    private void PutFile(IPlaceEntries place, string key, string source)
    {
        if (place.SetFile(key, key, source) is not { } why)
            return;
        Begin(place, key, FileBoxId);
        (_path, _source, _refused) = (key, source, why);
    }

    private void Begin(IPlaceEntries place, string? was, string box)
    {
        _place   = place;
        _was     = was;
        _refused = null;
        _openBox = box;
    }

    private void OpenSwap(IPlaceEntries place, PlaceEntry? entry)
    {
        Begin(place, entry?.Key, SwapBoxId);
        (_path, _target) = (entry?.Key ?? string.Empty, entry?.Source ?? string.Empty);
    }

    private void OpenMetadata(IPlaceEntries place, PlaceEntry? entry)
    {
        Begin(place, entry?.Key, MetaBoxId);
        _meta.Start(entry?.Json ?? MetaEntryForm.New(MetaType.Eqp), isNew: entry == null);
    }

    private void AskNext()
    {
        if (_place == null)
            return;
        var file = _ask.Dequeue();
        Begin(_place, null, FileBoxId);
        (_path, _source) = (file.GamePath, file.Source);
    }

    private void DrawFileBox()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(FileBoxId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var key = Confirm.Keys();
        Lu.LabeledValue("File", Path.GetFileName(_source));
        PathField("Game path", "##filepath", ref _path, "chara/equipment/e6012/texture/v01_c0201e6012_top_d.tex", focus: ImGui.IsWindowAppearing());
        if (Buttons(_was == null ? "Add" : "Save", key, _ask.Count > 0 ? "Skip" : "Cancel"))
            Finish(_place!.SetFile(_was, _path, _source));
        if (_ask.Count > 0)
        {
            ImGui.SameLine();
            if (ImGui.Button($"Skip the other {_ask.Count}"))
                _ask.Clear();
        }
        ImGui.EndPopup();
    }

    private void DrawSwapBox()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(SwapBoxId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var key = Confirm.Keys();
        PathField("Replace", "##swapfrom", ref _path, "Game path to replace", focus: ImGui.IsWindowAppearing());
        PathField("With", "##swapto", ref _target, "Game path to load instead", focus: false);
        if (Buttons(_was == null ? "Add" : "Save", key))
            Finish(_place!.SetSwap(_was, _path, _target));
        ImGui.EndPopup();
    }

    private void PathField(string label, string id, ref string path, string hint, bool focus)
    {
        Lu.Label(label);
        ImGui.SetNextItemWidth(Theme.S(460));
        if (focus)
            ImGui.SetKeyboardFocusHere();
        if (ImGui.InputTextWithHint(id, hint, ref path, 256))
            _refused = null;
        if (DroppedGamePaths.Note(path, _ => false, InGame) is not { } note)
            return;
        Lu.Label(string.Empty);
        Lu.Hint(note);
    }

    private bool InGame(string path)
    {
        if (_checked != path)
            (_checked, _checkedThere) = (path, gameData.VanillaFiles.Exists(path));
        return _checkedThere;
    }

    /// <summary>The box's reason for a refusal and its buttons; true when it is to be saved.</summary>
    private bool Buttons(string save, DialogKey key, string cancel = "Cancel", string? problem = null)
    {
        if ((problem ?? _refused) is { } why)
        {
            Lu.Label(string.Empty);
            ImGui.TextColored(Theme.Warn, why);
        }
        ImGui.Spacing();
        bool saved = Lu.PrimaryButton(save, enabled: problem == null, width: Theme.S(120)) || key == DialogKey.Confirm && problem == null;
        ImGui.SameLine();
        if (ImGui.Button(cancel, new Vector2(Theme.S(100), 0)) || key == DialogKey.Cancel)
            ImGui.CloseCurrentPopup();
        return saved;
    }

    private void Finish(string? refused)
    {
        _refused = refused;
        if (refused == null)
            ImGui.CloseCurrentPopup();
    }

    private void DrawMetadataBox()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(MetaBoxId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var key = Confirm.Keys(fieldFirst: true);
        var type = MetaEntryForm.TypeOf(_meta.Json);
        Lu.Label("Kind", MetaEntryForm.Kinds.FirstOrDefault(k => k.Type == type)?.Help);
        if (_was != null)
            ImGui.TextUnformatted(MetaEntryForm.LabelOf(type));
        else
            DrawKind(type);

        if (_meta.Draw())
            _refused = null;

        if (Buttons(_was == null ? "Add" : "Save", key, problem: MetaEntryForm.Problem(_meta.Json)))
            Finish(_place!.SetMetadata(_was, _meta.Json));
        ImGui.EndPopup();
    }

    private void DrawKind(MetaType type)
    {
        ImGui.SetNextItemWidth(Theme.S(320));
        var picked = type;
        if (ImGui.BeginCombo("##kind", MetaEntryForm.LabelOf(type), ImGuiComboFlags.HeightLarge))
        {
            foreach (var kind in MetaEntryForm.Kinds)
            {
                if (ImGui.Selectable(kind.Label, kind.Type == type))
                    picked = kind.Type;
                Lu.Tooltip(kind.Help);
            }
            ImGui.EndCombo();
        }
        if (LinkUi.ComboWheel.Scroll(MetaEntryForm.Kinds.Select(k => k.Type).ToList(), type, out var turned))
            picked = turned;
        if (picked == type)
            return;
        _meta.Start(MetaEntryForm.New(picked), isNew: true);
        _refused = null;
    }
}
