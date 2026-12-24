using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Library;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows.Studio;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Studio.Windows.Home;

/// <summary>
/// The Mod Browser tab: build a new mod (the build window), import a mod package, open a folder,
/// pick up a recent mod, or open any mod in Penumbra's library (every installed mod as a tile) in
/// a window of its own.
/// </summary>
internal sealed class LibraryView
{
    // In LibraryOrder's order.
    private static readonly string[] SortLabels = { "Name", "Recently changed", "Author", "Size", "Date added", "Last configured" };

    private readonly StudioHost _host;
    private readonly ModLibrary _library;
    private readonly TextureThumbnailCache _thumbs;

    // In SearchIn's order.
    private static readonly string[] SearchInLabels =
    {
        "Name, author, tag or folder", "Name", "Author", "Tag", "Folder", "Anything it changes", "Item", "Emote", "Face", "Hair", "Standing idle",
        "Ground sit", "Chair sit",
    };
    private static readonly string[] SearchHints =
    {
        "Search your mods", "Search mod names", "Search authors", "Search tags", "Folder in Penumbra (Gear/Shoes)",
        "Item, emote, face, hair or pose", "Item name or model ID (e6016)", "Emote name",
        "Race, gender and face number", "Race, gender and hair number", "Race or pose number", "Race or pose number", "Race or pose number",
    };
    private static readonly string[] ShowLabels = { "All mods", "Active", "Disabled", "Not enabled anywhere", "Duplicates" };
    private const int ShowActive = 1, ShowDisabled = 2, ShowUnused = 3, ShowDuplicates = 4;

    private string _search = string.Empty;
    private string? _picked;   // the exact label picked from the list button, which _search then shows
    private int _searchIn;
    private int _show;
    private string? _error;

    // The filtered, sorted list, kept until the listing, the search, the sort, a filter or the scans' results change.
    private IReadOnlyList<InstalledMod>? _source;
    private ShownFor _shownFor;
    private List<InstalledMod> _shown = new();
    private string _status = string.Empty;

    private readonly record struct ShownFor(string Search, string? Picked, int SearchIn, int Show, LibraryOrder Order, bool Descending, int Revision);

    // What the list button offers, kept until another kind is searched or the mods are read again.
    private const string ChoicesPopupId = "##librarychoices";
    private IReadOnlyDictionary<string, IReadOnlyList<ChangeTag>>? _choicesFrom;
    private SearchIn _choicesKind;
    private IReadOnlyList<ChangeChoice> _choices = [];
    private string _choiceSearch = string.Empty;
    private (IReadOnlyList<ChangeChoice> From, string Search, IReadOnlyList<ChangeChoice> Rows)? _choiceRows;

    // The tile whose right-click menu is open.
    private InstalledMod? _menuFor;
    private IReadOnlyList<InstalledMod> _menuCopies = [];
    private bool _menuRecent;
    private bool _openMenu;

    private const string DeletePopupId = "Delete mod##library";
    private InstalledMod? _deleteFor, _deleting;

    public LibraryView(StudioHost host)
    {
        _host    = host;
        _library = host.Library;
        _thumbs  = host.Thumbnails;
    }

    public void Draw()
    {
        Theme.TileScale = Math.Clamp(_host.Configuration.TileScale, 0.75f, 1.6f);
        FileDrop.BeginExternalSource();

        bool penumbra = _host.PenumbraIpc.IsAvailable;
        if (penumbra && _library.InstalledStale && !_library.IsListing)
            _library.RefreshInstalled();
        if (penumbra)
            _library.RefreshConfigured();

        ImGui.Spacing();
        ImGui.TextColored(Theme.Muted, "Build a new mod from your own files, or open a Penumbra mod to inspect and edit it.");
        ImGui.Spacing();

        DrawActions(penumbra);
        ImGui.Spacing();

        if (_error != null)
        {
            ImGui.TextColored(Theme.Bad, _error);
            ImGui.Spacing();
        }
        if (_library.IsInstalling)
        {
            Lu.Icon(FontAwesomeIcon.Hourglass, Theme.Accent);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Accent, "Penumbra is importing the package. It will open when done.");
            ImGui.SameLine();
            if (Lu.IconButton("forgetimports", FontAwesomeIcon.Times, "Dismiss"))
                _library.ForgetImports();
            ImGui.Spacing();
        }
        if (_host.Jobs.Status is { } status)
        {
            ImGui.TextColored(status.Severity switch { Severity.Error => Theme.Bad, Severity.Warning => Theme.Warn, _ => Theme.Accent }, status.Text);
            ModJobItems.CancelButton(_host);
            ImGui.Spacing();
        }
        DrawRecent();

        if (!penumbra)
        {
            ImGui.Spacing();
            Lu.Icon(FontAwesomeIcon.ExclamationTriangle, Theme.Warn);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Warn, "Penumbra is not available. You can still open a mod folder.");
        }
        else
        {
            DrawLibrary();
        }
        DrawMenu();
        DrawDelete();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Actions
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawActions(bool penumbra)
    {
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float width = (ImGui.GetContentRegionAvail().X - spacing * 2) / 3;
        var size = new Vector2(width, Tile.Height(detail: true));

        // The build window keeps one modpack at a time, built into a new mod once it is set up.
        var cfg = _host.Configuration;
        int packed = cfg.ModpackItems.Count;
        var buildAt = ImGui.GetCursorScreenPos();
        var build = Tile.Draw(new TileSpec
        {
            Id        = "build",
            Title     = packed > 0 ? "Continue building" : "Build a new mod",
            Subtitle  = packed > 0
                ? $"{(string.IsNullOrWhiteSpace(cfg.ModName) ? "Your modpack" : cfg.ModName)} · {packed} item(s)"
                : "Gear, features, weapons or animations from your own files",
            Detail    = "Set up your files, then build into Penumbra",
            Icon      = FontAwesomeIcon.Hammer,
            IconColor = Theme.Accent,
        }, size);
        TourTargets.MarkRect(TourTargetIds.LibBuildTile, buildAt, buildAt + size);
        if (build.Clicked)
            _host.OpenBuild();

        using (Lu.Disabled(!penumbra))
        {
            ImGui.SameLine(0, spacing);
            var import = Tile.Draw(new TileSpec
            {
                Id = "import", Title = "Import a mod package", Subtitle = ".pmp, .ttmp or .ttmp2",
                Detail = "Installs into Penumbra, then opens in a window",
                Icon = FontAwesomeIcon.FileImport, IconColor = Theme.Accent,
                Drop = new FileDropRule(p => p.Files.Count == 1 && IsPackage(p.Files[0]) ? null : "Drop one .pmp, .ttmp or .ttmp2 file.", _ => { }),
            }, size);
            if (import.Clicked)
                LocalWidgets.Dialogs.OpenFileDialog("Import a mod package", "Mod packages{.pmp,.ttmp,.ttmp2}", (ok, path) => { if (ok) Install(path); });
            if (import.Dropped is { } dropped)
                Install(dropped.Files[0]);
        }

        ImGui.SameLine(0, spacing);
        var open = Tile.Draw(new TileSpec
        {
            Id = "open", Title = "Open a mod folder", Subtitle = "Any folder with a Penumbra meta.json",
            Detail = "Or drop the folder here",
            Icon = FontAwesomeIcon.FolderOpen, IconColor = Theme.Accent,
            Drop = new FileDropRule(p => p.Folders.Count == 1 ? null : "Drop one mod folder.", _ => { }),
        }, size);
        if (open.Clicked)
            LocalWidgets.Dialogs.OpenFolderDialog("Open a mod folder", (ok, path) => { if (ok) Open(path); });
        if (open.Dropped is { } folder)
            Open(folder.Folders[0]);
    }

    private static bool IsPackage(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".pmp" or ".ttmp" or ".ttmp2";

    private void Install(string path)
    {
        _error = _library.TryInstall(path, out var error) ? null : error;
    }

    private void Open(string folder)
    {
        _error = _host.OpenMod(folder, out var error) ? null : error;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Recent and library
    // ─────────────────────────────────────────────────────────────────────────

    // Which recent folders still exist, looked up every two seconds rather than every frame.
    private List<string> _recent = new();
    private DateTime _recentChecked;

    private void DrawRecent()
    {
        if (DateTime.UtcNow - _recentChecked > TimeSpan.FromSeconds(2))
        {
            _recent = _host.Configuration.RecentProjects.Where(Directory.Exists).Take(4).ToList();
            _recentChecked = DateTime.UtcNow;
        }
        var recent = _recent;
        if (recent.Count == 0)
            return;

        Lu.SectionHeader("Recent");
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float width = (ImGui.GetContentRegionAvail().X - spacing * 3) / 4;
        for (int i = 0; i < recent.Count; i++)
        {
            if (i > 0) ImGui.SameLine(0, spacing);
            var folder = recent[i];
            var installed = _library.Installed?.FirstOrDefault(m => string.Equals(m.FullPath, folder, StringComparison.OrdinalIgnoreCase));
            var result = Tile.Draw(new TileSpec
            {
                Id        = $"recent{i}",
                Title     = installed?.Name ?? Path.GetFileName(folder),
                Subtitle  = installed?.Author is { Length: > 0 } author ? author : Path.GetFileName(folder),
                Icon      = FontAwesomeIcon.History,
                IconColor = Theme.Muted,
                DrawThumb = Image(installed),
                Tooltip   = folder,
            }, new Vector2(width, Tile.Height()));
            if (result.Clicked)
                Open(folder);
            if (result.RightClicked)
            {
                var name = Path.GetFileName(folder);
                OpenMenu(installed ?? new InstalledMod(name, folder, name, string.Empty, [], string.Empty, default), recent: true);
            }
        }
        ImGui.Spacing();
    }

    private void OpenMenu(InstalledMod mod, bool recent)
    {
        _menuFor = mod;
        // Only while Duplicates is on are the copies known to be up to date.
        _menuCopies = _show == ShowDuplicates && _library.Scans.DuplicatesOf is { } copiesOf && copiesOf.TryGetValue(mod.FolderName, out var copies)
            ? _library.Installed?.Where(m => copies.Contains(m.FolderName, StringComparer.OrdinalIgnoreCase)).ToList() ?? []
            : [];
        _menuRecent = recent;
        _openMenu = true;
    }

    private void SetOrder(LibraryOrder order, bool descending)
    {
        _host.Configuration.LibraryOrder = order;
        _host.Configuration.LibraryDescending = descending;
        _host.Configuration.Save();
    }

    /// <summary>A label picked from the list goes with the kind it was picked for; typed text stays for the next one.</summary>
    private void ForgetPicked()
    {
        if (_picked == null)
            return;
        _picked = null;
        _search = string.Empty;
    }

    private void DrawLibrary()
    {
        var installed = _library.Installed;
        ImGui.Spacing();
        Lu.SectionHeader(installed == null ? "Your mods" : $"Your mods ({installed.Count})");

        var scans = _library.Scans;
        var order = _host.Configuration.LibraryOrder;
        bool descending = _host.Configuration.LibraryDescending;
        float spacing0 = ImGui.GetStyle().ItemSpacing.X, button = ImGui.GetFrameHeight();
        bool hasChoices = ChangesIndex.HasChoices((SearchIn)_searchIn);
        // Show, Sort and the buttons keep their width. The box takes the rest, and Search in gives way in a narrow window.
        float rest = ImGui.GetContentRegionAvail().X - Theme.S(170 + 150) - button * (hasChoices ? 3 : 2) - spacing0 * (hasChoices ? 6 : 5);
        float searchInWidth = Math.Max(Theme.S(110),
            Math.Min(ImGui.CalcTextSize(SearchInLabels[0]).X + button + ImGui.GetStyle().FramePadding.X * 2, rest - Theme.S(160)));
        ImGui.SetNextItemWidth(searchInWidth);
        if (Lu.Combo("##searchin", ref _searchIn, SearchInLabels))
            ForgetPicked();
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(Theme.S(120), rest - searchInWidth));
        if (ImGui.InputTextWithHint("##search", SearchHints[_searchIn], ref _search, 256))
            _picked = null;
        ImGui.SameLine();
        if (hasChoices)
        {
            DrawChoices((SearchIn)_searchIn, scans.Changes);
            ImGui.SameLine();
        }
        var collection = _library.PlayerCollection();
        ImGui.SetNextItemWidth(Theme.S(170));
        Lu.Combo("##show", ref _show, ShowLabels);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(collection is { } shownIn
                ? $"Active and Disabled follow {shownIn.Name}, your character's collection."
                : "Active and Disabled follow your character's collection.");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Theme.S(150));
        int sort = (int)order;
        if (Lu.Combo("##sort", ref sort, SortLabels))
            SetOrder((LibraryOrder)sort, LibraryListing.StartsDescending((LibraryOrder)sort));
        ImGui.SameLine();
        if (Lu.IconButton("sortdirection", descending ? FontAwesomeIcon.ArrowDown : FontAwesomeIcon.ArrowUp, "Reverse the order"))
            SetOrder(order, !descending);
        ImGui.SameLine();
        using (Lu.Disabled(_library.IsListing))
        {
            if (Lu.IconButton("refresh", FontAwesomeIcon.SyncAlt, "Refresh the mod list.\nCtrl+click to also re-read every mod's files."))
            {
                if (ImGui.GetIO().KeyCtrl)
                    scans.ForgetAll();
                scans.InvalidateUsage();
                _library.RefreshInstalled();
            }
        }

        if (installed == null)
        {
            Lu.Icon(FontAwesomeIcon.Hourglass, Theme.Muted);
            ImGui.SameLine();
            Lu.Hint("Listing Penumbra's mods");
            return;
        }

        // A filter that needs a scan of the library starts one, and shows its progress until the results are in.
        // The player's collection is always read: every tile shows whether its mod is active there.
        order = _host.Configuration.LibraryOrder;
        descending = _host.Configuration.LibraryDescending;
        var kind = (SearchIn)_searchIn;
        bool needChanges = ChangesIndex.IsChangesSearch(kind);
        bool needActive = _show is ShowActive or ShowDisabled;
        bool needSizes = order == LibraryOrder.Size;
        scans.Need(usage: _show == ShowUnused, duplicates: _show == ShowDuplicates, changes: needChanges, installed,
            sizes: needSizes, activeIn: collection?.Id);
        // Asked before the results, so ones published meanwhile are filtered again.
        int revision = scans.Revision;
        // Usage and duplicates are read again only while their filter is on: without it they may be out of date.
        var usage = _show == ShowUnused ? scans.Usage : null;
        var duplicates = _show == ShowDuplicates ? scans.DuplicatesOf : null;
        // No collection known: no Active set either, not the last one's.
        var active = collection == null ? null : scans.Active;
        var changes = scans.Changes;
        var sizes = scans.Sizes;
        bool unfiltered = (_show == ShowUnused && usage == null) || (_show == ShowDuplicates && duplicates == null) || (needChanges && changes == null)
                       || (needActive && active == null);
        bool waiting = unfiltered || (needSizes && sizes == null);
        var search = _search.Trim();
        var wanted = new ShownFor(search, _picked, _searchIn, _show, order, descending, revision);
        // Until a scan's results are in, the list stays as it was. Only the sizes missing, a search still works
        // (and a saved sort by size starts by name).
        bool stale = !waiting ? !ReferenceEquals(_source, installed) || _shownFor != wanted
            : !unfiltered && (_source == null || _shownFor with { Order = order, Descending = descending, Revision = revision } != wanted);
        if (stale)
        {
            Filter(installed, wanted, usage, active, duplicates, changes, sizes);
        }
        else if (_source != null && !ReferenceEquals(_source, installed))
        {
            _shown = LibraryListing.Kept(_shown, installed);
            _source = installed;
            _shownFor = _shownFor with { Revision = -1 };   // filtered again once the scan is done
        }
        bool kept = waiting && scans.Scanning && _source != null;

        ImGui.AlignTextToFramePadding();
        if (scans.Progress is { } progress)
        {
            Lu.Icon(FontAwesomeIcon.Hourglass, Theme.Accent);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Accent, $"Checking {installed.Count} mods");
            ImGui.SameLine();
            Lu.Hint(progress.Total > 1 ? $"{progress.Phase} ({progress.Current} of {progress.Total})" : progress.Phase);
            ImGui.SameLine();
            if (ImGui.SmallButton("Cancel##scan"))
            {
                // The filters go back to what needs no scan, or the next frame would start it again.
                scans.Cancel();
                _show = 0;
                _searchIn = 0;
                ForgetPicked();
                if (needSizes)
                    SetOrder(LibraryOrder.Name, LibraryListing.StartsDescending(LibraryOrder.Name));
            }
            if (kept)
            {
                ImGui.SameLine();
                Lu.Hint(unfiltered ? "Not filtered yet" : "Not sorted yet");
            }
        }
        else
        {
            Lu.Hint(!waiting ? _status : unfiltered ? "Not filtered yet" : "Not sorted yet");
            if (search.Length > 0 || _show != 0 || needChanges)
            {
                ImGui.SameLine();
                if (Lu.IconTextButton(FontAwesomeIcon.Times, "Clear##filters", "Clear the search and filters"))
                {
                    _search = string.Empty;
                    _picked = null;
                    _searchIn = 0;
                    _show = 0;
                }
            }
        }
        if (waiting && !kept)
        {
            if (scans.Progress == null)
            {
                Lu.Hint(scans.Error
                    ?? (_show == ShowUnused && usage == null ? "Could not get the enabled mods from Penumbra."
                      : needActive && active == null && collection == null ? "Could not get your character's collection from Penumbra."
                      : needActive && active == null && scans.ActiveUnknown ? $"Could not get the enabled mods for {collection?.Name} from Penumbra."
                      : "Waiting for the scan."));
            }
            return;
        }

        if (_shown.Count == 0)
        {
            if (kept)
                return;
            bool unsearched = search.Length == 0 && !needChanges;
            Lu.Hint(installed.Count == 0 ? "Penumbra has no mods yet."
                : usage is { Complete: false } ? "Some collections could not be read. Refresh to try again."
                : _show == ShowDuplicates && unsearched ? "No duplicate mods found."
                : _show == ShowUnused && unsearched ? "Every mod is enabled somewhere."
                : _show == ShowActive && unsearched ? $"No mods are active in {collection?.Name ?? "your collection"}."
                : _show == ShowDisabled && unsearched ? $"Every mod is active in {collection?.Name ?? "your collection"}."
                : "No mods match your search.");
            return;
        }

        if (!ImGui.BeginChild("##library", new Vector2(-1, -1), false))
        {
            ImGui.EndChild();
            return;
        }

        float width = ImGui.GetContentRegionAvail().X;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        int columns = Math.Max(1, (int)((width + spacing) / (Theme.T(300) + spacing)));
        float tileW = (width - spacing * (columns - 1)) / columns;
        float tileH = Tile.Height(detail: true);
        int rowCount = (_shown.Count + columns - 1) / columns;
        if (_rowHeights.Count != rowCount || rowCount > 0 && _rowHeights[0] != tileH)
        {
            _rowHeights.Clear();
            _rowHeights.AddRange(Enumerable.Repeat(tileH, rowCount));
        }
        var shown = _shown;

        VirtualRows.Draw(_rowHeights, row =>
        {
            for (int c = 0; c < columns; c++)
            {
                int index = row * columns + c;
                if (index >= shown.Count)
                    break;
                if (c > 0) ImGui.SameLine(0, spacing);
                DrawMod(shown[index], new Vector2(tileW, tileH), usage, active, collection?.Name, duplicates, needChanges ? changes : null, sizes, kind, search);
            }
        });
        ImGui.EndChild();
    }

    /// <summary>Filters and sorts the installed mods into the list shown, and says how many that are.</summary>
    private void Filter(IReadOnlyList<InstalledMod> installed, ShownFor wanted, ModUsage? usage, IReadOnlySet<string>? active,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? duplicates, IReadOnlyDictionary<string, IReadOnlyList<ChangeTag>>? changes,
        IReadOnlyDictionary<string, long>? sizes)
    {
        var kind = (SearchIn)wanted.SearchIn;
        IEnumerable<InstalledMod> mods = installed;
        if (!ChangesIndex.IsChangesSearch(kind))
        {
            if (wanted.Search.Length > 0)
                mods = mods.Where(m => ChangesIndex.MatchesListing(m, kind, wanted.Search));
        }
        else if (changes != null)
        {
            mods = mods.Where(m => changes.TryGetValue(m.FolderName, out var tags) && Hits(tags, kind, wanted.Search, wanted.Picked));
        }
        if (_show == ShowActive && active != null)
            mods = mods.Where(m => active.Contains(m.FolderName));
        if (_show == ShowDisabled && active != null)
            mods = mods.Where(m => !active.Contains(m.FolderName));
        if (usage != null)
            mods = mods.Where(m => usage.IsUnused(m.FolderName));
        mods = LibraryListing.Sort(mods, wanted.Order, wanted.Descending, sizes);
        if (duplicates != null)
            mods = LibraryListing.BySet(mods, duplicates);
        _shown = mods.ToList();
        _source = installed;
        _shownFor = wanted;

        _status = $"{_shown.Count} of {installed.Count} mods";
        if (usage != null)
            _status += usage.Unread == 0 ? $" · {usage.Collections} {(usage.Collections == 1 ? "collection" : "collections")} read"
                : $" · {usage.Collections} of {usage.Collections + usage.Unread} collections read";
        if (duplicates != null)
        {
            var (sets, extra) = LibraryListing.CountSets(_shown, duplicates);
            _status += $" · {sets} {(sets == 1 ? "set" : "sets")}, {extra} extra {(extra == 1 ? "copy" : "copies")}";
        }
    }

    /// <summary>Whether what a mod changes matches the search: the label picked from the list exactly, else the words typed.</summary>
    private static bool Hits(IReadOnlyList<ChangeTag> tags, SearchIn kind, string search, string? picked)
        => picked != null ? ChangesIndex.MatchesChoice(tags, kind, picked) : ChangesIndex.Matches(tags, kind, search);

    /// <summary>The list button beside the search box: every face, emote or pose the mods change, to pick one.</summary>
    private void DrawChoices(SearchIn kind, IReadOnlyDictionary<string, IReadOnlyList<ChangeTag>>? changes)
    {
        if (Lu.IconButton("choices", FontAwesomeIcon.List, changes == null ? "Reading what your mods change" : "Pick from your mods", changes != null))
        {
            _choiceSearch = string.Empty;
            ImGui.OpenPopup(ChoicesPopupId);
        }
        if (!ImGui.BeginPopup(ChoicesPopupId))
            return;
        if (changes != null && (!ReferenceEquals(_choicesFrom, changes) || _choicesKind != kind))
        {
            _choicesFrom = changes;
            _choicesKind = kind;
            _choices = ChangesIndex.Choices(changes.Values, kind);
        }
        if (_choiceRows is not { } rows || !ReferenceEquals(rows.From, _choices) || rows.Search != _choiceSearch)
            _choiceRows = rows = (_choices, _choiceSearch, ChangesIndex.FindChoices(_choices, _choiceSearch));

        float width = Theme.S(340);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##choicesearch", "Search", ref _choiceSearch, 128);
        if (ImGui.BeginChild("##choices", new Vector2(width, Theme.S(300)), false))
        {
            if (rows.Rows.Count == 0)
                Lu.Hint(_choices.Count == 0 ? "None of your mods change any." : "Nothing matches your search.");
            var clipper = ImGui.ImGuiListClipper();
            try
            {
                clipper.Begin(rows.Rows.Count, -1);
                while (clipper.Step())
                    for (int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                    {
                        var choice = rows.Rows[i];
                        if (!ImGui.Selectable($"{choice.Label}  ({choice.Mods})##{i}", choice.Label == _picked))
                            continue;
                        _picked = _search = choice.Label;
                        ImGui.CloseCurrentPopup();
                    }
                clipper.End();
            }
            finally
            {
                clipper.Destroy();
            }
        }
        ImGui.EndChild();
        ImGui.EndPopup();
    }

    private void DrawDelete()
    {
        if (_deleteFor is { } asked)
        {
            _deleting = asked;
            _deleteFor = null;
            ImGui.OpenPopup(DeletePopupId);
        }
        if (_deleting is { } mod)
            ModJobItems.DeletePopup(_host, DeletePopupId, mod.FullPath, mod.Name);
    }

    /// <summary>The right-click menu of a library tile or a recent mod.</summary>
    private void DrawMenu()
    {
        if (_openMenu)
        {
            ImGui.OpenPopup("##modmenu");
            _openMenu = false;
        }
        if (_menuFor is not { } mod || !ImGui.BeginPopup("##modmenu"))
            return;
        ImGui.TextColored(Theme.Muted, mod.Name);
        ImGui.Separator();
        if (ImGui.MenuItem("Open"))
            Open(mod.FullPath);
        if (ModJobItems.Draw(_host, mod.FullPath, mod.Name, _library.Scans.Active?.Contains(mod.FolderName) == true))
            _deleteFor = mod;
        ImGui.Separator();
        if (ImGui.MenuItem("Open mod folder"))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{mod.FullPath}\"") { UseShellExecute = true });
                _error = null;
            }
            catch (Exception ex)
            {
                _error = $"Could not open folder: {ex.Message}";
            }
        }
        bool penumbra = _host.PenumbraIpc.IsAvailable;
        if (ImGui.MenuItem("Select in Penumbra", string.Empty, false, penumbra))
            _error = _host.PenumbraIpc.OpenModPage(mod.FolderName);
        if (ImGui.MenuItem("Copy folder name"))
            ImGui.SetClipboardText(mod.FolderName);
        if (_menuCopies.Count > 0 && ImGui.BeginMenu("Identical copies"))
        {
            foreach (var copy in _menuCopies)
            {
                if (!ImGui.BeginMenu(copy.FolderName))
                    continue;
                if (ImGui.MenuItem("Open"))
                    Open(copy.FullPath);
                if (ImGui.MenuItem("Select in Penumbra", string.Empty, false, penumbra))
                    _error = _host.PenumbraIpc.OpenModPage(copy.FolderName);
                ImGui.EndMenu();
            }
            ImGui.EndMenu();
        }
        if (_menuRecent && ImGui.MenuItem("Remove from recent"))
        {
            _host.Configuration.RecentProjects.RemoveAll(p => string.Equals(p, mod.FullPath, StringComparison.OrdinalIgnoreCase));
            _host.Configuration.Save();
            _recentChecked = default;
        }
        ImGui.EndPopup();
    }

    /// <summary>The tile hovered last frame: its mod's changed items are asked of Penumbra (once).</summary>
    private string? _hovered;

    // Every row of the library is one tile high; kept between frames.
    private readonly List<float> _rowHeights = [];

    /// <summary>
    /// What a tile shows besides its hover text, by mod folder: rebuilt when what it depends on changes, not
    /// every frame, since a page of tiles draws every frame.
    /// </summary>
    private readonly Dictionary<string, (InstalledMod Mod, TileKey Key, TileSpec Spec)> _tiles = new(StringComparer.Ordinal);

    private readonly record struct TileKey(bool Active, bool Open, bool Unused, IReadOnlyList<string>? Copies, string? Collection, long? Bytes,
        LibraryOrder Order, bool Thumbnails);

    // The hovered tile with its hover text, kept while the tile and its changes stay the same.
    private (TileSpec Base, string? Changed, TileSpec Spec)? _tooltip;

    private static TileSpec Spec(InstalledMod mod, string detail, IReadOnlyList<Badge> badges, Action<float>? thumb, string? tooltip)
        => new()
        {
            Id        = mod.FolderName,
            Title     = mod.Name,
            Subtitle  = mod.Author.Length > 0 ? mod.Author : "—",
            Detail    = detail,
            Icon      = FontAwesomeIcon.BoxOpen,
            IconColor = Theme.Muted,
            DrawThumb = thumb,
            Badges    = badges,
            Tooltip   = tooltip,
        };

    private void DrawMod(InstalledMod mod, Vector2 size, ModUsage? usage, IReadOnlySet<string>? active, string? collection,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? duplicates, IReadOnlyDictionary<string, IReadOnlyList<ChangeTag>>? changes,
        IReadOnlyDictionary<string, long>? sizes, SearchIn kind, string search)
    {
        long? bytes = sizes != null && sizes.TryGetValue(mod.FolderName, out var known) ? known : null;
        IReadOnlyList<string>? copies = duplicates != null && duplicates.TryGetValue(mod.FolderName, out var found) ? found : null;
        var key = new TileKey(active != null && active.Contains(mod.FolderName), _host.IsModOpen(mod.FullPath),
            usage != null && usage.IsUnused(mod.FolderName), copies, collection, bytes, _host.Configuration.LibraryOrder, _host.Configuration.ShowThumbnails);
        if (!_tiles.TryGetValue(mod.FolderName, out var tile) || !ReferenceEquals(tile.Mod, mod) || tile.Key != key)
        {
            if (_tiles.Count >= 2048)
                _tiles.Clear();
            _tiles[mod.FolderName] = tile = (mod, key, Spec(mod, Detail(mod, key), Badges(mod, key), Image(mod), tooltip: null));
        }

        // Only the hovered tile shows its hover text, so only it builds one (and a spec of its own).
        var spec = tile.Spec;
        if (mod.FolderName == _hovered)
        {
            // With a changes search, the tooltip lists what the mod changes and marks what matched.
            var changed = changes != null && changes.TryGetValue(mod.FolderName, out var tags)
                ? ChangesText(tags, kind, search, _picked)
                : _library.ChangedItems(mod, fetch: true);
            if (_tooltip is not { } kept || !ReferenceEquals(kept.Base, spec) || kept.Changed != changed)
                _tooltip = kept = (spec, changed, Spec(mod, spec.Detail!, spec.Badges!, spec.DrawThumb, Tooltip(mod, bytes, changed)));
            spec = kept.Spec;
        }
        var result = Tile.Draw(spec, size);

        if (result.Hovered)
            _hovered = mod.FolderName;
        if (result.Clicked)
            Open(mod.FullPath);
        if (result.RightClicked)
            OpenMenu(mod, recent: false);
    }

    /// <summary>The tile's third line: the mod's tags or Penumbra folder, led by the sort's own value.</summary>
    private static string Detail(InstalledMod mod, TileKey key)
    {
        // The sort's own value leads the detail line, so the order can be read off the tiles. Copies also say when
        // they were added, which orders them within their set.
        string? value = key.Order switch
        {
            LibraryOrder.Size when key.Bytes is { } bytes                => ResourceTreeView.FormatSize(bytes),
            LibraryOrder.Changed when mod.LastWrite != default           => $"Changed {LibraryListing.Date(mod.LastWrite)}",
            LibraryOrder.Configured when mod.Configured != default       => LibraryListing.ConfiguredSinceImport(mod)
                ? $"Configured {LibraryListing.Date(mod.Configured)}" : "Not configured since import",
            _                                                            => null,
        };
        string? added = (key.Order == LibraryOrder.Added || key.Copies != null) && mod.Added != default ? $"Added {LibraryListing.Date(mod.Added)}" : null;
        var detail = mod.Tags.Count > 0 ? string.Join(", ", mod.Tags) : mod.Folder;
        return string.Join(" · ", new[] { value, added, detail }.Where(part => !string.IsNullOrEmpty(part)));
    }

    private static IReadOnlyList<Badge> Badges(InstalledMod mod, TileKey key)
    {
        var badges = new List<Badge>();
        if (key.Active)
            badges.Add(new Badge("Active", Theme.Good, $"Enabled in {key.Collection ?? "your collection"}."));
        if (key.Open)
            badges.Add(new Badge("Open", Theme.Good, "Open in a window."));
        if (key.Unused)
            badges.Add(new Badge("Unused", Theme.Warn, "Not enabled in any collection."));
        if (key.Copies is { } copies)
            badges.Add(new Badge("Duplicate", Theme.Accent, $"Same files as: {string.Join(", ", copies)}"));
        return badges;
    }

    private static string Tooltip(InstalledMod mod, long? bytes, string? changed)
        => $"{mod.Name}\n{mod.FullPath}{(mod.Folder.Length > 0 ? $"\nIn Penumbra: {mod.Folder}" : string.Empty)}"
           + (mod.Version.Length > 0 ? $"\nVersion: {mod.Version}" : string.Empty)
           + (bytes is { } total ? $"\nSize: {ResourceTreeView.FormatSize(total)}" : string.Empty)
           + (mod.Added != default ? $"\nAdded: {LibraryListing.DateAndTime(mod.Added)}" : string.Empty)
           + (mod.LastWrite != default ? $"\nChanged: {LibraryListing.DateAndTime(mod.LastWrite)}" : string.Empty)
           + (mod.Configured == default ? string.Empty
               : $"\nLast configured: {(LibraryListing.ConfiguredSinceImport(mod) ? LibraryListing.DateAndTime(mod.Configured) : "not since import")}")
           + (!string.IsNullOrEmpty(changed) ? $"\n\nChanges:\n{changed}" : string.Empty)
           + "\n\nClick to open in a window.";

    /// <summary>A mod's changes one per line, the ones the search matched first and marked "> ", the first ten.</summary>
    private static string ChangesText(IReadOnlyList<ChangeTag> tags, SearchIn kind, string search, string? picked)
    {
        var lines = tags.Select(tag => (Tag: tag, Hit: Hits(new[] { tag }, kind, search, picked)))
            .OrderBy(line => line.Hit ? 0 : 1)
            .Select(line => line.Hit ? $"> {line.Tag.Label}" : $"  {line.Tag.Label}")
            .ToList();
        return string.Join("\n", lines.Take(10)) + (lines.Count > 10 ? $"\nand {lines.Count - 10} more" : string.Empty);
    }

    /// <summary>The tile's preview image: found and checked when the library was listed, never here per frame.</summary>
    private Action<float>? Image(InstalledMod? mod)
    {
        if (mod == null || mod.ImagePath.Length == 0 || !_host.Configuration.ShowThumbnails)
            return null;
        var path = mod.ImagePath;
        return side => _thumbs.DrawFile(path, side);
    }
}
