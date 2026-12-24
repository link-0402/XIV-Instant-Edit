using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using InstantEdit.Services;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio;

/// <summary>
/// The Mod Browser's shared state and windows: Penumbra's mod library, the modpack being built and
/// its build window, the Sims 4 importer, and one window per open mod. Drawn and updated once per
/// frame (<see cref="Draw"/>), so builds and writes into mods carry on while every window is closed.
/// </summary>
internal sealed class StudioHost : IDisposable
{
    private readonly Action _openSettings;
    private readonly WindowSystem _windows = new("InstantEditStudio");
    private readonly BuildWindow _buildWindow;
    private readonly PackageImportWindow _importWindow;

    /// <summary>Open mod windows by mod folder path.</summary>
    private readonly Dictionary<string, BuildWindow> _open = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Editors whose windows closed, still writing changes into their mods.</summary>
    private readonly List<ModEditor> _closing = new();

    /// <summary>Windows opened while drawing, added to the window system before the next frame.</summary>
    private readonly List<BuildWindow> _toAdd = new();

    private int _opened;

    public StudioSettings Configuration { get; }
    public PenumbraIpcService PenumbraIpc { get; }

    /// <summary>Texture conversion handed to Penumbra, which does it in native code.</summary>
    public PenumbraTextureConverter PenumbraTextures { get; }
    public GameDataService GameData { get; }
    public MaterialTemplates MaterialTemplates { get; }

    /// <summary>Material lists read out of the local .mdl files the build window's set-ups point at.</summary>
    public ModelFileCache ModelFiles { get; } = new();

    /// <summary>Sizes of the source images the set-ups and replacements point at, read from their headers.</summary>
    public ImageFileCache ImageFiles { get; } = new();

    /// <summary>
    /// Where converted textures are kept between builds and updates. Compressing an image is the
    /// slowest part of either, and a port is built many times over while it is worked out, so the
    /// result is kept here and reused until the source file changes.
    /// </summary>
    public string TextureCacheDirectory { get; }

    /// <summary>The folder holding the bundled material presets (Resources/).</summary>
    public string PluginDirectory { get; }

    /// <summary>The modpack being built: what the build window reads and edits, and what a build turns into a new mod.</summary>
    public PortSession Pack { get; }

    /// <summary>The build window's builds.</summary>
    public BuildController Builds { get; }

    /// <summary>The modpack XIV Bridge's build tool sets up and builds, apart from the draft; null until it starts one.</summary>
    public ScriptedBuild? Scripted { get; private set; }

    /// <summary>Starts a new scripted modpack in place of the last one. Render thread.</summary>
    public ScriptedBuild StartScripted() => Scripted = new ScriptedBuild(this);

    /// <summary>Drops the scripted modpack. Render thread.</summary>
    public void DropScripted() => Scripted = null;

    /// <summary>Penumbra's mods for the library, and its mod events.</summary>
    public ModLibrary Library { get; }

    /// <summary>The build window's modpacks put aside under a name.</summary>
    public SavedPacks SavedPacks { get; }

    /// <summary>What is done to a whole mod: a copy, a .pmp, turning it on or off.</summary>
    public ModJobs Jobs { get; }

    public TextureThumbnailCache Thumbnails { get; }

    /// <summary>What was last copied in a mod window (files, an option or a group), for pasting into any open mod or the build window's modpack.</summary>
    public ModClip? Clipboard { get; set; }

    /// <summary>Instant Edit's hand-offs (Blender, the texture editor) for the files of an open mod; set by the main window.</summary>
    public IModHandoff? Handoff { get; set; }

    /// <summary>Backups of the files clean-up and repairs change, kept in the cache folder for the days set in Settings > Cache.</summary>
    public Services.Backups.ModBackupStore Backups { get; }

    /// <summary>Penumbra reading a mod again, for repairs and clean-up.</summary>
    public Services.Check.IModReloader Reloader { get; }

    /// <summary>Custom hair skeletons for the hair models a build writes from Blender; set by the plugin, null until then.</summary>
    public HairSkeletonBuild? HairSkeletons { get; set; }

    /// <summary>The effects an item's set-up can take (the game's, the effect libraries', a file on disk); set by the plugin, null until then.</summary>
    public global::InstantEdit.Services.ItemEffects.ItemEffectService? ItemEffects { get; set; }

    /// <summary>The shortcut keys the build window's Undo and Redo read; set by the plugin, null until then.</summary>
    public global::InstantEdit.Ui.Timeline.ShortcutKeys? Keys { get; set; }

    /// <summary>The save history and its shared undo, for a mod window's Undo; set by the plugin, null until then.</summary>
    internal (global::InstantEdit.Services.History.HistoryLog Log, Func<global::InstantEdit.Services.History.HistoryUndoFlow?> Flow)? History { get; set; }

    /// <summary>Puts an undone save history row back into the mod in a folder, for a mod window's Redo; the task gives its warnings. Set by the plugin.</summary>
    internal Func<Services.Backups.BackupEntry, string, System.Threading.Tasks.Task<IReadOnlyList<string>>>? RedoRow { get; set; }

    /// <summary>Shows the History tab; set by the plugin, null until then.</summary>
    public Action? OpenHistory { get; set; }

    private readonly Func<string> _cacheRoot;
    private readonly Func<ushort?> _playerRace;
    private readonly Func<System.Threading.Tasks.Task<string?>> _redrawPlayer;

    /// <summary>Instant Edit's cache folder, made sure of on every call.</summary>
    public string CacheRoot => _cacheRoot();

    /// <summary>The local player's race code (101 for c0101), or null. Framework thread only.</summary>
    public ushort? PlayerRace() => _playerRace();

    /// <summary>Redraws your character and what they own (mount, minion, summons), never anyone else. A problem goes to the log.</summary>
    public void RedrawPlayer() => _redrawPlayer().ContinueWith(t =>
    {
        var problem = t.IsCompletedSuccessfully ? t.Result : t.Exception?.GetBaseException().Message ?? "The redraw was cancelled.";
        if (problem != null)
            StudioServices.Log.Warning("[Studio] {0}", problem);
    }, System.Threading.Tasks.TaskScheduler.Default);

    public StudioHost(StudioSettings settings, string configDirectory, Action openSettings, Func<string> cacheRoot, Func<ushort?> playerRace,
        Func<System.Threading.Tasks.Task<string?>> redrawPlayer, string? backupJournalDirectory)
    {
        Configuration = settings;
        _openSettings = openSettings;
        _cacheRoot    = cacheRoot;
        _playerRace   = playerRace;
        _redrawPlayer = redrawPlayer;
        // Null: the confirmed cache folder didn't open; the config folder's journal is read but never changed.
        Backups       = backupJournalDirectory is null
            ? new Services.Backups.ModBackupStore(configDirectory, readOnly: true)
            : new Services.Backups.ModBackupStore(backupJournalDirectory);
        Backups.Load();
        if (Backups.LoadError.Length > 0)
            StudioServices.Log.Warning("[Studio] {0}", Backups.LoadError);
        Backups.MoveInOpenMod = MoveSetUpsBack;
        // Files clean-up couldn't delete last time, because something held them; no mod is open yet.
        if (settings.PendingCleanup.Count > 0)
            _ = System.Threading.Tasks.Task.Run(() => Services.CleanUp.PendingCleanup.RetryAsync(settings, _ => false, System.Threading.CancellationToken.None));
        var pi = StudioServices.PluginInterface;

        PenumbraIpc      = new PenumbraIpcService(pi, StudioServices.Log);
        PenumbraTextures = new PenumbraTextureConverter(PenumbraIpc);
        Reloader         = new Services.Check.PenumbraModReloader(PenumbraIpc);
        GameData         = new GameDataService(StudioServices.DataManager, StudioServices.Log);
        // Reading the whole Item sheet takes a moment; do it off the render thread so loading the
        // plugin does not hitch the game. The item browser shows a wait state.
        _ = GameData.WarmUpAsync();
        PluginDirectory       = Path.Combine(pi.AssemblyLocation.DirectoryName ?? string.Empty, "Studio");
        MaterialTemplates     = new MaterialTemplates(GameData, PluginDirectory);
        TextureCacheDirectory = Path.Combine(configDirectory, "studio-texcache");
        SavedPacks            = new SavedPacks(Path.Combine(configDirectory, "studio-modpacks"));

        Pack       = new PortSession(this, new DraftStore(Configuration, () => Builds!.ForgetReport()));   // Builds is assigned on the next line; the callback runs later
        Pack.KeepUndo();   // the build window's Undo and Redo, kept until the plugin unloads
        Builds     = new BuildController(this, Pack);
        Library    = new ModLibrary(this);
        Jobs       = new ModJobs(this);
        Thumbnails = new TextureThumbnailCache();
        FileDrop.Initialize(StudioServices.DragDrop);

        _buildWindow = BuildWindow.ForDraft(this, Thumbnails);
        _importWindow = new PackageImportWindow(this, Thumbnails);
        _windows.AddWindow(_buildWindow);
        _windows.AddWindow(_importWindow);
        Builds.Finished += OnBuildFinished;
    }

    /// <summary>
    /// A clean build hands off: the new mod opens in its own window where the builder was and the builder closes,
    /// keeping its modpack and report (Start over clears them). Any other build stays on the Build tab with its
    /// report and keeps the modpack (see <see cref="BuildHandoff"/>). Runs whether or not the builder is open.
    /// </summary>
    private void OnBuildFinished(BuildReport report)
    {
        if (BuildHandoff.Decide(report, Directory.Exists(report.ModPath), !Builds.DraftChangedSinceStart) != BuildHandoffAction.OpenLive)
            return;
        if (!OpenMod(report.ModPath, out var error, (_buildWindow.LastPosition, _buildWindow.LastSize)))
        {
            Pack.Notify($"Could not open the mod: {error}", Severity.Error);
            return;
        }
        if (Key(report.ModPath) is { } key && _open.TryGetValue(key, out var window))
            window.Editor.Session.Notify(report.Summary(), Severity.Info);
        _buildWindow.IsOpen = false;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Opening windows
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Opens a mod folder in a window of its own, or brings its window forward when it is open already;
    /// <paramref name="placeAt"/> puts the window there (size unscaled) once.
    /// </summary>
    public bool OpenMod(string folder, out string error, (Vector2 Position, Vector2 Size)? placeAt = null)
    {
        error = string.Empty;
        if (Key(folder) is not { } key)
        {
            error = "That is not a folder path.";
            return false;
        }
        folder = key;

        if (_open.TryGetValue(folder, out var shown))
        {
            if (placeAt is { } there)
                shown.PlaceOnce(there.Position, there.Size);
            shown.IsOpen = true;
            shown.BringToFront();
            return true;
        }
        // Two editors must never write one mod: a mod just closed is opened again once its last changes are in.
        if (_closing.Any(e => !e.Finished && string.Equals(Key(e.Project.FolderPath), folder, StringComparison.OrdinalIgnoreCase)))
        {
            error = "Still saving your last changes. Try again in a moment.";
            return false;
        }
        if (Jobs.Deletes(folder))
        {
            error = "Still deleting the mod.";
            return false;
        }
        // A save history restore is writing the mod; an editor opened now would read it half restored.
        if (_restoreHolds.ContainsKey(folder))
        {
            error = "Still restoring a backup. Try again in a moment.";
            return false;
        }
        // A build makes this folder from scratch; it is opened once the build is done.
        if (Builds.IsWriting(folder) || Scripted?.Builds.IsWriting(folder) == true)
        {
            error = "Still building. Try again when the build is done.";
            return false;
        }

        if (ModEditor.TryOpen(this, folder, out error) is not { } editor)
            return false;

        Configuration.TouchRecent(editor.Project.FolderPath);
        Configuration.Save();
        var window = BuildWindow.ForMod(this, editor, Thumbnails, CascadePosition(), FreeWindowId(editor.Project.FolderPath));
        if (placeAt is { } place)
            window.PlaceOnce(place.Position, place.Size);
        _open[folder] = window;
        _toAdd.Add(window);
        return true;
    }

    /// <summary>
    /// A window id for a mod opened from <paramref name="folder"/>: the folder itself, or with a number
    /// added while a window renamed away from that folder (by Penumbra) still uses it.
    /// </summary>
    private string FreeWindowId(string folder)
    {
        var used = _open.Values.Concat(_toAdd).Select(w => w.WindowId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var id = folder;
        for (int n = 2; used.Contains(id); n++)
            id = $"{folder}#{n}";
        return id;
    }

    /// <summary>Whether a mod folder is open in a window.</summary>
    public bool IsModOpen(string folder)
        => _open.Count > 0 && Key(folder) is { } key && _open.ContainsKey(key);

    /// <summary>Why a build can't replace the mod in <paramref name="folder"/> now: its window is open, or something still writes it. Null when it can.</summary>
    public string? WhyNotReplace(string folder)
        => Key(folder) is not { } key ? "That is not a folder path."
         : _open.ContainsKey(key) ? "Close the built mod's window first."
         : _closing.Any(e => !e.Finished && string.Equals(Key(e.Project.FolderPath), key, StringComparison.OrdinalIgnoreCase)) ? "Still saving your last changes. Try again in a moment."
         : _restoreHolds.ContainsKey(key) ? "Still restoring a backup. Try again in a moment."
         : null;

    /// <summary>A folder's full path without a trailing separator, as open windows are keyed; null for a path that isn't one.</summary>
    private static string? Key(string folder)
    {
        try
        {
            return Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Shows the build window.</summary>
    public void OpenBuild()
    {
        _buildWindow.IsOpen = true;
        _buildWindow.BringToFront();
    }

    /// <summary>Whether the build window is open, for the tours.</summary>
    public bool BuildOpen => _buildWindow.IsOpen;

    /// <summary>The build window's header buttons: the plugin adds its Tour button.</summary>
    public List<LinkUi.HeaderAction> BuildHeaderActions => _buildWindow.HeaderActions;

    public void TogglePackageImport() => _importWindow.Toggle();

    public void OpenSettings() => _openSettings();

    /// <summary>Whether any mod is being written right now; a build waits for it.</summary>
    public bool AnySyncRunning
        => _open.Values.Any(w => w.Editor.Sync.Running != null) || _closing.Any(e => e.Sync.Running != null);

    /// <summary>Saves what the open editor of the mod in <paramref name="modFolder"/> holds, as its own Restore does first. Framework thread.</summary>
    public void FlushEditorFor(string modFolder)
    {
        foreach (var window in OpenWindowsOf(modFolder))
            window.Editor.Flush();
    }

    /// <summary>Asks the open editor of the mod in <paramref name="modFolder"/> for a new check, as after its own Restore. Framework thread.</summary>
    public void RecheckAfterRestore(string modFolder)
    {
        foreach (var window in OpenWindowsOf(modFolder))
            window.Editor.Check.RequestCheck();
    }

    /// <summary>
    /// After a restore put meta.json back in <paramref name="modFolder"/>: the set-ups in its open editor follow the options to the addresses
    /// they had (see <see cref="ModSession.FollowRestore"/>), on the framework thread. Not open when no editor has the mod.
    /// </summary>
    private (bool Open, string? Error) MoveSetUpsBack(string modFolder, IReadOnlyDictionary<OptionRef, OptionRef> back)
        => StudioServices.Framework.RunOnFrameworkThread(() =>
        {
            foreach (var window in OpenWindowsOf(modFolder))
                if (window.Editor.IsOpen)
                    return (true, window.Editor.Session.FollowRestore(back));
            return (false, (string?)null);
        }).GetAwaiter().GetResult();

    /// <summary>
    /// Why the save history must not restore into the mod in <paramref name="modFolder"/> now, as its Backups list was greyed out: an open
    /// editor of it still writes into it, or one whose window closed hasn't finished. Null when none does. Framework thread.
    /// </summary>
    public string? RestoreBlockFor(string modFolder)
    {
        if (Key(modFolder) is not { } key)
            return null;
        if (_closing.Any(e => !e.Finished && string.Equals(Key(e.Project.FolderPath), key, StringComparison.OrdinalIgnoreCase)))
            return "Still saving your last changes. Try again in a moment.";
        return OpenWindowsOf(modFolder).Select(w => w.Editor.RestoreBlock()).FirstOrDefault(reason => reason != null);
    }

    /// <summary>Why the mod in <paramref name="modFolder"/> can't be copied or exported as it is on disk now: something still writes it. Null when nothing does.</summary>
    public string? CopyBlockFor(string modFolder)
    {
        if (Key(modFolder) is not { } key)
            return "That is not a folder path.";
        if (Builds.IsWriting(key) || Scripted?.Builds.IsWriting(key) == true)
            return "Still building. Try again when the build is done.";
        if (_restoreHolds.ContainsKey(key))
            return "Still restoring a backup. Try again in a moment.";
        if (_closing.Any(e => !e.Finished && string.Equals(Key(e.Project.FolderPath), key, StringComparison.OrdinalIgnoreCase)))
            return "Still saving your last changes. Try again in a moment.";
        return OpenWindowsOf(modFolder).Select(w => w.Editor.CopyBlock()).FirstOrDefault(reason => reason != null);
    }

    /// <summary>Tells something in the window of the mod in <paramref name="modFolder"/>; false when it has none.</summary>
    public bool NotifyIn(string modFolder, string text, Severity severity)
    {
        var windows = OpenWindowsOf(modFolder);
        foreach (var window in windows)
            window.Editor.Session.Notify(text, severity);
        return windows.Count > 0;
    }

    /// <summary>Has the open editor of the mod in <paramref name="modFolder"/> ask Penumbra again how the mod is set.</summary>
    public void RefreshSettingsOf(string modFolder)
    {
        foreach (var window in OpenWindowsOf(modFolder))
            window.Editor.Settings.Refresh();
    }

    // The checks a save history restore holds, by the mod folder it restores into.
    private readonly Dictionary<string, List<Services.Check.CheckSession>> _restoreHolds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Holds every open editor of the mod in <paramref name="modFolder"/> for a save history restore, as its own Restore held it: nothing else
    /// changes the mod until <see cref="ReleaseRestoreHold"/>. Deleting the mod holds it too, as <paramref name="label"/>. Why it can't (<see cref="RestoreBlockFor"/>, or another hold), or null once held. Framework thread.
    /// </summary>
    public string? HoldForRestore(string modFolder, string label = "Restoring")
    {
        if (RestoreBlockFor(modFolder) is { } reason)
            return reason;
        if (Key(modFolder) is not { } key)
            return null;
        if (_restoreHolds.ContainsKey(key))
            return "Wait until the current change finishes.";
        var held = new List<Services.Check.CheckSession>();
        foreach (var window in OpenWindowsOf(modFolder))
        {
            if (!window.Editor.Check.Hold(label))
            {
                held.ForEach(check => check.Release());
                return "Wait until the current change finishes.";
            }
            held.Add(window.Editor.Check);
        }
        _restoreHolds[key] = held;
        return null;
    }

    /// <summary>Ends <see cref="HoldForRestore"/>; the held editors check the mod again. Framework thread.</summary>
    public void ReleaseRestoreHold(string modFolder)
    {
        if (Key(modFolder) is { } key && _restoreHolds.Remove(key, out var held))
            held.ForEach(check => check.Release());
    }

    private List<BuildWindow> OpenWindowsOf(string modFolder)
        => Key(modFolder) is { } key
            ? [.. _open.Values.Where(w => string.Equals(Key(w.Editor.Project.FolderPath), key, StringComparison.OrdinalIgnoreCase))]
            : [];

    /// <summary>Where a new mod window opens the first time: a little below and right of the last one.</summary>
    private Vector2 CascadePosition()
    {
        var step = 28 * (_opened++ % 8);
        return ImGui.GetMainViewport().WorkPos + new Vector2(120 + step, 90 + step);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Penumbra's events (from the library)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Penumbra deleted the mod <paramref name="folderName"/> in its mod directory <paramref name="modRoot"/>.
    /// Only a window of that very folder closes: a folder of the same name opened from elsewhere stays.
    /// </summary>
    public void OnModDeleted(string? modRoot, string folderName)
    {
        foreach (var window in _open.Values.Where(w => ModLibrary.IsModFolder(w.Editor.Project.FolderPath, modRoot, folderName)).ToList())
        {
            window.Editor.OnDeleted();
            window.IsOpen = false;
        }
    }

    /// <summary>Penumbra renamed the mod folder <paramref name="from"/> in <paramref name="modRoot"/> to <paramref name="to"/>.</summary>
    public void OnModMoved(string? modRoot, string from, string to)
    {
        foreach (var (key, window) in _open.Where(p => ModLibrary.IsModFolder(p.Value.Editor.Project.FolderPath, modRoot, from)).ToList())
        {
            window.Editor.OnMoved(to);
            _open.Remove(key);
            _open[Key(window.Editor.Project.FolderPath) ?? window.Editor.Project.FolderPath] = window;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Frame
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Called once per frame: updates the library, the build and every open mod, then draws the windows.</summary>
    public void Draw()
    {
        Thumbnails.NewFrame();
        if (Configuration.TakeSaveRequest())
            Configuration.Save();   // asked for by a worker
        Builds.Update();   // finishes a build even while the build window is closed
        Scripted?.Update();
        Library.Update();  // Penumbra's mod events and the library listing
        Jobs.Update();

        if (_toAdd.Count > 0)
        {
            // Taken off the list first: a window that can't be added must not stop every later frame here.
            var adding = _toAdd.ToList();
            _toAdd.Clear();
            foreach (var window in adding)
            {
                try
                {
                    _windows.AddWindow(window);
                }
                catch (Exception ex)
                {
                    StudioServices.Log.Warning(ex, "[Studio] Could not show the window of {0}", window.Editor.Project.FolderPath);
                    window.IsOpen = false;   // closed below like any other, so its editor still finishes
                }
            }
        }

        foreach (var (key, window) in _open.ToList())
        {
            if (!window.IsOpen || !window.Editor.IsOpen)
            {
                // Closed: the editor lets go of the mod, and finishes writing it after the window is gone.
                _open.Remove(key);
                if (_windows.Windows.Contains(window))
                    _windows.RemoveWindow(window);
                // The window system says a window closed only when it draws next, which this one never does.
                if (window.Editor.IsOpen)
                    window.OnClose();
                window.Dispose();
                window.Editor.Close();
                _closing.Add(window.Editor);
                continue;
            }
            window.Editor.Update();
        }

        for (int i = _closing.Count - 1; i >= 0; i--)
        {
            var editor = _closing[i];
            editor.Update();
            if (!editor.Finished)
                continue;
            editor.Dispose();
            _closing.RemoveAt(i);
            // What was written into the mod shows in the library and its filters from here on.
            Library.Changed(editor.Project.FolderName);
            Library.Reread(editor.Project.FolderPath);
        }

        // Edits also come from other windows (the stash), and while the build window is closed. The held item's id, not
        // whether one is held: ImGui hands the focus from one box straight to the next, and those are two steps.
        Pack.TickUndo(ImGuiP.GetActiveID());
        Pack.FlushIfDue();
        _windows.Draw();

        // One shared file dialog, drawn once after every window.
        LocalWidgets.Dialogs.Draw();
    }

    public void Dispose()
    {
        // Edits are saved in batches; write whatever is still pending before anything goes away. An
        // update of a mod under way is given a moment to finish (it saves its own ledger); changes
        // not yet written into their mod are written the next time it is opened, except files of the
        // user's own not yet copied in, which are named then to be picked again. A mod that can't be
        // written never keeps the others from being.
        var steps = new UnloadSteps((error, message) => StudioServices.Log.Error(error, message), message => StudioServices.Log.Debug(message));
        Builds.Finished -= OnBuildFinished;
        steps.Run("modpack edits", () => Pack.Flush());
        steps.Run("builds", () => Builds.Cancel());
        steps.Run("scripted builds", () => Scripted?.Builds.Cancel());
        foreach (var window in _open.Values)
        {
            steps.Run("open mod edits", () => window.OnClose());
            steps.Run("open mod window", () => window.Dispose());
            steps.Run("open mod", () => window.Editor.Dispose());
        }
        foreach (var editor in _closing)
            steps.Run("closing mod", () => editor.Dispose());
        _open.Clear();
        _closing.Clear();
        steps.Run("mod copy or export", () => Jobs.Dispose());
        steps.Run("mod library", () => Library.Dispose());
        steps.Run("Mod Browser settings", () =>
        {
            if (Configuration.TakeSaveRequest())
                Configuration.Save();
        });

        steps.Run("Mod Browser windows", () => _windows.RemoveAllWindows());
        steps.Run("build window", () => _buildWindow.Dispose());
        steps.Run("import window", () => _importWindow.Dispose());
        steps.Run("Mod Browser Penumbra", () => PenumbraIpc.Dispose());
        steps.Run("thumbnails", () => Thumbnails.Dispose());
    }
}
