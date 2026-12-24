using System.Collections.Concurrent;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.History;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.PreviewMods;
using InstantEdit.Ui;
using Lumina.Data;
using Penumbra.Api.Enums;
using Penumbra.Api.Helpers;
using Penumbra.Api.IpcSubscribers;

namespace InstantEdit.Services.TextureCompression;

/// <summary> What automatic compression is doing, for the card. </summary>
internal enum CompressionPhase
{
    Off,
    /// <summary> On, waiting for the character to load new textures. </summary>
    Watching,
    /// <summary> New textures loaded; waiting until the character is out of combat, cutscenes, group pose and zone changes. </summary>
    Waiting,
    Checking,
    Compressing,
    Restoring,
}

/// <summary> One run: what it compressed, how much smaller the files got, and what it kept or couldn't do. </summary>
internal sealed record CompressionRun
{
    public DateTimeOffset Finished { get; init; }
    /// <summary> Textures replaced, including the ones that were shrunk first. </summary>
    public int Compressed { get; init; }
    /// <summary> Of those, the ones that held one color and were shrunk to <see cref="SingleColor.Size"/> square. </summary>
    public int Shrunk { get; init; }
    public long BytesBefore { get; init; }
    public long BytesAfter { get; init; }
    /// <summary> "file: reason" for each texture of the character the check keeps as it is. </summary>
    public IReadOnlyList<string> Kept { get; init; } = [];
    /// <summary> "file: error" for textures that couldn't be compressed. </summary>
    public IReadOnlyList<string> Failed { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary> Hairstyles and gear refit to the part of their textures their UVs use (see <see cref="RefitPlanner"/>). </summary>
    public int Refit { get; init; }
    /// <summary> "file: reason" for each worn hair or gear texture that uses only part of its space but can't be refit safely. </summary>
    public IReadOnlyList<string> NotRefit { get; init; } = [];
    /// <summary> File names of worn textures, hair and gear whose originals were restored, which only Optimize now changes again. </summary>
    public IReadOnlyList<string> Restored { get; init; } = [];
    /// <summary> File names of worn textures left uncompressed because a texture session has them. </summary>
    public IReadOnlyList<string> InSession { get; init; } = [];

    /// <summary>
    /// What the card shows after a run. A run that changed nothing and ran into no problems, such as
    /// the one after the redraw that ends a run, or one for an outfit optimized before, only brings
    /// the lists of kept, restored, skipped and not refit files up to date, so the last changes and their
    /// problems stay.
    /// </summary>
    public static CompressionRun After(CompressionRun? previous, CompressionRun run)
        => previous is null || run.Compressed > 0 || run.Refit > 0 || run.Failed.Count > 0 || run.Warnings.Count > 0
            ? run
            : previous with { Kept = run.Kept, NotRefit = run.NotRefit, Restored = run.Restored, InSession = run.InSession };
}

/// <summary> Which of the local player's loads that Penumbra reports can bring new textures. Dalamud-free. </summary>
internal static class CompressionTrigger
{
    /// <summary>
    /// Models, materials and textures. Penumbra reports the textures a material loads without the
    /// character they belong to, so gear textures never arrive as such: the character's materials
    /// (and the models that load them) stand for them. Textures that do come with the character, such
    /// as face paint, count too. Materials count even when no mod replaces them, since a game
    /// material can read a mod's texture.
    /// </summary>
    public static bool LoadsTextures(string gamePath)
        => gamePath.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) || gamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) ||
           gamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase);
}

/// <summary> What restoring did: originals written back (textures, and refit hairstyles and gear), and files it left alone. </summary>
internal sealed record CompressionRestore(int Restored, IReadOnlyList<string> Changed, IReadOnlyList<string> Failed, IReadOnlyList<string> Warnings,
    int Hairstyles = 0);

/// <summary>
/// One optimization run in the save history: the run's id goes on every texture it records, the textures whose files it
/// replaced are collected, and once the run is over they become one "Compressed textures" entry; each refit group adds an
/// entry of its own. A history entry that can't be added is warned about and never fails the run. Restoring adds none.
/// Dalamud-free.
/// </summary>
internal sealed class CompressionHistory(HistoryLog? history, Action<Exception>? warn)
{
    private readonly List<CompressedTexture> _written = [];

    public Guid Run { get; } = Guid.NewGuid();

    /// <summary> Records the texture under this run, then writes its file through <paramref name="replace"/>; a failed write forgets it again. </summary>
    public async Task<CompressedTexture> WriteAsync(TextureBackupStore backups, CompressedTexture entry, Func<Task> replace)
    {
        entry = entry with { Run = Run };
        // The original goes into the list first, so no crash can lose it.
        backups.Record(entry);
        try
        {
            await replace().ConfigureAwait(false);
        }
        catch
        {
            backups.Forget([entry]);
            throw;
        }
        _written.Add(entry);
        return entry;
    }

    /// <summary> Adds the run's entry, when it replaced any file. </summary>
    public void Finish(DateTimeOffset at)
    {
        if (_written.Count > 0)
            Add(() => HistoryEntries.Compression(Run, _written, at));
    }

    /// <summary> Adds a refit group whose files were all written. </summary>
    public void Refit(RefitGroup group) => Add(() => HistoryEntries.Refit(group, group.ModDirectory, group.ModName));

    private void Add(Func<HistoryEntry> entry)
    {
        if (history is null)
            return;
        try
        {
            history.Add(entry());
        }
        catch (Exception e)
        {
            warn?.Invoke(e);
        }
    }
}

/// <summary>
/// Optimizes the mod textures the local player wears, as they are loaded. While it is on, every
/// model and material Penumbra loads for the player schedules a run once loading settles and the
/// player is free (see <see cref="CompressionTrigger"/>). A run reads the player's resource tree and
/// has Penumbra encode each uncompressed 2D texture (BC5 for index maps, BC7 otherwise; mipmaps only
/// when the original has them). A texture that holds one color (<see cref="SingleColor"/>), whether
/// compressed already or not, is shrunk to 16 × 16 pixels of that color first. The result is
/// decoded again and kept only when <see cref="CompressionCheck"/> finds that what the shaders read
/// stays the same. The original is copied into the cache folder first, then the new file replaces it
/// in its mod; the mods are reloaded and the player redrawn once. When refitting is on too, hair and
/// gear whose UVs use only part of its textures is refit first (<see cref="RefitPlanner"/>).
/// Optimize now runs the same on demand, also while automatic optimization is off. Restoring writes
/// the originals of what the player has loaded back over files that still hold what replaced them,
/// and marks those files so that only Optimize now changes them again.
/// </summary>
internal sealed class TextureCompressionService : IDisposable
{
    /// <summary> How long a run waits after the character's last model or material load, so an outfit change is taken in one go. </summary>
    private const long SettleMs = 3000;
    private const long MaxMaterialBytes = 4L * 1024 * 1024;
    private const string Recheck = "It will be checked again next time it loads";
    private static readonly TimeSpan ConvertTimeout = TimeSpan.FromMinutes(3);

    private readonly Configuration _config;
    private readonly Action _saveConfig;
    private readonly PenumbraIpc _penumbra;
    private readonly ModFileService _modFiles;
    private readonly ITextureEditBackend _textureBackend;
    private readonly OnScreenService _onScreen;
    private readonly TextureEditService _textures;
    private readonly IFramework _framework;
    private readonly IObjectTable _objects;
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly IDataManager _data;
    private readonly IPluginLog _log;
    private readonly IDalamudPluginInterface _pi;
    private readonly IReadOnlyList<IPreviewModRegistry> _previews;
    private readonly HistoryLog? _history;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _sessionLock = new();
    // Textures Penumbra couldn't convert this session, by path and content, so every load doesn't retry them.
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    // Textures compressed this session, by path and original content. One that is put back as it was,
    // as a tool that writes it again after every redraw would, is left alone instead of compressed,
    // reloaded and redrawn over and over.
    private readonly HashSet<string> _compressedOriginals = new(StringComparer.OrdinalIgnoreCase);
    // Each texture's hash as a run last read it, with the file's size and write time then, so the run
    // after every outfit change doesn't read the textures the check kept again.
    private readonly ConcurrentDictionary<string, (FileStamp Stamp, string Sha256)> _hashes = new(StringComparer.OrdinalIgnoreCase);
    // Compressed textures a run found to hold more than one color, or that still hold what an earlier
    // run wrote, with the file's size and write time then, so later runs don't read them again.
    private readonly ConcurrentDictionary<string, FileStamp> _manyColors = new(StringComparer.OrdinalIgnoreCase);
    // Worn hair and gear textures the refit looked at, with the stamps of the texture and of its mod's meta.json
    // then and why they can't be refit, so later runs don't plan the same mod again.
    private readonly ConcurrentDictionary<string, (FileStamp Texture, FileStamp? Meta, string[] Reasons)> _refitChecked = new(StringComparer.OrdinalIgnoreCase);
    // Hair and gear textures refit this session, by path and original content; one that is put back as it was
    // is left alone, as with compression.
    private readonly HashSet<string> _refitOriginals = new(StringComparer.OrdinalIgnoreCase);
    private EventSubscriber<nint, string, string>? _resolved;
    private CancellationTokenSource? _run;
    private CompressionRun? _lastRun;
    private nint _localPlayer;
    private long _dueAt;
    // Optimize now was pressed: the due run goes ahead while automatic optimization is off, and
    // optimizes the player's restored files again.
    private int _manual;
    private int _busy;
    private volatile CompressionPhase _phase;
    private volatile string _progress = string.Empty;

    public TextureCompressionService(Configuration config, Action saveConfig, PenumbraIpc penumbra, ModFileService modFiles, ITextureEditBackend textureBackend, OnScreenService onScreen,
        TextureEditService textures, IFramework framework, IObjectTable objects, IClientState clientState, ICondition condition,
        IDataManager data, IPluginLog log, IDalamudPluginInterface pi, string configDirectory, IReadOnlyList<IPreviewModRegistry> previews,
        string? backupJournalDirectory, HistoryLog? history = null)
    {
        _config = config;
        _saveConfig = saveConfig;
        _penumbra = penumbra;
        _modFiles = modFiles;
        _textureBackend = textureBackend;
        _onScreen = onScreen;
        _textures = textures;
        _framework = framework;
        _objects = objects;
        _clientState = clientState;
        _condition = condition;
        _data = data;
        _log = log;
        _pi = pi;
        _previews = previews;
        _history = history;
        // The list of replaced files: in the config folder until a cache folder is confirmed, then in that cache;
        // null when the confirmed cache didn't open, and the config folder's list is read but never changed.
        Backups = backupJournalDirectory is null ? new TextureBackupStore(configDirectory, readOnly: true) : new TextureBackupStore(backupJournalDirectory);
        Backups.Load();
        if (Backups.LoadError.Length > 0)
            log.Warning(Backups.LoadError);
        _phase = config.AutoCompressTextures ? CompressionPhase.Watching : CompressionPhase.Off;
        framework.Update += OnUpdate;
        clientState.Login += OnLogin;
        if (config.AutoCompressTextures)
        {
            Subscribe();
            Schedule(SettleMs);
        }
    }

    public TextureBackupStore Backups { get; }
    public bool Enabled => _config.AutoCompressTextures;
    public bool RefitHair => _config.RefitHairUvs;
    public CompressionPhase Phase => _phase;
    /// <summary> "Compressing 2 of 5: top_d.tex" while a run works on a texture; empty otherwise. </summary>
    public string Progress => _progress;
    public CompressionRun? LastRun => Volatile.Read(ref _lastRun);
    public bool Busy => Volatile.Read(ref _busy) != 0;
    /// <summary> Raised on the run's thread after a run that compressed textures or refit hair or gear, automatic or Optimize now. </summary>
    public event Action<CompressionRun>? Optimized;

    /// <summary> Turns automatic compression on or off. Turning it on looks at what the character wears now. </summary>
    public void SetEnabled(bool enabled)
    {
        if (_config.AutoCompressTextures != enabled)
        {
            _config.AutoCompressTextures = enabled;
            _saveConfig();
        }
        if (enabled)
        {
            Subscribe();
            if (!Busy)
                _phase = CompressionPhase.Watching;
            Schedule(0);
            return;
        }
        Unsubscribe();
        Volatile.Write(ref _manual, 0);
        Volatile.Write(ref _dueAt, 0);
        CancelRun();
        if (!Busy)
            _phase = CompressionPhase.Off;
    }

    /// <summary>
    /// Optimizes what the character has loaded now, as soon as it is free, whether automatic
    /// optimization is on or not. Files whose originals were restored are optimized again, and
    /// textures Penumbra couldn't convert earlier are tried again.
    /// </summary>
    public void OptimizeNow()
    {
        lock (_sessionLock)
            _failed.Clear();
        _refitChecked.Clear();
        Volatile.Write(ref _manual, 1);
        Schedule(0);
    }

    /// <summary> Turns hair and gear refitting on or off. Turning it on while optimization is on looks at what the character wears now. </summary>
    public void SetRefitHair(bool enabled)
    {
        if (_config.RefitHairUvs == enabled)
            return;
        _config.RefitHairUvs = enabled;
        _saveConfig();
        _refitChecked.Clear();
        if (enabled && _config.AutoCompressTextures)
            Schedule(0);
    }

    private void Subscribe()
    {
        if (_resolved is not null)
            return;
        try
        {
            _resolved = GameObjectResourcePathResolved.Subscriber(_pi, OnResolved);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Could not subscribe to Penumbra's resolved paths; textures are compressed when compression is turned on or you log in.");
        }
    }

    private void Unsubscribe()
    {
        _resolved?.Dispose();
        _resolved = null;
    }

    private void OnLogin()
    {
        if (_config.AutoCompressTextures)
            Schedule(SettleMs);
    }

    /// <summary>
    /// Penumbra resolved a path for a game object, on whichever thread loads it. A model, material or
    /// texture of the local player schedules a run once loading settles. Must stay cheap.
    /// </summary>
    private void OnResolved(nint gameObject, string gamePath, string resolvedPath)
    {
        if (gameObject == 0 || gameObject != Volatile.Read(ref _localPlayer) || !CompressionTrigger.LoadsTextures(gamePath))
            return;
        Schedule(SettleMs);
    }

    private void Schedule(long delayMs) => Volatile.Write(ref _dueAt, Math.Max(1, Environment.TickCount64 + delayMs));

    /// <summary> Every frame: remembers the local player for <see cref="OnResolved"/> and starts a due run once the player is free. </summary>
    private void OnUpdate(IFramework framework)
    {
        var player = _objects.LocalPlayer;
        Volatile.Write(ref _localPlayer, player?.Address ?? 0);
        var due = Volatile.Read(ref _dueAt);
        if (due == 0 || !_config.AutoCompressTextures && Volatile.Read(ref _manual) == 0 || Environment.TickCount64 < due || Busy)
            return;
        if (player is null || !_clientState.IsLoggedIn || Occupied() || !_penumbra.Available)
        {
            if (_phase is CompressionPhase.Watching or CompressionPhase.Off)
                _phase = CompressionPhase.Waiting;
            return;
        }
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return;
        // A load reported since due was read gets a run of its own after this one.
        Interlocked.CompareExchange(ref _dueAt, 0, due);
        var manual = Interlocked.Exchange(ref _manual, 0) != 0;
        var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        Volatile.Write(ref _run, run);
        _phase = CompressionPhase.Checking;
        _ = Task.Run(() => CompressAsync(manual, run.Token));
    }

    /// <summary> Group pose, cutscenes, combat and zone changes: the redraw at the end would reset a pose, flicker in a fight or hit a loading character. </summary>
    private bool Occupied()
        => _clientState.IsGPosing || _condition[ConditionFlag.InCombat] || _condition[ConditionFlag.BetweenAreas] ||
           _condition[ConditionFlag.BetweenAreas51] || _condition[ConditionFlag.OccupiedInCutSceneEvent] ||
           _condition[ConditionFlag.WatchingCutscene] || _condition[ConditionFlag.WatchingCutscene78];

    private void CancelRun()
    {
        try
        {
            Volatile.Read(ref _run)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run already finished.
        }
    }

    /// <summary> What one run did so far. </summary>
    private sealed class RunTally(CompressionHistory history)
    {
        /// <summary> The run's save history entry: its id, and the textures it replaced. </summary>
        public readonly CompressionHistory History = history;
        public readonly List<string> Kept = [];
        public readonly List<string> Failed = [];
        public readonly List<string> Warnings = [];
        public readonly List<string> NotRefit = [];
        /// <summary> Worn files left alone because their originals were restored, as full paths. </summary>
        public readonly HashSet<string> Restored = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> InSession = [];
        public readonly HashSet<string> Mods = new(StringComparer.OrdinalIgnoreCase);
        public int Compressed, Shrunk, Refit;
        public long Before, After;
        public string? CacheRoot;
        public bool CacheChecked;
    }

    private async Task CompressAsync(bool manual, CancellationToken token)
    {
        var tally = new RunTally(new CompressionHistory(_history, e => _log.Warning(e, "Optimized textures couldn't be added to the save history.")));
        CompressionRun finished;
        try
        {
            try
            {
                await CompressCharacterAsync(tally, manual, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Turned off or unloading; what was written is still reloaded below.
            }
            catch (Exception e)
            {
                _log.Warning(e, "Automatic texture compression failed.");
                tally.Warnings.Add(e.Message);
            }
            // What the run wrote, also when it was stopped partway: each texture was written whole.
            tally.History.Finish(DateTimeOffset.UtcNow);
            await ReloadChangedModsAsync(tally).ConfigureAwait(false);
        }
        finally
        {
            finished = new CompressionRun
            {
                Finished = DateTimeOffset.Now, Compressed = tally.Compressed, Shrunk = tally.Shrunk, BytesBefore = tally.Before, BytesAfter = tally.After,
                Kept = tally.Kept, Failed = tally.Failed, Warnings = tally.Warnings, Refit = tally.Refit, NotRefit = tally.NotRefit,
                Restored = tally.Restored.Select(Path.GetFileName).OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToList(),
                InSession = tally.InSession,
            };
            Volatile.Write(ref _lastRun, CompressionRun.After(LastRun, finished));
            _progress = string.Empty;
            _phase = _config.AutoCompressTextures ? CompressionPhase.Watching : CompressionPhase.Off;
            var run = Interlocked.Exchange(ref _run, null);
            run?.Dispose();
            Interlocked.Exchange(ref _busy, 0);
        }
        if (finished.Compressed > 0 || finished.Refit > 0)
        {
            try
            {
                Optimized?.Invoke(finished);
            }
            catch (Exception e)
            {
                _log.Debug(e, "A texture optimization listener failed.");
            }
        }
    }

    /// <summary>
    /// Reads the character's textures and optimizes the ones the check lets through: uncompressed
    /// ones, and compressed ones that may hold one color. Files whose originals were restored are
    /// left alone, unless <paramref name="manual"/> (Optimize now) lets them be optimized again.
    /// </summary>
    private async Task CompressCharacterAsync(RunTally tally, bool manual, CancellationToken token)
    {
        var actor = _onScreen.CaptureLocalPlayer(token);
        if (actor is null)
            return;
        if (manual && Backups.ClearRestored(CompressionCapture.ModFiles(actor.ResourceRoots)) is var cleared and > 0)
            _log.Information($"Optimize now: {cleared:N0} restored files of your character may be optimized again.");
        var candidates = CompressionCapture.Collect(actor.ResourceRoots, ReadMaterial,
            directory => directory.Length > 0 && _previews.Any(store => store.HoldsMod(directory)));
        var edited = _textures.Sessions.SelectMany(EditedFiles).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Refit hair and gear first: their cut textures are then compressed like any other.
        if (_config.RefitHairUvs)
            await RefitHairAsync(candidates, edited, tally, manual, token).ConfigureAwait(false);
        var work = new List<(CompressionCandidate Candidate, TexInfo Info)>();
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (candidate.InPreview || !candidate.Source.IsModFile)
                continue;
            if (edited.Contains(candidate.File))
            {
                if (!Backups.IsRestored(candidate.File) && ReadHeader(candidate.File) is { } open && CompressionCapture.Compressible(open) &&
                    UnchangedVerdict(candidate.File) is null)
                    tally.InSession.Add(candidate.FileName);
                continue;
            }
            if (Backups.IsRestored(candidate.File))
            {
                tally.Restored.Add(candidate.File);
                continue;
            }
            if (ReadHeader(candidate.File) is not { } info || !CompressionCapture.Compressible(info) && !MayHoldOneColor(candidate.File, info))
                continue;
            if (UnchangedVerdict(candidate.File) is { } reason)
                tally.Kept.Add($"{candidate.FileName}: {reason}");
            else
                work.Add((candidate, info));
        }
        if (work.Count == 0 || CacheRoot(tally) is not { } cacheRoot)
            return;

        for (var i = 0; i < work.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (candidate, info) = work[i];
            _phase = CompressionPhase.Compressing;
            _progress = $"Optimising {i + 1} of {work.Count}: {candidate.FileName}";
            try
            {
                var outcome = await CompressOneAsync(candidate, info, cacheRoot, tally.History, token).ConfigureAwait(false);
                if (outcome.Kept is { } reason)
                    tally.Kept.Add($"{candidate.FileName}: {reason}");
                else if (outcome.Entry is { } entry)
                {
                    tally.Compressed++;
                    if (entry.Shrunk)
                        tally.Shrunk++;
                    tally.Before += entry.OriginalLength;
                    tally.After += entry.CompressedLength;
                    tally.Mods.Add(entry.ModDirectory);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.Warning(e, "Could not compress {File}.", candidate.File);
                tally.Failed.Add($"{candidate.FileName}: {e.Message}");
            }
        }
    }

    /// <summary> The cache folder for the originals; null, with a warning, when it can't hold them, and then nothing is written. </summary>
    private string? CacheRoot(RunTally tally)
    {
        if (tally.CacheChecked)
            return tally.CacheRoot;
        tally.CacheChecked = true;
        try
        {
            return tally.CacheRoot = TextureFiles.EnsureCacheRoot(_config.TextureCacheDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
        {
            tally.Warnings.Add($"The cache folder can't hold the backups ({e.Message}), so nothing was changed. Choose another cache folder in Settings.");
            return null;
        }
    }

    /// <summary>
    /// Refits the hair and gear the character wears whose UVs use only part of their textures. Each mod with
    /// such hair or gear is planned as a whole (<see cref="RefitPlanner"/>): every model and texture of a
    /// group changes together, in all the mod's options. What is left as it is is remembered until its
    /// texture or the mod's options change. What has a restored file is left alone, unless
    /// <paramref name="manual"/> (Optimize now) refits it again.
    /// </summary>
    private async Task RefitHairAsync(IReadOnlyList<CompressionCandidate> candidates, HashSet<string> edited, RunTally tally, bool manual,
        CancellationToken token)
    {
        var refittable = candidates.Where(candidate => !candidate.InPreview && candidate.Source.IsModFile &&
                                                       candidate.Uses.Any(use => RefitPlanner.CanRefit(use.ShaderPackage))).ToList();
        tally.Restored.UnionWith(refittable.Where(candidate => Backups.IsRestored(candidate.File)).Select(candidate => candidate.File));
        var worn = refittable.Where(candidate => !Backups.IsRestored(candidate.File));
        foreach (var mod in worn.GroupBy(candidate => candidate.Source.ModDirectory, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var source = mod.First().Source;
            var root = await _modFiles.ModRootAsync(source.ModDirectory, source.ModStableId).ConfigureAwait(false);
            if (root is null)
                continue;
            var meta = FileStamp.Of(Path.Combine(root, "meta.json"));
            var fresh = new List<CompressionCandidate>();
            foreach (var candidate in mod)
            {
                if (_refitChecked.TryGetValue(candidate.File, out var seen) && FileStamp.Of(candidate.File) == seen.Texture && meta == seen.Meta)
                    tally.NotRefit.AddRange(seen.Reasons);
                else
                    fresh.Add(candidate);
            }
            if (fresh.Count == 0)
                continue;
            var stamps = fresh.ToDictionary(candidate => candidate.File, candidate => FileStamp.Of(candidate.File), StringComparer.OrdinalIgnoreCase);

            RefitResult result;
            try
            {
                var map = ModFileMap.Read(await File.ReadAllTextAsync(Path.Combine(root, "meta.json"), token).ConfigureAwait(false));
                var planner = new RefitPlanner(map, file => ReadModFile(root, file), file => ReadMaterialNames(root, file), _data.FileExists);
                result = planner.Plan(fresh.Select(candidate => Path.GetRelativePath(root, candidate.File)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                _log.Warning(e, "Could not look at the hair and gear of {Mod} for refitting.", source.ModName);
                tally.Failed.Add($"{source.ModName}: {e.Message}");
                continue;
            }
            var reasons = result.Refusals.ToLookup(refusal => Path.GetFullPath(Path.Combine(root, refusal.Texture)),
                refusal => $"{Path.GetFileName(refusal.Texture)}: {refusal.Reason}", StringComparer.OrdinalIgnoreCase);
            tally.NotRefit.AddRange(reasons.SelectMany(group => group));
            // Groups skipped for now (a file open in a texture session, a file that couldn't be read or written)
            // are looked at again by the next run; textures that can't be refit are remembered with why.
            var retry = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var plan in result.Plans)
            {
                token.ThrowIfCancellationRequested();
                var planFiles = plan.Textures.Concat(plan.Models.Keys).Select(file => Path.GetFullPath(Path.Combine(root, file))).ToList();
                if (planFiles.FirstOrDefault(edited.Contains) is { } open)
                {
                    tally.NotRefit.Add($"{Path.GetFileName(open)}: it is open in a texture session");
                    retry.UnionWith(plan.Textures.Select(file => Path.GetFullPath(Path.Combine(root, file))));
                    continue;
                }
                // Groups restored with files the character doesn't wear now, such as another option's
                // textures, stays as it is; Optimize now refits it again.
                if (!manual && planFiles.Any(Backups.IsRestored))
                    continue;
                if (CacheRoot(tally) is not { } cacheRoot)
                    return;
                try
                {
                    if (await ApplyRefitAsync(root, source, plan, cacheRoot, tally.History, token).ConfigureAwait(false) is not { } group)
                        continue;
                    Backups.ClearRestored(planFiles);
                    tally.Refit++;
                    tally.Before += group.Files.Sum(file => file.OriginalLength);
                    tally.After += group.Files.Sum(file => file.NewLength);
                    tally.Mods.Add(source.ModDirectory);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _log.Warning(e, "Could not refit the {Kind} of {Mod}.", plan.Hair ? "hair" : "gear", source.ModName);
                    tally.Failed.Add($"{source.ModName}, {(plan.Hair ? "hair" : "gear")}: {e.Message}");
                    foreach (var texture in plan.Textures.Select(file => Path.GetFullPath(Path.Combine(root, file))))
                    {
                        if (e is IOException or UnauthorizedAccessException)
                            retry.Add(texture);
                        else
                            failures[texture] = $"{Path.GetFileName(texture)}: {e.Message}";
                    }
                }
            }
            foreach (var candidate in fresh)
            {
                var full = Path.GetFullPath(candidate.File);
                if (retry.Contains(full) || stamps[candidate.File] is not { } stamp || FileStamp.Of(candidate.File) != stamp)
                    continue;
                string[] why = failures.TryGetValue(full, out var failure) ? [.. reasons[full], failure] : [.. reasons[full]];
                _refitChecked[candidate.File] = (stamp, meta, why);
            }
        }
    }

    /// <summary>
    /// Refits one group: its textures cut to the window and its models' UVs moved into it. Every
    /// original is backed up and the group remembered before any file is written, and the writes
    /// aren't cancelled halfway; when one fails, the files written so far are put back. Null when
    /// the group was refit earlier this session and something put an original back.
    /// </summary>
    private async Task<RefitGroup?> ApplyRefitAsync(string root, PreviewSource mod, RefitPlan plan, string cacheRoot, CompressionHistory history,
        CancellationToken token)
    {
        var changes = new List<(RefitFile File, byte[] Original, byte[] Changed)>();
        // Gear materials scale their tile patterns with the UVs; hair materials stay as they are.
        foreach (var relative in plan.Textures.Concat(plan.Models.Keys).Concat(plan.Hair ? [] : plan.Materials))
        {
            var file = Path.GetFullPath(Path.Combine(root, relative));
            var original = await File.ReadAllBytesAsync(file, token).ConfigureAwait(false);
            var sha = TextureBackupStore.Hash(original);
            var model = relative.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase);
            var material = relative.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase);
            lock (_sessionLock)
            {
                if (!model && !material && _refitOriginals.Contains(ContentKey(file, sha)))
                    return null;
            }
            var changed = model ? RefitModel.Read(original).WithWindow(plan.Models[relative].ToHashSet(), plan.Window, plan.Hair)
                : material ? RefitMaterial.WithWindow(original, plan.Window)
                : TextureCrop.Crop(TextureFiles.NormalizeMipOffsets(original), plan.Window);
            if (material && changed.AsSpan().SequenceEqual(original))
                continue;
            changes.Add((new RefitFile
            {
                File = file, RelativePath = ModFileMap.FileKey(relative), Backup = string.Empty, OriginalSha256 = sha, OriginalLength = original.LongLength,
                NewSha256 = TextureBackupStore.Hash(changed), NewLength = changed.LongLength,
            }, original, changed));
        }
        token.ThrowIfCancellationRequested();

        var files = changes.Select(change => change.File with
        {
            Backup = TextureBackupStore.StoreBackup(cacheRoot, change.Original, change.File.OriginalSha256, Path.GetExtension(change.File.File).ToLowerInvariant()),
        }).ToList();
        var group = new RefitGroup
        {
            ModDirectory = mod.ModDirectory, ModName = mod.ModName, ModStableId = mod.ModStableId, Window = plan.Window.ToString(), Files = files,
            Refit = DateTimeOffset.UtcNow,
        };
        await WriteRefitAsync(Backups, group, changes.Select(change => (change.Original, change.Changed)).ToList(), _modFiles.ReplaceModFileAsync, history,
            (e, file) => _log.Warning(e, "Could not put {File} back after a failed refit; Restore originals has its backup.", file)).ConfigureAwait(false);
        lock (_sessionLock)
        {
            foreach (var file in files.Where(file => file.File.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)))
                _refitOriginals.Add(ContentKey(file.File, file.OriginalSha256));
        }
        _log.Information($"Refit the {(plan.Hair ? "hair" : "gear")} of {mod.ModName} to the {plan.Window} of its textures: {plan.Textures.Count} textures cut, " +
                         $"{plan.Models.Count} models moved, {group.Files.Sum(file => file.OriginalLength):N0} to {group.Files.Sum(file => file.NewLength):N0} bytes.");
        return group;
    }

    /// <summary>
    /// <see cref="ApplyRefitAsync"/>'s writes through <paramref name="replace"/> (source, expected hash, bytes, what happens after a
    /// conflict): the group is remembered first, then each file gets its refit bytes. When one fails, the files written so far get their
    /// originals back and the group is forgotten (kept when one couldn't be put back, for Restore originals), and nothing is added to the
    /// history. Once every file is written, the group adds its history entry.
    /// </summary>
    internal static async Task WriteRefitAsync(TextureBackupStore backups, RefitGroup group, IReadOnlyList<(byte[] Original, byte[] Changed)> bytes,
        Func<PreviewSource, string, byte[], string, Task> replace, CompressionHistory history, Action<Exception, string>? log = null)
    {
        var files = group.Files;
        backups.RecordRefit(group);
        var written = 0;
        try
        {
            for (; written < files.Count; written++)
                await replace(SourceOf(group, files[written], files[written].OriginalSha256), files[written].OriginalSha256, bytes[written].Changed, Recheck)
                    .ConfigureAwait(false);
        }
        catch
        {
            var stuck = false;
            for (var i = 0; i < written; i++)
            {
                try
                {
                    await replace(SourceOf(group, files[i], files[i].NewSha256), files[i].NewSha256, bytes[i].Original, "It was left as it is").ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    stuck = true;
                    log?.Invoke(e, files[i].File);
                }
            }
            if (!stuck)
                backups.ForgetRefits([group]);
            throw;
        }
        history.Refit(group);
    }

    /// <summary> A file of a mod by its path inside the mod folder, for the refit planner; null when it is missing or lies outside the folder. </summary>
    private static byte[]? ReadModFile(string root, string relative)
    {
        var file = ModFile(root, relative);
        return file is not null && File.Exists(file) ? File.ReadAllBytes(file) : null;
    }

    /// <summary> A model's material names, from its headers; null when it can't be read. </summary>
    private IReadOnlyList<string>? ReadMaterialNames(string root, string relative)
    {
        try
        {
            if (ModFile(root, relative) is not { } file || !File.Exists(file))
                return null;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return RefitModel.ReadMaterialNames(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or OverflowException)
        {
            _log.Debug(e, "Could not read the materials of {File}.", relative);
            return null;
        }
    }

    private static string? ModFile(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var folder = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(folder, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// <summary> Reloads the mods whose files were replaced and redraws the character, once it is free again. </summary>
    private async Task ReloadChangedModsAsync(RunTally tally)
    {
        if (tally.Mods.Count == 0 || _lifetime.IsCancellationRequested)
            return;
        try
        {
            // A fight or cutscene may have started while the textures were encoded. Only Penumbra
            // calls follow, which run on the framework thread anyway.
            _progress = "Waiting to reload the changed mods";
            while (await _framework.RunOnFrameworkThread(Occupied).ConfigureAwait(false))
                await Task.Delay(1000, _lifetime.Token).ConfigureAwait(false);
            _progress = "Reloading the changed mods";
            tally.Warnings.AddRange(await _modFiles.ReloadModsAndRedrawPlayerAsync(tally.Mods).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Unloading; the files are written, and Penumbra reads them on the next load.
        }
        catch (Exception e)
        {
            _log.Warning(e, "Could not reload the mods after compressing textures.");
            tally.Warnings.Add("Couldn't reload the changed mods. Redraw your character in Penumbra.");
        }
    }

    /// <summary> A texture replaced (<paramref name="Entry"/>), kept by the check (<paramref name="Kept"/>), or neither when there was nothing to do. </summary>
    private sealed record Outcome(CompressedTexture? Entry, string? Kept);

    /// <summary>
    /// One texture: one that holds one color becomes a 16 × 16 texture of that color, Penumbra encodes
    /// it and decodes the result, the check compares what its shaders read, and a passing texture is
    /// backed up, remembered under the run and written over its mod file.
    /// </summary>
    private async Task<Outcome> CompressOneAsync(CompressionCandidate candidate, TexInfo info, string cacheRoot, CompressionHistory run, CancellationToken token)
    {
        // Stamped before reading: a file that changes while it is read is read again by the next run.
        var stamp = FileStamp.Of(candidate.File);
        var original = await File.ReadAllBytesAsync(candidate.File, token).ConfigureAwait(false);
        if (original.LongLength > TextureFiles.MaxBytes)
            return new Outcome(null, "it is too large to convert");
        var sha = TextureBackupStore.Hash(original);
        if (stamp is { } read)
            _hashes[candidate.File] = (read, sha);
        if (Verdict(candidate.File, sha) is { } known)
            return new Outcome(null, known);
        // A file still holding what an earlier run wrote is left alone: optimizing it again would make
        // that output its original and drop the backup of the real one.
        if (Backups.CompressedFor(candidate.File) is { } earlier && string.Equals(earlier.CompressedSha256, sha, StringComparison.OrdinalIgnoreCase))
        {
            if (stamp is { } done)
                _manyColors[candidate.File] = done;
            return new Outcome(null, null);
        }

        var source = TextureFiles.NormalizeMipOffsets(original);
        var work = Path.Combine(Path.GetTempPath(), "InstantEdit", "texture-compression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            VerifiedEncodeResult outcome;
            try
            {
                outcome = await VerifiedEncode.RunAsync(new VerifiedEncodeRequest(source, info, candidate.Uses, null, null, AllowSingleColor: true),
                    ConvertAsync, work, token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                lock (_sessionLock)
                    _failed.Add(ContentKey(candidate.File, sha));
                throw;
            }
            if (outcome.Outcome == VerifiedEncodeOutcome.NotCompressible)
            {
                // A compressed texture whose blocks repeat a pattern rather than one color.
                if (stamp is { } seen)
                    _manyColors[candidate.File] = seen;
                return new Outcome(null, null);
            }
            if (outcome.RetriedAtFullSize)
                _log.Debug($"{candidate.Label} holds nearly one color, but shrinking it changes it; compressing it at its own size instead.");
            var result = outcome.Check!;
            var target = outcome.Target;
            var shrunk = outcome.OneColor;
            int width = outcome.Width, height = outcome.Height;
            if (!result.Passed)
            {
                _log.Information($"Kept {candidate.Label} as it is{(shrunk ? " (one color)" : string.Empty)}: {result.Problem} (cut-outs {result.CutoutChange:P3}, tile {result.CutoutTileChange:P1}; " +
                                 $"opacity {result.OpacityChange:P3}, tile {result.OpacityTileChange:P1}; rows {result.RowChange:P4}, tile {result.RowTileChange:P1}; " +
                                 $"normals p99 {result.NormalAngleP99:0.0} degrees, turned {result.NormalTurnedShare:P3}, tile {result.NormalTileTurned:P1}; " +
                                 $"large errors {result.LargeErrorShare:P3}).");
                Backups.RecordKept(new KeptTexture { File = candidate.File, Sha256 = sha, Reason = result.Problem, CheckVersion = CompressionCheck.Version });
                return new Outcome(null, result.Problem);
            }
            token.ThrowIfCancellationRequested();
            var encoded = outcome.Encoded!;

            // The original goes into the cache folder and the list first, so no crash can lose it.
            var backup = TextureBackupStore.StoreBackup(cacheRoot, original, sha);
            var entry = await run.WriteAsync(Backups, new CompressedTexture
            {
                File = candidate.File, ModDirectory = candidate.Source.ModDirectory, ModName = candidate.Source.ModName,
                ModStableId = candidate.Source.ModStableId, RelativePath = candidate.Source.RelativePath, Backup = backup,
                OriginalSha256 = sha, OriginalLength = original.LongLength, OriginalFormat = info.Format,
                CompressedSha256 = TextureBackupStore.Hash(encoded), CompressedLength = encoded.LongLength, CompressedFormat = target,
                Width = info.Width, Height = info.Height, Shrunk = shrunk, Compressed = DateTimeOffset.UtcNow,
            }, () => _modFiles.ReplaceModFileAsync(candidate.Source with { Sha256 = sha }, sha, encoded, Recheck)).ConfigureAwait(false);
            lock (_sessionLock)
                _compressedOriginals.Add(ContentKey(candidate.File, sha));
            _log.Information(!shrunk
                ? $"Compressed {candidate.Label} to {TextureCost.FormatName(target)}: {original.LongLength:N0} to {encoded.LongLength:N0} bytes."
                : $"Shrank {candidate.Label}, one color, from {info.Width} × {info.Height} {TextureCost.FormatName(info.Format)} to {width} × {height} " +
                  $"{TextureCost.FormatName(target)}: {original.LongLength:N0} to {encoded.LongLength:N0} bytes.");
            return new Outcome(entry, null);
        }
        finally
        {
            try { Directory.Delete(work, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.Debug(e, "Could not remove a texture compression work folder."); }
        }
    }

    /// <summary>
    /// Why a texture stays as it is: the check kept this content, Penumbra couldn't convert it this
    /// session, or it was compressed this session and then put back as it was; null when none of these.
    /// </summary>
    private string? Verdict(string file, string sha)
    {
        if (Backups.KeptFor(file, sha, CompressionCheck.Version) is { } kept)
            return kept.Reason;
        var key = ContentKey(file, sha);
        lock (_sessionLock)
        {
            if (_failed.Contains(key))
                return "Penumbra couldn't convert it earlier this session";
            if (_compressedOriginals.Contains(key))
                return "it was compressed earlier, then replaced by its original";
        }
        return null;
    }

    private static string ContentKey(string file, string sha) => file + "\n" + sha;

    /// <summary> <see cref="Verdict"/> without reading the file, when its size and write time are as a run last read it; null otherwise. </summary>
    private string? UnchangedVerdict(string file)
        => _hashes.TryGetValue(file, out var seen) && FileStamp.Of(file) == seen.Stamp ? Verdict(file, seen.Sha256) : null;

    /// <summary>
    /// Has Penumbra convert a file, waiting for it to finish even when a run is cancelled, since it
    /// writes into the work folder; only a conversion that hangs is given up on.
    /// </summary>
    private async Task ConvertAsync(string input, string output, TextureType type, bool mipMaps)
    {
        var conversion = _textureBackend.ConvertAsync(input, output, type, mipMaps);
        if (await Task.WhenAny(conversion, Task.Delay(ConvertTimeout)).ConfigureAwait(false) != conversion)
            throw new TimeoutException("Penumbra took too long to convert the texture.");
        await conversion.ConfigureAwait(false);
    }

    private TexInfo? ReadHeader(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[TextureCost.HeaderSize];
            return stream.Read(head, 0, head.Length) == head.Length ? TextureCost.Read(head) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _log.Debug(e, "Could not read the header of {File}.", file);
            return null;
        }
    }

    /// <summary>
    /// Whether a texture that won't be compressed may still hold one color, to be shrunk. Reads only
    /// as far as the first differing block, and not at all for a file a run already found to hold
    /// more than one color.
    /// </summary>
    private bool MayHoldOneColor(string file, TexInfo info)
    {
        if (!SingleColor.Shrinkable(info))
            return false;
        var stamp = FileStamp.Of(file);
        if (stamp is { } now && _manyColors.TryGetValue(file, out var seen) && seen == now)
            return false;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            if (SingleColor.MayHoldOneColor(stream, info))
                return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _log.Debug(e, "Could not read {File} to look for a single color.", file);
            return false;
        }
        if (stamp is { } read)
            _manyColors[file] = read;
        return false;
    }

    /// <summary> A material of the tree, from its mod file or the game data, for the check to know how its textures are read. </summary>
    private SkinMaterial? ReadMaterial(ResourceNode node)
    {
        try
        {
            byte[]? bytes = null;
            if (node.SourceState == ResourceSourceState.GameData)
                bytes = _data.GetFileAsync<FileResource>(PathRules.NormalizeGamePath(node.ActualPath), CancellationToken.None).GetAwaiter().GetResult()?.Data;
            else if (node.SourceState == ResourceSourceState.LoadedMod && Path.IsPathRooted(node.ActualPath) &&
                     new FileInfo(node.ActualPath) is { Exists: true, Length: > 0 and <= MaxMaterialBytes } info)
                bytes = File.ReadAllBytes(info.FullName);
            return bytes is null ? null : SkinMaterial.Read(bytes);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Debug(e, "Could not read the material {Path} for texture compression.", node.ActualPath);
            return null;
        }
    }

    /// <summary> Files an open texture session writes to, which compression leaves to the session. </summary>
    private static IEnumerable<string> EditedFiles(TextureEditSession session)
    {
        if (session.ModRoot.Length == 0 || session.RelativePath.Length == 0)
            yield break;
        yield return Path.GetFullPath(session.TargetFile);
        foreach (var variant in session.Variants.Where(variant => variant.RelativePath.Length > 0))
            yield return Path.GetFullPath(session.VariantTargetFile(variant));
    }

    /// <summary>
    /// Puts back the originals of what the character has loaded: each optimized texture, and each refit
    /// hairstyle as a whole (<see cref="TextureBackupStore.Covering"/>), whose file still holds what was
    /// written over it. A run in progress is stopped first. Every file it covers is marked restored, so
    /// automatic optimization leaves it alone until Optimize now. Files that changed since are left
    /// alone and keep their backups. Off the framework thread only.
    /// </summary>
    public Task<CompressionRestore> RestoreAsync() => RestoreSelectedAsync(() =>
    {
        _progress = "Reading what your character has loaded";
        var actor = _onScreen.CaptureLocalPlayer(_lifetime.Token) ?? throw new InvalidOperationException("Your character isn't loaded.");
        return TextureBackupStore.Covering(Backups.Compressed, Backups.Refits, CompressionCapture.ModFiles(actor.ResourceRoots));
    }, false);

    /// <summary>
    /// What <see cref="RestoreAsync"/> would put back now: the records that cover what the character has loaded. Restore originals undoes the
    /// save history rows of their runs and refits instead, when it lists them. Off the framework thread only.
    /// </summary>
    public (IReadOnlyList<CompressedTexture> Compressed, IReadOnlyList<RefitGroup> Refits) CoveringLoaded()
    {
        var actor = _onScreen.CaptureLocalPlayer(_lifetime.Token) ?? throw new InvalidOperationException("Your character isn't loaded.");
        return TextureBackupStore.Covering(Backups.Compressed, Backups.Refits, CompressionCapture.ModFiles(actor.ResourceRoots));
    }

    /// <summary>
    /// The save history's undo of one run: the originals of the textures it compressed, whether or not the character has them loaded,
    /// marked restored as <see cref="RestoreAsync"/> marks them. With <paramref name="overwriteChanged"/> a file changed since gets its
    /// original back too. Never for <see cref="Guid.Empty"/>, which every record from before runs had ids shares.
    /// </summary>
    public Task<CompressionRestore> RestoreRunAsync(Guid run, bool overwriteChanged)
        => run == Guid.Empty
            ? throw new ArgumentException("Restore the records without a run by their files.", nameof(run))
            : RestoreSelectedAsync(() => (OfRun(Backups.Compressed, run), []), overwriteChanged);

    /// <summary>As <see cref="RestoreRunAsync"/>, for the records without a run (an imported history row) of these files only.</summary>
    public Task<CompressionRestore> RestoreFilesAsync(IReadOnlyCollection<string> files, bool overwriteChanged)
        => RestoreSelectedAsync(() => (OfFiles(Backups.Compressed, files), []), overwriteChanged);

    /// <summary>As <see cref="RestoreRunAsync"/>, for the refit group made at <paramref name="refit"/>, put back whole or not at all.</summary>
    public Task<CompressionRestore> RestoreRefitGroupAsync(DateTimeOffset refit, bool overwriteChanged)
        => RestoreSelectedAsync(() => ([], OfRefit(Backups.Refits, refit)), overwriteChanged);

    /// <summary> Why <see cref="RestoreRunAsync"/> (<see cref="RestoreFilesAsync"/> for <see cref="Guid.Empty"/>) would refuse before writing; null when it wouldn't. </summary>
    public string? RunRefusal(Guid run, IReadOnlyCollection<string> files)
        => Refusal(Backups, () => run == Guid.Empty ? OfFiles(Backups.Compressed, files) : OfRun(Backups.Compressed, run));

    /// <summary> Why <see cref="RestoreRefitGroupAsync"/> would refuse before writing; null when it wouldn't. </summary>
    public string? RefitRefusal(DateTimeOffset refit) => Refusal(Backups, () => OfRefit(Backups.Refits, refit));

    /// <summary> The list can't be written, or <paramref name="select"/> finds nothing listed: the reason; else null. </summary>
    internal static string? Refusal(TextureBackupStore backups, Func<object> select)
    {
        if (backups.ReadOnly)
            return CacheFolderRules.UnavailableMessage;
        try
        {
            _ = select();
            return null;
        }
        catch (InvalidOperationException e)
        {
            return e.Message;
        }
    }

    /// <summary> One run's records; throws when none is left in the list. </summary>
    internal static IReadOnlyList<CompressedTexture> OfRun(IEnumerable<CompressedTexture> compressed, Guid run)
        => Listed(compressed.Where(entry => entry.Run == run).ToList());

    /// <summary> The records without a run of these files; throws when none is left in the list. </summary>
    internal static IReadOnlyList<CompressedTexture> OfFiles(IEnumerable<CompressedTexture> compressed, IEnumerable<string> files)
    {
        var wanted = files.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Listed(compressed.Where(entry => entry.Run == Guid.Empty && wanted.Contains(Path.GetFullPath(entry.File))).ToList());
    }

    /// <summary> The refit group made at that time; throws when it is no longer in the list. </summary>
    internal static IReadOnlyList<RefitGroup> OfRefit(IEnumerable<RefitGroup> refits, DateTimeOffset refit)
        => Listed(refits.Where(group => group.Refit == refit).ToList());

    private static List<T> Listed<T>(List<T> found) => found.Count > 0 ? found : throw new InvalidOperationException("Its backups are no longer listed.");

    /// <summary>
    /// <see cref="RestoreEntriesAsync"/> over what <paramref name="select"/> picks, as the one job running: a run in progress is stopped first.
    /// Off the framework thread only.
    /// </summary>
    private async Task<CompressionRestore> RestoreSelectedAsync(Func<(IReadOnlyList<CompressedTexture>, IReadOnlyList<RefitGroup>)> select, bool overwriteChanged)
    {
        // Its list can't record what a restore puts back while the cache folder is unavailable: refused before any file is written.
        if (Backups.ReadOnly)
            throw new IOException(CacheFolderRules.UnavailableMessage);
        CancelRun();
        while (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            await Task.Delay(100, _lifetime.Token).ConfigureAwait(false);
        try
        {
            _phase = CompressionPhase.Restoring;
            var (entries, selected) = select();
            var io = new RestoreIo(Backups,
                (source, expected, bytes) => _modFiles.ReplaceModFileAsync(source, expected, bytes, "It was left as it is"),
                mods =>
                {
                    _progress = "Reloading the changed mods";
                    return _modFiles.ReloadModsAndRedrawPlayerAsync(mods);
                },
                entry =>
                {
                    lock (_sessionLock)
                        _compressedOriginals.Remove(ContentKey(entry.File, entry.OriginalSha256));
                },
                files =>
                {
                    lock (_sessionLock)
                        foreach (var file in files)
                            _refitOriginals.Remove(ContentKey(file.File, file.OriginalSha256));
                    _refitChecked.Clear();
                },
                progress => _progress = progress,
                (e, file) => _log.Warning(e, "Could not restore {File}.", file));
            return await RestoreEntriesAsync(io, entries, selected, overwriteChanged).ConfigureAwait(false);
        }
        finally
        {
            _progress = string.Empty;
            _phase = _config.AutoCompressTextures ? CompressionPhase.Watching : CompressionPhase.Off;
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary>
    /// What a restore works through: the list, the mod file write (source, expected hash, bytes), the reload and redraw of the changed
    /// mods, what the service forgets of a restored texture and of a refit group's restored files, the progress line and the log.
    /// </summary>
    internal sealed record RestoreIo(TextureBackupStore Backups, Func<PreviewSource, string, byte[], Task> Replace,
        Func<IReadOnlyCollection<string>, Task<IReadOnlyList<string>>> Reload, Action<CompressedTexture>? Forgotten = null,
        Action<IReadOnlyList<RefitFile>>? RefitRestored = null, Action<string>? Progress = null, Action<Exception, string>? Log = null);

    /// <summary>
    /// Puts back the originals of <paramref name="entries"/> and the refit groups <paramref name="selected"/> (each whole or not at all),
    /// then marks every file they cover restored and reloads the changed mods. A texture whose file holds neither its original nor what
    /// was written over it is left alone and keeps its backup, unless <paramref name="overwriteChanged"/>. Adds no history entry.
    /// </summary>
    internal static async Task<CompressionRestore> RestoreEntriesAsync(RestoreIo io, IReadOnlyList<CompressedTexture> entries, IReadOnlyList<RefitGroup> selected,
        bool overwriteChanged)
    {
        var restored = 0;
        var hairstyles = 0;
        var changed = new List<string>();
        var failed = new List<string>();
        var mods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> warnings = [];
        void ForgetRestored(CompressedTexture entry)
        {
            io.Backups.Forget([entry]);
            io.Forgotten?.Invoke(entry);
        }
        // One compressed texture; false when its file holds neither its original nor what was written over it.
        async Task<bool> RestoreCompressedAsync(CompressedTexture entry)
        {
            try
            {
                if (!File.Exists(entry.File))
                {
                    failed.Add($"{entry.Label}: the file is no longer there");
                    return true;
                }
                var current = TextureBackupStore.Hash(await File.ReadAllBytesAsync(entry.File).ConfigureAwait(false));
                if (string.Equals(current, entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                {
                    ForgetRestored(entry);
                    restored++;
                    return true;
                }
                if (!overwriteChanged && !string.Equals(current, entry.CompressedSha256, StringComparison.OrdinalIgnoreCase))
                    return false;
                var original = File.Exists(entry.Backup) ? await File.ReadAllBytesAsync(entry.Backup).ConfigureAwait(false) : null;
                if (original is null || !string.Equals(TextureBackupStore.Hash(original), entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                {
                    failed.Add($"{entry.Label}: its backup is missing or damaged");
                    return true;
                }
                await io.Replace(SourceOf(entry), current, original).ConfigureAwait(false);
                ForgetRestored(entry);
                restored++;
                mods.Add(entry.ModDirectory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
            {
                io.Log?.Invoke(e, entry.File);
                failed.Add($"{entry.Label}: {e.Message}");
            }
            return true;
        }

        var afterRefits = new List<CompressedTexture>();
        for (var i = 0; i < entries.Count; i++)
        {
            io.Progress?.Invoke($"Restoring {i + 1} of {entries.Count}: {Path.GetFileName(entries[i].RelativePath)}");
            if (!await RestoreCompressedAsync(entries[i]).ConfigureAwait(false))
                afterRefits.Add(entries[i]);
        }
        // Refit hair after the compressed textures, which may have been cut by a refit first, and
        // the newest group first: an older one sharing a model expects what the newer one found.
        var groups = Enumerable.Reverse(selected).ToList();
        for (var i = 0; i < groups.Count; i++)
        {
            io.Progress?.Invoke($"Restoring refit {i + 1} of {groups.Count}");
            var files = await RestoreRefitWholeAsync(groups[i], io.Replace, changed, failed, io.Log, overwriteChanged).ConfigureAwait(false);
            if (files is null)
                continue;
            io.RefitRestored?.Invoke(files);
            io.Backups.UpdateRefit(groups[i], []);
            if (files.Count > 0)
            {
                hairstyles++;
                mods.Add(groups[i].ModDirectory);
            }
        }
        // A texture compressed before its hair was refit holds what it was compressed to again only
        // once the refit is undone.
        foreach (var entry in afterRefits)
            if (!await RestoreCompressedAsync(entry).ConfigureAwait(false))
                changed.Add(entry.Label);
        io.Backups.MarkRestored(entries.Select(entry => entry.File).Concat(selected.SelectMany(group => group.Files).Select(file => file.File)));
        if (mods.Count > 0)
            warnings = await io.Reload(mods).ConfigureAwait(false);
        return new CompressionRestore(restored, changed, failed, warnings, hairstyles);
    }

    /// <summary>
    /// What putting back a refit group would do, worked out before anything is written: the files that still
    /// hold what the refit wrote (with their originals, read and verified, and the refit bytes to put back if a
    /// later write fails), and why any other file blocks it.
    /// </summary>
    internal sealed record RefitRestorePlan(IReadOnlyList<(RefitFile File, byte[] Original, byte[] Refit)> Restorable, List<string> Changed,
        List<string> Failed)
    {
        /// <summary> A file that is neither the original nor what the refit wrote, is gone, or has no usable backup. </summary>
        public bool Blocked => Changed.Count > 0 || Failed.Count > 0;
    }

    /// <param name="overwriteChanged">A file changed since is put back too, as one still holding what the refit wrote is.</param>
    internal static async Task<RefitRestorePlan> PlanRefitRestoreAsync(RefitGroup group, Action<Exception, string>? log = null, bool overwriteChanged = false)
    {
        var restorable = new List<(RefitFile File, byte[] Original, byte[] Refit)>();
        var changed = new List<string>();
        var failed = new List<string>();
        foreach (var file in group.Files)
        {
            var label = $"{group.ModName}: {file.RelativePath}";
            try
            {
                if (!File.Exists(file.File))
                {
                    failed.Add($"{label}: the file is no longer there");
                    continue;
                }
                var refit = await File.ReadAllBytesAsync(file.File).ConfigureAwait(false);
                var current = TextureBackupStore.Hash(refit);
                if (string.Equals(current, file.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!overwriteChanged && !string.Equals(current, file.NewSha256, StringComparison.OrdinalIgnoreCase))
                {
                    changed.Add(label);
                    continue;
                }
                var original = File.Exists(file.Backup) ? await File.ReadAllBytesAsync(file.Backup).ConfigureAwait(false) : null;
                if (original is null || !string.Equals(TextureBackupStore.Hash(original), file.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                {
                    failed.Add($"{label}: its backup is missing or damaged");
                    continue;
                }
                restorable.Add((file, original, refit));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
            {
                log?.Invoke(e, file.File);
                failed.Add($"{label}: {e.Message}");
            }
        }
        return new RefitRestorePlan(restorable, changed, failed);
    }

    /// <summary>
    /// Puts a refit group back together or not at all. A refit changed the hair's model, its materials and its
    /// textures to go with each other (the cropped texture and the model's moved UVs); undoing some of them would
    /// leave the model reading a full-size texture's UVs from a cropped one. So when any file of the group changed
    /// since (unless <paramref name="overwriteChanged"/>), is gone, or has no usable backup, nothing of it is written,
    /// the group stays whole, and the files in the way are reported. The writes go through <paramref name="replace"/>
    /// (source, expected hash, bytes), and when one fails the files already written get what they held back. The files
    /// written back, or null when the group was left as it is.
    /// </summary>
    internal static async Task<IReadOnlyList<RefitFile>?> RestoreRefitWholeAsync(RefitGroup group, Func<PreviewSource, string, byte[], Task> replace,
        List<string> changed, List<string> failed, Action<Exception, string>? log = null, bool overwriteChanged = false)
    {
        var plan = await PlanRefitRestoreAsync(group, log, overwriteChanged).ConfigureAwait(false);
        changed.AddRange(plan.Changed);
        failed.AddRange(plan.Failed);
        var leftAsItIs = $"{group.ModName}: this refit was left unchanged because some of its files can't be restored together";
        if (plan.Blocked)
        {
            failed.Add(leftAsItIs);
            return null;
        }

        var restored = new List<(RefitFile File, byte[] Refit)>();
        foreach (var (file, original, refit) in plan.Restorable)
        {
            try
            {
                var current = TextureBackupStore.Hash(refit);
                await replace(SourceOf(group, file, current), current, original).ConfigureAwait(false);
                restored.Add((file, refit));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
            {
                log?.Invoke(e, file.File);
                failed.Add($"{group.ModName}: {file.RelativePath}: {e.Message}");
                // A model back to its original reads the cropped texture with the wrong UVs: what was written goes back to the refit.
                foreach (var (done, refitBytes) in restored)
                {
                    try
                    {
                        await replace(SourceOf(group, done, done.OriginalSha256), done.OriginalSha256, refitBytes).ConfigureAwait(false);
                    }
                    catch (Exception undo) when (undo is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
                    {
                        log?.Invoke(undo, done.File);
                        failed.Add($"{group.ModName}: {done.RelativePath}: {undo.Message}");
                    }
                }
                failed.Add(leftAsItIs);
                return null;
            }
        }
        return restored.Select(item => item.File).ToList();
    }

    /// <summary>
    /// Part of the automatic cache cleanup: forgets originals backed up more than
    /// <see cref="Configuration.CacheCleanupDays"/> ago and deletes their copies. Skipped while a run or
    /// a restore is busy; the next cleanup catches up.
    /// </summary>
    public void ExpireBackups()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return;
        try
        {
            string? cacheRoot;
            try
            {
                cacheRoot = TextureFiles.CacheRootFor(_config.TextureCacheDirectory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                cacheRoot = null;
            }
            var (forgotten, strays) = Backups.Expire(cacheRoot, DateTimeOffset.UtcNow - _config.CacheRetention);
            if (forgotten > 0 || strays > 0)
                _log.Information($"Cache cleanup removed the originals of {forgotten:N0} optimized files and {strays:N0} stray copies, older than " +
                                 $"{_config.CacheRetentionDays} days.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warning(e, "Could not clean up old texture backups.");
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private static PreviewSource SourceOf(RefitGroup group, RefitFile file, string sha256) => new()
    {
        GamePath = file.RelativePath,
        ActualPath = file.File,
        State = ResourceSourceState.LoadedMod,
        ModName = group.ModName,
        ModDirectory = group.ModDirectory,
        RelativePath = file.RelativePath,
        ModStableId = group.ModStableId,
        Sha256 = sha256,
    };

    private static PreviewSource SourceOf(CompressedTexture entry) => new()
    {
        GamePath = entry.RelativePath,
        ActualPath = entry.File,
        State = ResourceSourceState.LoadedMod,
        ModName = entry.ModName,
        ModDirectory = entry.ModDirectory,
        RelativePath = entry.RelativePath,
        ModStableId = entry.ModStableId,
        Sha256 = entry.CompressedSha256,
    };

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        _clientState.Login -= OnLogin;
        Unsubscribe();
        _lifetime.Cancel();
        CancelRun();
    }
}
