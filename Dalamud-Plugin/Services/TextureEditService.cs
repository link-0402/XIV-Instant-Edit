using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InstantEdit.Models;
using InstantEdit.Services.History;
using InstantEdit.Services.Painter;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Previews;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Services.TextureEditor;
using InstantEdit.Studio.Services;
using Penumbra.Api.Enums;

namespace InstantEdit.Services;

/// <summary>Owns persistent working images. A single queue serializes saves, restores and destination changes.</summary>
public sealed class TextureEditService : IDisposable
{
    private static readonly TimeSpan StaleSessionAge = TimeSpan.FromDays(1);
    private static readonly TimeSpan CacheCleanupInterval = TimeSpan.FromHours(1);

    private sealed class Runtime(TextureEditSession session) : IDisposable
    {
        public TextureEditSession Session = session;
        public FileSystemWatcher? Watcher;
        public long ChangedAt;
        public long Generation;
        public long LastScan;
        public long ObservedGeneration = -1;
        public long ObservedLength = -1;
        public long ObservedWrite;
        public string FailedHash = "";
        public int Failures;
        public long RetryAt;
        /// <summary>The working image's last failed save only had to wait.</summary>
        public bool Waiting;
        /// <summary>When saves started waiting for Penumbra to list the mod again (tick count), or 0.</summary>
        public long UnlistedSince;
        public volatile bool Enabled = !session.Paused;
        /// <summary>1 while the in-game Texture Editor owns the session; in memory only.</summary>
        public int Claimed;
        public long VariantGeneration;
        /// <summary>When an owed rebase (<see cref="TextureEditSession.OwnWriteRebaseOwed"/>) is tried again (tick count); 0, due, until it was tried here.</summary>
        public long RebaseRetryAt;
        /// <summary>Save tracking per variant TGA name; only touched while holding the queue gate.</summary>
        public readonly Dictionary<string, VariantState> Variants = new(StringComparer.OrdinalIgnoreCase);
        public void Changed() { Interlocked.Exchange(ref ChangedAt, Environment.TickCount64); Interlocked.Increment(ref Generation); }
        public void VariantChanged() { Interlocked.Exchange(ref ChangedAt, Environment.TickCount64); Interlocked.Increment(ref VariantGeneration); }
        public VariantState StateFor(string name)
        {
            if (!Variants.TryGetValue(name, out var state)) Variants[name] = state = new VariantState();
            return state;
        }
        /// <summary>Forgets a failed save of the working image, so nothing waits for its next attempt.</summary>
        public void Succeeded()
        {
            FailedHash = "";
            Failures = 0;
            RetryAt = 0;
            Waiting = false;
            UnlistedSince = 0;
            Session.Waiting = false;
        }
        public void Dispose() { Enabled = false; Interlocked.Increment(ref Generation); Watcher?.Dispose(); }
    }

    private sealed class VariantState
    {
        public long ObservedGeneration = -1;
        public long ObservedLength = -1;
        public long ObservedWrite;
        public string FailedHash = "";
        public int Failures;
        public long RetryAt;
        public bool Waiting;
    }

    /// <summary>TGAs in the working folder that the service writes itself, so they are never variants.</summary>
    private static readonly HashSet<string> ReservedTgaNames = new(StringComparer.OrdinalIgnoreCase) { "snapshot.tga", "texture.tga" };
    /// <summary>Scratch folder for variant conversions, kept out of the watched top level.</summary>
    private const string VariantWorkFolder = "variant-work";
    /// <summary>Scratch folder for a save's compression check, removed once the save is encoded.</summary>
    private const string CompressionWorkFolder = "compression-work";

    private readonly ITextureEditBackend _backend;
    private readonly Configuration _config;
    private readonly ModelBackupStore _backups;
    private readonly Action<Exception, string> _log;
    private readonly HistoryLog? _history;
    /// <summary>The Texture Editor's layers of saved textures.</summary>
    private readonly TextureProjectStore _projects;
    private readonly string _catalog;
    private readonly ConcurrentDictionary<Guid, Runtime> _sessions = new();
    /// <summary>Entries of the session list that couldn't be loaded, written back as they are so nothing drops them.</summary>
    private readonly List<JsonElement> _skippedEntries = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _life = new();
    private readonly Task _worker;
    private readonly bool _watch;
    private readonly TimeSpan _cacheCleanupInterval;
    private TextureEditSession[] _snapshot = [];
    /// <summary>
    /// 1 when the save history changed or a save conflicted since sessions last looked for the plugin's own writes over their files
    /// (<see cref="AdoptOwnWritesAsync"/>). Starts at 1, so sessions left in conflict by such writes come back at startup.
    /// </summary>
    private int _ownWritesPending = 1;
    /// <summary>
    /// Each file those passes read, with its size, write time and hash, so a file that didn't change isn't read again on every
    /// history change. Touched under the queue gate.
    /// </summary>
    private readonly Dictionary<string, (long Length, long Write, string Hash)> _checkedFiles = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<TextureEditSession> Sessions => Volatile.Read(ref _snapshot);
    public string StartupError { get; private set; } = "";

    /// <summary> Raised (on the service's worker) with the destination path after a save or restore replaced it. </summary>
    public event Action<string>? FileChanged;

    /// <summary> Sessions this returns true for are never removed as stale (a Painter project still links them). </summary>
    internal Func<Guid, bool>? KeepSession { get; set; }

    /// <summary> How long a changed file must stay the same before its save is converted. </summary>
    internal TimeSpan SaveSettle { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary> How long saves wait for Penumbra to list a session's mod again before the session pauses. </summary>
    internal TimeSpan UnlistedModPause { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary> How long a session waits before the rebase that ends its own-write conflict is tried again after it had to wait. </summary>
    internal TimeSpan OwnWriteRebaseRetry { get; set; } = TimeSpan.FromSeconds(5);

    private void RaiseFileChanged(string path)
    {
        try
        {
            FileChanged?.Invoke(path);
        }
        catch (Exception error)
        {
            _log(error, "A texture file-changed handler failed.");
        }
    }
    internal Task Completion => _worker;

    internal TextureEditService(ITextureEditBackend backend, Configuration config, string configDirectory,
        ModelBackupStore backups, Action<Exception, string> log, bool watch = true, TimeSpan? cacheCleanupInterval = null, HistoryLog? history = null)
    {
        _backend = backend; _config = config; _backups = backups; _log = log; _history = history;
        _projects = new TextureProjectStore(EnsureConfiguredCache, log);
        _watch = watch;
        _cacheCleanupInterval = cacheCleanupInterval ?? CacheCleanupInterval;
        if (_cacheCleanupInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(cacheCleanupInterval));
        _catalog = Path.Combine(configDirectory, "TextureSessions.json");
        var idleSince = DateTime.UtcNow - StaleSessionAge;
        try
        {
            if (File.Exists(_catalog))
            {
                var restored = JsonSerializer.Deserialize<JsonElement[]>(TextureFiles.Read(_catalog))
                    ?? throw new IOException("Invalid texture session list.");
                foreach (var entry in restored)
                {
                    try { RestoreSession(entry.Deserialize<TextureEditSession>() ?? throw new IOException("Invalid texture session."), idleSince); }
                    catch (Exception error)
                    {
                        _skippedEntries.Add(entry);
                        _log(error, $"Texture session {EntryText(entry, "Id")} ({EntryText(entry, "GamePath")}) couldn't be loaded and was skipped. Its entry is kept.");
                    }
                }
            }
        }
        catch (Exception error)
        {
            StartupError = "Couldn't load texture sessions. The existing list was kept. " + error.Message;
            _log(error, StartupError);
        }
        Publish();
        foreach (var runtime in _sessions.Values.Where(runtime => runtime.Enabled))
            ArmWatcher(runtime);
        if (_history is not null) _history.Changed += OnHistoryChanged;
        _worker = watch ? Task.Run(WatchLoopAsync) : Task.CompletedTask;
    }

    /// <summary>Takes one entry of the session list back; throws when it can't be used.</summary>
    private void RestoreSession(TextureEditSession restoredSession, DateTime idleSince)
    {
        // Sessions written before resolved vanilla paths were
        // persisted used GamePath for both values. Preserve those
        // sessions while allowing new captures to distinguish a
        // file-swapped source.
        var s = restoredSession.NeedsMod && restoredSession.ResolvedGamePath.Length == 0
            ? restoredSession with { ResolvedGamePath = restoredSession.GamePath }
            : restoredSession;
        s.Variants ??= [];
        if (s.Variants.Any(v => !PathRules.IsSafeVariantName(v.Name) ||
                (v.RelativePath.Length > 0 && !ModPaths.IsSafeGameResourcePath(v.RelativePath, ".tex"))))
            throw new IOException("Invalid texture variant.");
        if (s.Id == Guid.Empty || !ModPaths.IsSafeGameResourcePath(s.GamePath, ".tex") ||
            !ModPaths.IsSafeGameResourcePath(s.RelativePath, ".tex") ||
            (s.NeedsMod && !ModPaths.IsSafeGameResourcePath(s.ResolvedGamePath, ".tex")) ||
            (s.PendingCopy is { } copy && !TextureCopies.IsSafe(copy)))
            throw new IOException("Invalid texture session identity.");
        TextureFiles.EnsureLocalPath(s.Directory);
        MigrateLegacyWorkingFile(s);
        TextureFiles.EnsureLocalPath(s.TargetFile);
        _ = TextureFiles.OutputType(s.Format);
        // Sessions from before uncompressed saves always saved in their captured format.
        if (s.SavedFormat == 0) s.SavedFormat = s.Format;
        if (!TextureFiles.IsSessionFormat(s.SavedFormat, s)) throw new IOException("Invalid texture session format.");
        // Sessions carry on as they were across plugin reloads and game restarts. One left
        // alone for a day is paused, so automatic cache cleanup can remove it.
        if (s.PixelHash.Length == 0)
        {
            s.Paused = true;
            s.Status = "This session didn't finish opening. Discard it and open the texture again.";
        }
        else if (!s.Paused && !s.Conflict)
        {
            var latest = LastActivity(s);
            s.Paused = latest is null || latest < idleSince;
            s.Status = latest is null ? "The working folder can't be read. Discard the session and open the texture again."
                : s.Paused ? "Paused after a day without saves. Open the texture or Resume to continue."
                : "Watching for saves";
        }
        if (!_sessions.TryAdd(s.Id, new Runtime(s))) throw new IOException("Duplicate texture session identity.");
    }

    private static string EntryText(JsonElement entry, string name)
        => entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : "unknown";

    /// <summary>
    /// Raised from writers' threads, and from this service's own history rows while it holds the queue gate, so it only
    /// marks the next pass; it never waits for the gate.
    /// </summary>
    private void OnHistoryChanged() => Volatile.Write(ref _ownWritesPending, 1);

    public string EnsureConfiguredCache()
    {
        if (!string.IsNullOrWhiteSpace(_config.TextureCacheDirectory))
            return TextureFiles.EnsureCacheRoot(_config.TextureCacheDirectory);

        // Keep sessions created by the pre-centralized implementation usable if
        // the plugin has not yet run its startup migration (notably in tests).
        if (!string.IsNullOrWhiteSpace(_config.TextureCacheRoot))
            return TextureFiles.ValidateCache(_config.TextureCacheRoot);

        return TextureFiles.EnsureCacheRoot(Path.GetTempPath());
    }

    public void RequestCacheCleanup()
    {
        if (!_config.AutomaticCacheCleanup) return;
        _ = Task.Run(async () =>
        {
            try { await CleanupStaleSessionsAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) when (_life.IsCancellationRequested) { return; }
            catch (Exception error) { _log(error, "Texture cache cleanup failed; existing sessions were retained."); }
            RunAdditionalCacheCleanup();
        });
    }

    /// <summary>
    /// More automatic cache cleanup, such as old Game Files exports. It runs on a background thread
    /// after the stale texture sessions', whenever automatic cleanup is on: at startup, hourly and
    /// when the cache settings change.
    /// </summary>
    internal Action? AdditionalCacheCleanup { get; set; }

    private void RunAdditionalCacheCleanup()
    {
        if (!_config.AutomaticCacheCleanup || AdditionalCacheCleanup is not { } cleanup) return;
        try { cleanup(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { _log(error, "Cache cleanup failed; the remaining files were kept."); }
    }

    internal async Task<int> CleanupStaleSessionsAsync()
    {
        if (!_config.AutomaticCacheCleanup) return 0;
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            EnsureReady();
            var cutoff = DateTime.UtcNow - StaleSessionAge;
            var removed = 0;
            foreach (var runtime in _sessions.Values.ToArray())
            {
                var session = runtime.Session;
                if (runtime.Enabled || !session.Paused || Volatile.Read(ref runtime.Claimed) == 1 || !IsStaleSession(session, cutoff)) continue;
                // A Painter project can send to this texture again whenever it is reopened.
                if (KeepSession?.Invoke(session.Id) == true) continue;
                runtime.Dispose();
                try
                {
                    if (!DeleteOwnedWorkingDirectory(session)) continue;
                    if (_sessions.TryRemove(session.Id, out _)) removed++;
                }
                catch (Exception error)
                {
                    _log(error, "Could not remove a stale texture session; it was retained.");
                }
            }
            if (removed > 0) Persist();
            return removed;
        }
        finally { _gate.Release(); }
    }

    public async Task<Guid> StartAsync(TextureEditRequest request, bool launchEditor = true)
    {
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            EnsureReady();
            // A session only conflicting over the plugin's own write is reused, not opened twice.
            await AdoptOwnWritesAsync().ConfigureAwait(false);
            // A copy only changes the one material, so even a shared texture such as white.tex can be copied.
            var blocked = request.Copy is null ? SharedTextures.EditBlock(request.GamePath, string.IsNullOrEmpty(request.ModDirectory)) : "";
            if (blocked.Length > 0) throw new IOException(blocked);
            var existing = _sessions.Values.FirstOrDefault(r => IsReusableFor(r.Session, request));
            // The Texture Editor's own open passes launchEditor false, as the Painter job does.
            if (launchEditor && existing is not null && Volatile.Read(ref existing.Claimed) == 1) throw new InvalidOperationException(ClaimedMessage);
            if (launchEditor) ValidateEditor();
            if (existing is not null)
            {
                if (launchEditor) Launch(EditorFileFor(existing.Session, request));
                ResumeIfPaused(existing);
                return existing.Session.Id;
            }
            var root = EnsureConfiguredCache();
            var source = await _backend.CaptureAsync(request, _life.Token).ConfigureAwait(false);
            _life.Token.ThrowIfCancellationRequested();
            var session = source.Session with
            {
                CacheRoot = root, SavedFormat = source.Session.Format, Paused = true, Status = "Preparing working image",
            };
            TextureFiles.EnsureLocalPath(session.Directory);
            Directory.CreateDirectory(session.Directory);
            var runtime = new Runtime(session);
            _sessions[session.Id] = runtime;
            Persist();
            try
            {
                var original = Path.Combine(session.Directory, "original.tex");
                // Kept with its mip offsets normalized, so Penumbra can convert it and restoring it
                // writes a header that describes its data.
                File.WriteAllBytes(original, TextureFiles.NormalizeMipOffsets(source.Bytes));
                await _backend.ConvertAsync(original, session.WorkingFile, TextureType.Targa, false).ConfigureAwait(false);
                _life.Token.ThrowIfCancellationRequested();
                var tga = TextureFiles.Read(session.WorkingFile);
                TextureFiles.ValidateTga(tga, session.Width, session.Height);
                var pixels = Path.Combine(session.Directory, "pixels.tex");
                await _backend.ConvertAsync(session.WorkingFile, pixels, TextureType.RgbaTex, false).ConfigureAwait(false);
                _life.Token.ThrowIfCancellationRequested();
                session.PixelHash = TextureFiles.PixelHash(TextureFiles.Read(pixels));
                session.WorkingHash = TextureFiles.Hash(tga);
                session.Paused = false;
                session.Status = session.PendingCopy is null ? "Watching for saves" : "Watching; the first save makes the copy";
                runtime.Enabled = true;
                ArmWatcher(runtime);
                Persist();
                if (launchEditor) Launch(session.WorkingFile);
                return session.Id;
            }
            catch (Exception error)
            {
                runtime.Enabled = false;
                session.Paused = true;
                session.Status = "Could not open texture: " + error.Message;
                Persist();
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Copies a texture that another mod provides (a library such as a MatCap pack) into the mod of the material
    /// in <see cref="TextureEditRequest.Copy"/>, unchanged, and points the material at the copy, so that mod no
    /// longer needs the other one. No session or editor opens. Returns the refresh's status.
    /// </summary>
    public async Task<string> DuplicateIntoModAsync(TextureEditRequest request)
    {
        if (request.Copy is null) throw new ArgumentException("A duplicate needs the material it is made for.", nameof(request));
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            EnsureReady();
            var source = await _backend.CaptureAsync(request, _life.Token).ConfigureAwait(false);
            _life.Token.ThrowIfCancellationRequested();
            // Written with its mip offsets normalized, as a restored original is.
            var tex = TextureFiles.NormalizeMipOffsets(source.Bytes);
            var commit = await _backend.CommitAsync(source.Session, tex, () => !_life.IsCancellationRequested, _life.Token).ConfigureAwait(false);
            RecordCopy(source.Session, commit);
            _life.Token.ThrowIfCancellationRequested();
            return await _backend.RefreshAsync([new TextureRefresh(source.Session, null)], _life.Token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// A session that finished opening and has no source conflict continues when its texture is opened again.
    /// A vanilla session belongs to its destination mod, so it only continues within the same Painter project.
    /// </summary>
    internal static bool IsReusableFor(TextureEditSession session, TextureEditRequest request)
        => !session.Conflict && session.PixelHash.Length > 0 &&
           (request.Copy is { } copy
               // A copy not saved yet continues when the same texture is copied for the same material again.
               ? session.PendingCopy is { } pending && SameCopy(session, pending, request, copy)
               : session.PendingCopy is null && IsReusableEdit(session, request));

    private static bool SameCopy(TextureEditSession session, TextureCopyPlan pending, TextureEditRequest request, TextureCopyMaterial copy)
        => string.Equals(pending.SourceGamePath, request.GamePath, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(pending.SourceFile, string.IsNullOrEmpty(request.ModDirectory) ? PathRules.NormalizeGamePath(request.ActualPath) : request.ActualPath,
               StringComparison.OrdinalIgnoreCase) &&
           string.Equals(session.ModDirectory, copy.ModDirectory, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(pending.MaterialRelativePath, copy.RelativePath, StringComparison.OrdinalIgnoreCase) &&
           session.ObjectIndex == request.ObjectIndex && session.ActorAddress == request.ActorAddress;

    private static bool IsReusableEdit(TextureEditSession session, TextureEditRequest request)
        => (string.IsNullOrEmpty(request.ModDirectory)
               ? session.NewModName.Length > 0 && session.JobId == request.JobId && session.GamePath == request.GamePath && session.CollectionId.HasValue &&
                 session.ObjectIndex == request.ObjectIndex && session.ActorAddress == request.ActorAddress
               : string.Equals(session.TargetFile, request.ActualPath, StringComparison.OrdinalIgnoreCase) ||
                 VariantShowing(session, request) is not null);

    /// <summary>The variant whose TEX the request shows, when the actor has that option selected.</summary>
    private static TextureVariant? VariantShowing(TextureEditSession session, TextureEditRequest request)
        => session.Variants.FirstOrDefault(v => v.RelativePath.Length > 0 &&
            string.Equals(session.VariantTargetFile(v), request.ActualPath, StringComparison.OrdinalIgnoreCase));

    /// <summary>Reopening a texture that shows a variant opens that variant's TGA.</summary>
    private static string EditorFileFor(TextureEditSession session, TextureEditRequest request)
        => VariantShowing(session, request) is { } variant && File.Exists(session.VariantWorkingFile(variant))
            ? session.VariantWorkingFile(variant)
            : session.WorkingFile;

    /// <summary>A top-level TGA in the working folder other than the working image and the service's own files.</summary>
    internal static bool IsVariantFileName(TextureEditSession session, string? fileName)
        => fileName is not null && fileName == Path.GetFileName(fileName) &&
           Path.GetExtension(fileName).Equals(".tga", StringComparison.OrdinalIgnoreCase) &&
           !fileName.Equals(Path.GetFileName(session.WorkingFile), StringComparison.OrdinalIgnoreCase) &&
           !ReservedTgaNames.Contains(fileName);

    public TextureEditSession? FindReusable(TextureEditRequest request) => Sessions.FirstOrDefault(s => IsReusableFor(s, request));

    public const string ClaimedMessage = "Close the Texture Editor first";

    /// <summary>
    /// The in-game Texture Editor owns a session while it is open: the watcher skips it and session actions
    /// refuse. Kept in memory only, apart from <see cref="TextureEditSession.Paused"/>. False if already claimed or unknown.
    /// </summary>
    public bool Claim(Guid id) => _sessions.TryGetValue(id, out var runtime) && Interlocked.CompareExchange(ref runtime.Claimed, 1, 0) == 0;

    public void Release(Guid id)
    {
        if (!_sessions.TryGetValue(id, out var runtime) || Interlocked.Exchange(ref runtime.Claimed, 0) == 0) return;
        // A TGA written by something else while claimed is read again.
        runtime.Changed();
        runtime.VariantChanged();
    }

    public bool IsClaimed(Guid id) => _sessions.TryGetValue(id, out var runtime) && Volatile.Read(ref runtime.Claimed) == 1;

    private void EnsureUnclaimed(Guid id)
    {
        if (IsClaimed(id)) throw new InvalidOperationException(ClaimedMessage);
    }

    /// <summary>The TGA <see cref="EditorFileFor"/> opens for the request, and its variant's name (null for the working image).</summary>
    public (string File, string? Variant) EditorTarget(Guid id, TextureEditRequest request)
    {
        var s = Get(id).Session;
        var file = EditorFileFor(s, request);
        return (file, string.Equals(file, s.WorkingFile, StringComparison.OrdinalIgnoreCase) ? null : Path.GetFileNameWithoutExtension(file));
    }

    /// <summary>
    /// The texture the Texture Editor opens for the request. Its layers come with it when the file is as they were saved: the hash
    /// alone decides. Otherwise it is what the file holds now, or the working TGA: when the file is this session's save of it, whose
    /// compression it doesn't have, when another program changed it and that isn't saved yet, or when the file can't be read.
    /// </summary>
    internal async Task<EditorOpening> OpenInEditorAsync(Guid id, TextureEditRequest request)
    {
        string file, target = "";
        string? variant;
        byte[]? tex = null;
        // The hash of the file the working TGA was saved to; null when it wasn't, or something else may have been written since.
        string? savedAs = null;
        TextureEditSession s;
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            s = Get(id).Session;
            (file, variant) = EditorTarget(id, request);
            var showing = variant is null ? null : FindVariant(s, variant);
            try
            {
                var working = File.Exists(file);
                if (!working || TextureFiles.Hash(TextureFiles.Read(file)) == (showing?.WorkingHash ?? s.WorkingHash))
                {
                    if (working && (showing is null ? s is { LastSaved: not null, ExternalBaseline: false, RestoredWorkingWrite: null }
                            : showing is { LastSaved: not null, ExternalBaseline: false }))
                        savedAs = showing?.LastCommittedHash ?? s.LastCommittedHash;
                    if (showing is not null) target = s.VariantTargetFile(showing);
                    else if (!s.NeedsMod && s.PendingCopy is null) target = s.TargetFile;
                    tex = TextureFiles.Read(target.Length > 0 ? target : Path.Combine(s.Directory, "original.tex"));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _log(error, "The Texture Editor couldn't read a texture's file; it opens the working TGA.");
            }
        }
        finally { _gate.Release(); }
        var lost = false;
        if (tex is not null)
        {
            var hash = TextureFiles.Hash(tex);
            if (target.Length > 0)
            {
                (var project, lost) = _projects.Load(target, hash);
                if (project is not null) return new EditorOpening(project.Original, project.OriginalHash, project.Stack, project.Painted, variant, false);
            }
            if (hash == savedAs) return FromWorkingTga();
            try
            {
                try { return new EditorOpening(TextureProjectStore.Decode(tex), hash, [], null, variant, lost); }
                catch (Exception error) when (error is InvalidDataException or NotSupportedException)
                {
                    // A format only the converter reads (BC4). Its layers can't reopen over the file, so they keep the pixels.
                    var pixels = await ReadImageAsync(s, Path.GetFileName(file) + ".tex", tex, $"{OverlayScratch}{Guid.NewGuid():N}").ConfigureAwait(false);
                    return new EditorOpening(pixels, "", [], null, variant, lost);
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log(error, "The Texture Editor couldn't decode a texture's file; it opens the working TGA.");
            }
        }
        return FromWorkingTga();

        EditorOpening FromWorkingTga() => new(TgaImage.Read(File.ReadAllBytes(file)), "", [], null, variant, lost);
    }

    /// <summary>
    /// Keeps the layers of a <see cref="SaveFromEditorAsync"/> that went through, so the texture opens with them again. Returns the
    /// hash the original is kept under, which the next call takes as <paramref name="originalHash"/>; null when they couldn't be kept.
    /// </summary>
    internal string? KeepLayers(Guid id, EditorSave save, IReadOnlyList<TextureAdjustment> stack, RgbaImage original, RgbaImage? painted, string originalHash)
    {
        try { return _projects.Keep(save, stack, original, painted, originalHash, Copies()); }
        catch (Exception error)
        {
            _log(error, "The Texture Editor's layers couldn't be kept; the texture itself was saved.");
            return null;
        }

        // Where the original's file still is: the save backed it up, or it is the one the session captured.
        IEnumerable<string> Copies()
        {
            foreach (var backup in _backups.List(save.ModDirectory, save.RelativePath).Take(KeptVersions))
                yield return _backups.Resolve(backup.TargetId, backup.Name);
            yield return Path.Combine(Get(id).Session.Directory, "original.tex");
        }
    }

    /// <summary>
    /// Deletes the Texture Editor's layers of files that no longer are as they were saved, after "Keep for", unless a backup or a session's
    /// captured original can still bring the file back. Reads and hashes mod files: never on the game thread.
    /// </summary>
    internal void CleanUpProjects(DateTimeOffset now)
    {
        var cache = EnsureConfiguredCache();
        _projects.CleanUp(_config.CacheRetention, now, record => File.Exists(Path.Combine(cache, "texture-backups", record.SavedHash + ".tex")) ||
            File.Exists(Path.Combine(cache, Studio.Services.Backups.ModBackupStore.FolderName, record.SavedHash)) ||
            _backups.List(record.ModDirectory, record.RelativePath).Any(backup => MayHold(() => _backups.Resolve(backup.TargetId, backup.Name), record.SavedHash)) ||
            // Restore original writes this one back at any age. A variant goes back only to its backups.
            Sessions.Any(s => string.Equals(Path.GetFullPath(s.TargetFile), record.Target, StringComparison.OrdinalIgnoreCase) &&
                MayHold(() => Path.Combine(s.Directory, "original.tex"), record.SavedHash)));

        static bool MayHold(Func<string> file, string hash)
        {
            try { return TextureFiles.Hash(TextureFiles.Read(file())) == hash; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
            // One that can't be read may be the one.
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
        }
    }

    /// <summary>
    /// Saves the Texture Editor's image: it goes over the working TGA (or <paramref name="variant"/>'s) and through the
    /// usual save, with its backup, encode, commit and version. Works while claimed. Returns the file it wrote, off the
    /// game thread, so <see cref="KeepLayers"/> can follow.
    /// </summary>
    internal async Task<EditorSave> SaveFromEditorAsync(Guid id, RgbaImage image, string? variant)
    {
        var tga = TgaImage.WriteBgra32(image);
        var hash = TextureFiles.Hash(tga);
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            EnsureReady();
            await AdoptOwnWritesAsync().ConfigureAwait(false);
            var runtime = Get(id);
            var s = runtime.Session;
            if (s.Conflict) throw new IOException(s.Status);
            if (variant is not null && !IsVariantFileName(s, variant + ".tga")) throw new IOException($"\"{variant}\" isn't a variant of this texture.");
            var file = variant is null ? s.WorkingFile : Path.Combine(s.Directory, variant + ".tga");
            TextureFiles.EnsureLocalPath(file);
            ResumeIfPaused(runtime);
            var showing = variant is null ? null : FindVariant(s, variant);
            // Over a file another of our tools wrote, the image of the last save is a change again.
            var overOther = variant is null ? s.ExternalBaseline : showing?.ExternalBaseline == true;
            // So it is over one something outside put in its place, which stops the commit, and while the texture has no file of its own yet.
            var notInFile = variant is null ? s.NeedsMod || s.PendingCopy is not null || !HoldsLastSave(s)
                : showing is not null && !Holds(s.VariantTargetFile(showing), showing.LastCommittedHash);
            var mustCommit = overOther || notInFile;
            DateTimeOffset? LastCommit() => variant is null ? s.LastSaved : FindVariant(s, variant)?.LastSaved;
            var before = LastCommit();
            // A save that doesn't go through puts this back, so the watcher never commits an image the editor may discard.
            var previous = File.Exists(file) ? TextureFiles.Read(file) : null;
            File.WriteAllBytes(file, tga);
            var saved = false;
            try
            {
                try
                {
                    if (variant is null)
                    {
                        runtime.RetryAt = 0;
                        await ApplySaveAsync(runtime, force: true, evenUnchanged: mustCommit).ConfigureAwait(false);
                    }
                    else
                    {
                        runtime.StateFor(variant).RetryAt = 0;
                        await ApplyVariantSaveAsync(runtime, variant, force: true, evenUnchanged: mustCommit).ConfigureAwait(false);
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    ReportSaveFailure(runtime, error, variant);
                    throw;
                }
                // The save paths return quietly when a save was superseded; the editor must not think it saved.
                var own = variant is null ? null : FindVariant(s, variant);
                if ((variant is null ? s.WorkingHash : own?.WorkingHash) != hash || mustCommit && LastCommit() == before)
                    throw new IOException("The texture wasn't saved. Try again.");
                saved = true;
                return own is null ? new EditorSave(s.TargetFile, s.ModRoot, s.ModDirectory, s.RelativePath, s.LastCommittedHash)
                    : new EditorSave(s.VariantTargetFile(own), s.ModRoot, s.ModDirectory, own.RelativePath, own.LastCommittedHash);
            }
            finally
            {
                // The refresh, or a check that had to wait, ends on the game thread; writing the TGA back or the caller keeping the layers would stall it.
                await FrameworkThread.LeaveFrameworkThread();
                if (!saved) PutBackEditorFile(runtime, file, previous, hash, variant);
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// After a failed editor save: the TGA gets back what it held, unless the commit landed and only the refresh
    /// failed, and the failure is forgotten, so the watcher doesn't try the image again once the editor lets go.
    /// Callers hold the queue gate.
    /// </summary>
    private void PutBackEditorFile(Runtime runtime, string file, byte[]? previous, string hash, string? variant)
    {
        var s = runtime.Session;
        var committed = variant is null ? s.WorkingHash : FindVariant(s, variant)?.WorkingHash;
        var putBack = false;
        if (committed != hash)
        {
            try
            {
                if (previous is null) File.Delete(file);
                else File.WriteAllBytes(file, previous);
                putBack = previous is not null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _log(error, "The Texture Editor's unsaved image couldn't be taken out of the working TGA.");
            }
        }
        if (variant is null)
        {
            runtime.ObservedGeneration = -1;
            runtime.ObservedLength = -1;
            runtime.ObservedWrite = 0;
            runtime.Succeeded();
            // After a Restore, a TGA back to the image it kept is still that image, not a save of it.
            if (s.RestoredWorkingWrite is not null && File.Exists(file) && TextureFiles.Hash(TextureFiles.Read(file)) == s.WorkingHash)
            {
                s.RestoredWorkingWrite = new FileInfo(file).LastWriteTimeUtc.Ticks;
                Persist();
            }
            // The working TGA holds what the game has again, so nothing is left to save; with Failures cleared the
            // re-read after the editor lets go wouldn't say so. A pause or conflict keeps its own message.
            if (putBack && !s.Paused && TextureFiles.Hash(previous!) == s.WorkingHash)
            {
                s.Status = "Watching for saves";
                Publish();
            }
        }
        else
        {
            var state = runtime.StateFor(variant);
            state.ObservedGeneration = -1;
            state.ObservedLength = -1;
            state.ObservedWrite = 0;
            VariantSucceeded(runtime, state);
        }
    }

    /// <summary>Opening the working image means editing continues, so a paused session resumes.</summary>
    public async Task OpenEditorAsync(Guid id)
    {
        EnsureUnclaimed(id);
        Launch(Get(id).Session.WorkingFile);
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            EnsureReady();
            ResumeIfPaused(Get(id));
        }
        finally { _gate.Release(); }
    }

    public void OpenFolder(Guid id)
    {
        var path = Get(id).Session.Directory;
        TextureFiles.EnsureLocalPath(path);
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
    }
    private void ValidateEditor()
    {
        if (!TryValidateEditorPath(_config.TextureEditorPath, out _))
            throw new IOException("Set the texture editor in Settings first.");
    }

    internal static bool TryValidateEditorPath(string path, out string error)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            error = "Choose the texture editor's full path.";
            return false;
        }

        if (!File.Exists(path))
        {
            error = "The selected texture editor file doesn't exist.";
            return false;
        }

        if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            error = "Choose a Windows .exe file for the texture editor.";
            return false;
        }

        error = string.Empty;
        return true;
    }
    private void Launch(string file)
    {
        ValidateEditor();
        TextureFiles.EnsureLocalPath(file);
        if (!File.Exists(file)) throw new IOException("The working TGA is missing. Discard this session and reopen the texture.");
        var start = new ProcessStartInfo(_config.TextureEditorPath) { UseShellExecute = false };
        start.ArgumentList.Add(file);
        Process.Start(start)?.Dispose();
    }

    public async Task SetPausedAsync(Guid id, bool paused)
    {
        var runtime = Get(id);
        // Stop an in-flight conversion before waiting for the queue.
        runtime.Enabled = false;
        runtime.Changed();
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try { ApplyPaused(Get(id), paused); }
        finally { _gate.Release(); }
    }

    // Callers hold the queue gate.
    private void ApplyPaused(Runtime runtime, bool paused)
    {
        var s = runtime.Session;
        if (!paused && s.Conflict) throw new IOException("Something else changed the texture. Your TGA is kept. Reopen the texture from the browser.");
        if (!paused && s.PixelHash.Length == 0) throw new IOException("This session didn't finish opening. Discard it and open the texture again.");
        TextureFiles.EnsureLocalPath(s.Directory);
        s.Paused = paused;
        runtime.Succeeded();
        s.Status = paused ? "Paused" : "Watching for saves";
        runtime.Enabled = !paused;
        if (!paused)
        {
            ArmWatcher(runtime);
            // The working image is read again, so a save that failed before the pause is tried again.
            runtime.Changed();
        }
        Persist();
    }

    private void ResumeIfPaused(Runtime runtime)
    {
        var s = runtime.Session;
        if (s.Paused && !s.Conflict && s.PixelHash.Length > 0) ApplyPaused(runtime, false);
    }

    public async Task RetryAsync(Guid id)
    {
        await SetPausedAsync(id, false).ConfigureAwait(false);
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            var s = Get(id).Session;
            if (!s.NeedsMod) s.Status = await RefreshOneAsync(s, null).ConfigureAwait(false);
            Persist();
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Takes a conflicted session back: the destination as it is now becomes the session's last save,
    /// and watching resumes with the working TGA as it is, so its next save goes over that file.
    /// </summary>
    public async Task ReconnectAsync(Guid id)
    {
        var runtime = Get(id);
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            EnsureReady();
            var s = runtime.Session;
            if (!s.Conflict) return;
            if (s.PixelHash.Length == 0) throw new IOException("This session didn't finish opening. Discard it and open the texture again.");
            var blocked = SharedTextures.EditBlock(s.GamePath, s.NeedsMod || s.ResolvedGamePath.Length > 0);
            if (blocked.Length > 0) throw new IOException(blocked);
            var rebase = await _backend.RebaseAsync(s, _life.Token).ConfigureAwait(false);
            s.LastCommittedHash = rebase.Hash;
            s.MappingFingerprint = rebase.MappingFingerprint;
            s.Width = rebase.Width;
            s.Height = rebase.Height;
            // Another program may have stored it in a format saves don't write; the next save writes it again anyway.
            if (TextureFiles.IsSessionFormat(rebase.Format, s)) s.SavedFormat = rebase.Format;
            foreach (var variant in s.Variants)
                if (rebase.VariantHashes.TryGetValue(variant.Name, out var hash))
                {
                    variant.ExternalBaseline |= hash != variant.LastCommittedHash;
                    variant.LastCommittedHash = hash;
                }
            runtime.Variants.Clear();
            s.ExternalBaseline = true;
            s.Conflict = false;
            s.OwnWriteRebaseOwed = false;
            ApplyPaused(runtime, false);
            // A save that the conflict stopped goes through now.
            runtime.Changed();
            runtime.VariantChanged();
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// After the save history changed or a save conflicted: a session whose file (or variant's file) the plugin's own features
    /// rewrote since its last save, as the history shows from its committed hash to the file's, takes that file as its last
    /// save, so its next save goes over it. The working TGA stays as it is, as after Reconnect. A session in conflict comes
    /// back once its mod still maps the file; one whose check for that had to wait is checked again once its retry time passed.
    /// Callers hold the queue gate.
    /// </summary>
    private async Task AdoptOwnWritesAsync()
    {
        if (_history is null) return;
        var pending = Interlocked.Exchange(ref _ownWritesPending, 0) == 1;
        if (!pending && !_sessions.Values.Any(RebaseDue)) return;
        // Without a history change only owed rebases are due, which need no history.
        IReadOnlyList<HistoryEntry> entries = pending ? _history.Entries : [];
        var changed = false;
        foreach (var runtime in _sessions.Values)
        {
            var s = runtime.Session;
            if (s.NeedsMod || s.PendingCopy is not null || s.PixelHash.Length == 0 || s.ModRoot.Length == 0 || s.RelativePath.Length == 0) continue;
            try
            {
                var adopted = false;
                if (OwnWrite(entries, s.TargetFile, s.ModDirectory, s.RelativePath, s.LastCommittedHash) is { } own)
                {
                    s.LastCommittedHash = own.Hash;
                    s.Width = own.Header.Width;
                    s.Height = own.Header.Height;
                    // A format saves don't write would stop the session list loading; the next save writes the file again anyway.
                    if (TextureFiles.IsSessionFormat(own.Header.Format, s)) s.SavedFormat = own.Header.Format;
                    s.ExternalBaseline = true;
                    adopted = changed = true;
                }
                foreach (var variant in s.Variants)
                {
                    if (variant.RelativePath.Length == 0 ||
                        OwnWrite(entries, s.VariantTargetFile(variant), s.ModDirectory, variant.RelativePath, variant.LastCommittedHash) is not { } ownVariant)
                        continue;
                    variant.LastCommittedHash = ownVariant.Hash;
                    variant.ExternalBaseline = true;
                    if (TextureFiles.IsSessionFormat(ownVariant.Header.Format, s)) variant.SavedFormat = ownVariant.Header.Format;
                    runtime.Variants.Remove(variant.Name);
                    adopted = changed = true;
                }
                if (s.Conflict && (adopted || RebaseDue(runtime)))
                {
                    // Any outcome can change the owed mark, which is kept with the session.
                    changed = true;
                    await EndOwnWriteConflictAsync(runtime).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_life.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                _log(error, "A texture session couldn't take the plugin's own change to its file; Reconnect takes it back.");
            }
        }
        if (!changed) return;
        try { Persist(); }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            _log(error, "Texture session data couldn't be saved after taking the plugin's own changes.");
            Publish();
        }
    }

    /// <summary>
    /// The file's hash and header when the history leads from <paramref name="committed"/> to what the file holds now through the
    /// plugin's own writes; null when it doesn't, the file already holds it, or it can't be read.
    /// </summary>
    private (string Hash, TextureHeader Header)? OwnWrite(IReadOnlyList<HistoryEntry> entries, string file, string modDirectory, string relativePath,
        string committed)
    {
        if (committed.Length == 0 || !TextureWriteChain.StartsFrom(entries, file, modDirectory, relativePath, committed)) return null;
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists) return null;
            byte[]? bytes = null;
            string hash;
            if (_checkedFiles.TryGetValue(file, out var known) && known.Length == info.Length && known.Write == info.LastWriteTimeUtc.Ticks)
                hash = known.Hash;
            else
            {
                bytes = TextureFiles.Read(file);
                hash = TextureFiles.Hash(bytes);
                // A file written moments ago could change again within the same write time, so it is read again next time.
                if (DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromSeconds(2))
                    _checkedFiles[file] = (info.Length, info.LastWriteTimeUtc.Ticks, hash);
                else
                    _checkedFiles.Remove(file);
            }
            if (string.Equals(hash, committed, StringComparison.OrdinalIgnoreCase) ||
                !TextureWriteChain.Reaches(entries, file, modDirectory, relativePath, committed, hash))
                return null;
            if (bytes is null)
            {
                bytes = TextureFiles.Read(file);
                // Changed since it was last read: looked at again on the next pass.
                if (!string.Equals(TextureFiles.Hash(bytes), hash, StringComparison.OrdinalIgnoreCase))
                {
                    _checkedFiles.Remove(file);
                    Volatile.Write(ref _ownWritesPending, 1);
                    return null;
                }
            }
            return (hash, TextureFiles.ReadOriginal(bytes).Header);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            _log(error, "A texture file couldn't be read to check the plugin's own change to it.");
            return null;
        }
    }

    /// <summary>Whether the session owes a rebase for its own-write conflict and its retry time passed.</summary>
    private static bool RebaseDue(Runtime runtime)
        => runtime.Session is { OwnWriteRebaseOwed: true, Conflict: true } && Environment.TickCount64 >= Interlocked.Read(ref runtime.RebaseRetryAt);

    /// <summary>
    /// Ends the conflict of a session that took an own write, as Reconnect would, once its mod still maps the file and every file
    /// holds what the session now has. A rebase that has to wait is owed, and tried again after <see cref="OwnWriteRebaseRetry"/>.
    /// True when the conflict ended.
    /// </summary>
    private async Task<bool> EndOwnWriteConflictAsync(Runtime runtime)
    {
        var s = runtime.Session;
        s.OwnWriteRebaseOwed = false;
        if (SharedTextures.EditBlock(s.GamePath, s.NeedsMod || s.ResolvedGamePath.Length > 0).Length > 0) return false;
        TextureRebase rebase;
        try { rebase = await _backend.RebaseAsync(s, _life.Token).ConfigureAwait(false); }
        catch (TextureWaitException)
        {
            s.OwnWriteRebaseOwed = true;
            Interlocked.Exchange(ref runtime.RebaseRetryAt, Environment.TickCount64 + (long)OwnWriteRebaseRetry.TotalMilliseconds);
            return false;
        }
        if (rebase.MappingFingerprint != s.MappingFingerprint ||
            !string.Equals(rebase.Hash, s.LastCommittedHash, StringComparison.OrdinalIgnoreCase) ||
            rebase.VariantHashes.Any(pair => FindVariant(s, pair.Key) is not { } variant ||
                !string.Equals(pair.Value, variant.LastCommittedHash, StringComparison.OrdinalIgnoreCase)))
            return false;
        s.Conflict = false;
        ApplyPaused(runtime, false);
        // A save that the conflict stopped goes through now.
        runtime.Changed();
        runtime.VariantChanged();
        return true;
    }

    /// <summary> How many earlier saves Restore offers besides the captured original. </summary>
    public const int KeptVersions = 4;

    /// <summary>
    /// Takes a commit's backup as the session's latest earlier version. Call it before LastSaved moves on,
    /// since the backup holds what that save wrote. The file before the session's first save is the
    /// captured original, which Restore always offers, so it isn't listed again.
    /// </summary>
    private static void RecordBackup(TextureEditSession s, string backup)
    {
        s.LastBackup = backup;
        var external = s.ExternalBaseline;
        s.ExternalBaseline = false;
        if (backup.Length == 0 || (s.LastSaved is null && !external))
            return;
        s.Versions = [new TextureVersion { Backup = backup, Saved = external ? null : s.LastSaved, Replaced = DateTimeOffset.UtcNow },
            ..s.Versions.Take(KeptVersions - 1)];
    }

    /// <summary>
    /// Adds a save to the history: to the session's row when the commit replaced the mod's file (and backed it up),
    /// and the material's entry when it made the copy. <paramref name="beforeHash"/> is the hash the commit expected.
    /// </summary>
    private void RecordSave(TextureEditSession s, TextureCommit commit, string beforeHash, bool replaced = false)
    {
        if (commit.Backup.Length > 0)
            AddHistory(history => history.Upsert(HistorySource.TextureSession, s.Id.ToString("N"), existing =>
                HistoryEntries.TextureSave(existing, s, commit, beforeHash, replaced, DateTimeOffset.UtcNow, BackupOf(s.ModDirectory, s.RelativePath))));
        RecordCopy(s, commit);
    }

    private void RecordCopy(TextureEditSession s, TextureCommit commit)
    {
        if (commit.CopyBackup.Length > 0)
            AddHistory(history =>
            {
                if (HistoryEntries.TextureCopy(s, commit, DateTimeOffset.UtcNow, BackupOf(s.ModDirectory, commit.CopyMaterialRelativePath)) is { } entry)
                    history.Add(entry);
            });
    }

    /// <summary>A history entry that can't be made is logged: the save it records already went through.</summary>
    private void AddHistory(Action<HistoryLog> add)
    {
        if (_history is null) return;
        try { add(_history); }
        catch (Exception error) { _log(error, "A texture save couldn't be added to the save history."); }
    }

    private Func<string, (string TargetId, string Name)> BackupOf(string modDirectory, string relativePath)
        => backup => (_backups.Describe(modDirectory, relativePath).Id, Path.GetFileName(backup));

    /// <summary> Restores the texture as it was before the last save (the captured original before any), then pauses. </summary>
    public Task RestoreAsync(Guid id) => RestoreAsync(id, s => s.LastBackup);

    /// <summary> Restores one of the session's <see cref="TextureEditSession.Versions"/>, or the captured original for null, then pauses. </summary>
    public Task RestoreVersionAsync(Guid id, TextureVersion? version) => RestoreAsync(id, _ => version?.Backup ?? "");

    /// <summary> Commits a managed backup of the destination, or the captured original when <paramref name="backup"/> gives none. </summary>
    private async Task RestoreAsync(Guid id, Func<TextureEditSession, string> backup)
    {
        EnsureUnclaimed(id);
        await SetPausedAsync(id, true).ConfigureAwait(false);
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            await AdoptOwnWritesAsync().ConfigureAwait(false);
            // Adopting may have ended the session's conflict, which resumes it; a restore leaves it paused.
            if (!Get(id).Session.Paused) ApplyPaused(Get(id), true);
            var s = Get(id).Session;
            if (s.NeedsMod || s.Conflict) throw new IOException("There is no safe file to restore to.");
            if (s.PendingCopy is not null) throw new IOException("Nothing was saved yet, so the original is still in place.");
            var target = _backups.Describe(s.ModDirectory, s.RelativePath);
            var chosen = backup(s);
            var source = string.IsNullOrEmpty(chosen) ? Path.Combine(s.Directory, "original.tex")
                : _backups.Resolve(target.Id, Path.GetFileName(chosen));
            // Earlier saves may have been resized or stored uncompressed, so the backup's size can differ.
            // A backup of the captured file is restored with its mip offsets normalized.
            var (original, h) = TextureFiles.ReadOriginal(TextureFiles.Read(source));
            if (!TextureFiles.IsSessionFormat(h.Format, s)) throw new IOException("The backup does not match this session.");
            _life.Token.ThrowIfCancellationRequested();
            var result = await _backend.CommitAsync(s, original, () => !_life.IsCancellationRequested, _life.Token).ConfigureAwait(false);
            s.LastCommittedHash = result.Hash;
            RecordBackup(s, result.Backup);
            s.LastSaved = DateTimeOffset.UtcNow;
            s.SavedFormat = h.Format;
            s.Width = h.Width;
            s.Height = h.Height;
            RaiseFileChanged(s.TargetFile);
            // Intentionally keep the artist's working image and pixel baseline unchanged; the mark makes that image a change again.
            s.RestoredWorkingWrite = new FileInfo(s.WorkingFile).LastWriteTimeUtc.Ticks;
            s.Status = (string.IsNullOrEmpty(chosen) ? "Original restored." : "Backup restored.") + " Session paused; working TGA kept.";
            Persist();
            var refresh = await RefreshOneAsync(s, s.OriginalOptionId).ConfigureAwait(false);
            if (refresh.Contains("attention", StringComparison.Ordinal)) s.Status += " " + refresh;
            Persist();
        }
        catch (TextureConflictException error)
        {
            Get(id).Session.Conflict = true;
            Get(id).Session.Status = error.Message;
            // As for a failed save: the file may hold an own write no history change announced.
            Volatile.Write(ref _ownWritesPending, 1);
            Persist();
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task DiscardAsync(Guid id)
    {
        EnsureUnclaimed(id);
        var runtime = Get(id);
        var wasEnabled = runtime.Enabled;
        runtime.Enabled = false;
        runtime.Changed();
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            runtime.Dispose();
            var s = runtime.Session;
            var expected = Path.GetFullPath(Path.Combine(s.CacheRoot, "texture-edits", id.ToString("N")));
            if (!string.Equals(expected, Path.GetFullPath(s.Directory), StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid working folder.");
            TextureFiles.ValidateCache(s.CacheRoot);
            TextureFiles.EnsureLocalPath(expected);
            if (Directory.Exists(expected))
            {
                foreach (var item in Directory.EnumerateFileSystemEntries(expected, "*", SearchOption.AllDirectories)) TextureFiles.EnsureLocalPath(item);
                Directory.Delete(expected, true);
            }
            _sessions.TryRemove(id, out _);
            Persist();
        }
        catch when (_sessions.ContainsKey(id))
        {
            // The session is still listed, so keep it working as before instead of ignoring saves.
            runtime.Enabled = wasEnabled;
            if (wasEnabled) ArmWatcher(runtime);
            runtime.Changed();
            throw;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Discards every session as <see cref="DiscardAsync"/> does, writing the catalog once.
    /// Returns the sessions that could not be removed, each as its texture and why.
    /// </summary>
    public async Task<IReadOnlyList<string>> DiscardAllAsync()
    {
        var runtimes = _sessions.Values.Select(runtime => (Runtime: runtime, WasEnabled: runtime.Enabled)).ToArray();
        // Stop in-flight conversions before waiting for the queue.
        foreach (var (runtime, _) in runtimes)
        {
            // The Texture Editor's session is kept, and keeps working.
            if (Volatile.Read(ref runtime.Claimed) == 1) continue;
            runtime.Enabled = false;
            runtime.Changed();
        }
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        var removed = false;
        var kept = new List<string>();
        try
        {
            foreach (var (runtime, wasEnabled) in runtimes)
            {
                var s = runtime.Session;
                if (!_sessions.ContainsKey(s.Id)) continue;
                if (Volatile.Read(ref runtime.Claimed) == 1)
                {
                    // Claimed after the pass above, which may have stopped it.
                    runtime.Enabled = wasEnabled;
                    runtime.Changed();
                    kept.Add($"{Path.GetFileName(s.GamePath)}: {ClaimedMessage}");
                    continue;
                }
                runtime.Dispose();
                try
                {
                    DeleteOwnedWorkingDirectory(s);
                    removed |= _sessions.TryRemove(s.Id, out _);
                }
                catch (Exception error)
                {
                    // The session is still listed, so keep it working as before instead of ignoring saves.
                    runtime.Enabled = wasEnabled;
                    if (wasEnabled) ArmWatcher(runtime);
                    runtime.Changed();
                    kept.Add($"{Path.GetFileName(s.GamePath)}: {error.Message}");
                    _log(error, "Could not discard a texture session; it was retained.");
                }
            }
            if (removed) Persist();
        }
        finally { _gate.Release(); }
        return kept;
    }

    private static bool IsStaleSession(TextureEditSession session, DateTime cutoff)
    {
        try
        {
            if (!Directory.Exists(session.Directory) || session.WorkingHash.Length == 0 || !File.Exists(session.WorkingFile))
                return false;

            // The working directory is also the editor handoff directory. Only
            // remove files that this service creates; an artist may keep a PSD,
            // layered source, or editor backup beside the working TGA.
            var generated = new HashSet<string>(new[]
            {
                "original.tex", "pixels.tex", "snapshot.tga", "converted.tex", "session.json",
                Path.GetFileName(session.WorkingFile), "texture.tga",
                Path.Combine(VariantWorkFolder, "snapshot.tga"), Path.Combine(VariantWorkFolder, "pixels.tex"),
                Path.Combine(VariantWorkFolder, "converted.tex"),
                // A save removes these once it is encoded; one that stopped halfway can leave them.
                Path.Combine(CompressionWorkFolder, "saved.tex"), Path.Combine(CompressionWorkFolder, "original.tex"),
                Path.Combine(CompressionWorkFolder, "compressed.tex"), Path.Combine(CompressionWorkFolder, "check.tex"),
                Path.Combine(CompressionWorkFolder, "captured.tex"),
                // A drop removes these once it is converted; one that stopped halfway can leave them.
                Path.Combine(DropWorkFolder, "dropped.dds"), Path.Combine(DropWorkFolder, "dropped.tex"),
                Path.Combine(DropWorkFolder, "dropped.tga"), Path.Combine(DropWorkFolder, "restored.tex"),
            }.Concat(session.Variants.Select(v => v.Name + ".tga"))
                .Select(name => Path.GetFullPath(Path.Combine(session.Directory, name))), StringComparer.OrdinalIgnoreCase);
            // The Texture Editor's reads, each under a name of its own.
            var overlays = Path.GetFullPath(Path.Combine(session.Directory, DropWorkFolder, OverlayScratch));
            if (Directory.EnumerateFiles(session.Directory, "*", SearchOption.AllDirectories)
                    .Any(path => !generated.Contains(Path.GetFullPath(path)) &&
                        !Path.GetFullPath(path).StartsWith(overlays, StringComparison.OrdinalIgnoreCase) &&
                        !path.EndsWith(TextureModBackend.ConvertingExtension, StringComparison.OrdinalIgnoreCase)))
                return false;

            if (LastActivity(session) is not { } latest || latest >= cutoff) return false;
            foreach (var variant in session.Variants)
            {
                var file = session.VariantWorkingFile(variant);
                if (File.Exists(file) && TextureFiles.Hash(TextureFiles.Read(file)) != variant.WorkingHash) return false;
            }
            return TextureFiles.Hash(TextureFiles.Read(session.WorkingFile)) == session.WorkingHash;
        }
        catch { return false; }
    }

    /// <summary>
    /// When the session's files last changed: its images, variants, conversions and anything an editor
    /// keeps there. Its session.json doesn't count, since saving any session rewrites all of them.
    /// Null when the folder is gone or can't be read.
    /// </summary>
    private static DateTime? LastActivity(TextureEditSession session)
    {
        try
        {
            if (!Directory.Exists(session.Directory))
                return null;
            DateTime? latest = null;
            foreach (var path in Directory.EnumerateFiles(session.Directory, "*", SearchOption.AllDirectories))
            {
                TextureFiles.EnsureLocalPath(path);
                if (Path.GetFileName(path).StartsWith("session.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                var modified = File.GetLastWriteTimeUtc(path);
                latest = latest > modified ? latest : modified;
            }
            return latest ?? Directory.GetLastWriteTimeUtc(session.Directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool DeleteOwnedWorkingDirectory(TextureEditSession session)
    {
        var expected = Path.GetFullPath(Path.Combine(session.CacheRoot, "texture-edits", session.Id.ToString("N")));
        if (!string.Equals(expected, Path.GetFullPath(session.Directory), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Invalid working folder.");
        TextureFiles.ValidateCache(session.CacheRoot);
        TextureFiles.EnsureLocalPath(expected);
        if (!Directory.Exists(expected)) return true;
        foreach (var item in Directory.EnumerateFileSystemEntries(expected, "*", SearchOption.AllDirectories))
            TextureFiles.EnsureLocalPath(item);
        Directory.Delete(expected, true);
        return true;
    }

    private void ArmWatcher(Runtime runtime)
    {
        if (!_watch) return;
        runtime.Watcher?.Dispose();
        runtime.Watcher = null;
        try
        {
            var watcher = new FileSystemWatcher(runtime.Session.Directory)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            void Changed(string? name)
            {
                // The Texture Editor's own save would otherwise supersede itself.
                if (Volatile.Read(ref runtime.Claimed) == 1) return;
                if (string.Equals(name, Path.GetFileName(runtime.Session.WorkingFile), StringComparison.OrdinalIgnoreCase)) runtime.Changed();
                else if (IsVariantFileName(runtime.Session, name)) runtime.VariantChanged();
            }
            watcher.Changed += (_, e) => Changed(e.Name);
            watcher.Created += (_, e) => Changed(e.Name);
            watcher.Deleted += (_, e) => Changed(e.Name);
            watcher.Renamed += (_, e) => { Changed(e.Name); Changed(e.OldName); };
            watcher.Error += (_, _) => { runtime.Changed(); runtime.VariantChanged(); };
            watcher.EnableRaisingEvents = true;
            runtime.Watcher = watcher;
        }
        // A missing working folder is an ArgumentException.
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
            _log(error, "Texture notifications unavailable; periodic reconciliation remains active.");
        }
    }

    private async Task WatchLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        var nextCacheCleanup = DateTime.UtcNow + _cacheCleanupInterval;
        try
        {
            while (await timer.WaitForNextTickAsync(_life.Token).ConfigureAwait(false))
            {
                await ProcessPendingAsync().ConfigureAwait(false);
                if (!_config.AutomaticCacheCleanup || DateTime.UtcNow < nextCacheCleanup) continue;
                nextCacheCleanup = DateTime.UtcNow + _cacheCleanupInterval;
                try { await CleanupStaleSessionsAsync().ConfigureAwait(false); }
                catch (OperationCanceledException) when (_life.IsCancellationRequested) { throw; }
                catch (Exception error) { _log(error, "Texture cache cleanup failed; existing sessions were retained."); }
                // Off the loop, so a large cleanup doesn't hold up texture saves.
                _ = Task.Run(RunAdditionalCacheCleanup);
            }
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        finally { foreach (var r in _sessions.Values) r.Dispose(); }
    }

    internal async Task ProcessPendingAsync(bool force = false)
    {
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            await AdoptOwnWritesAsync().ConfigureAwait(false);
            foreach (var runtime in _sessions.Values)
            {
                if (!runtime.Enabled || Volatile.Read(ref runtime.Claimed) == 1) continue;
                var now = Environment.TickCount64;
                if (!force && (now - Interlocked.Read(ref runtime.ChangedAt) < 750 || now - runtime.LastScan < 2000)) continue;
                runtime.LastScan = now;
                if (force) runtime.RetryAt = 0;
                try { await ApplySaveAsync(runtime, force).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!_life.IsCancellationRequested) { /* superseded by save or pause */ }
                catch (Exception error) when (error is not OperationCanceledException) { ReportSaveFailure(runtime, error); }
                if (runtime.Enabled) await ApplyVariantSavesAsync(runtime, force).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Records a failed save. A conflict pauses the whole session. A failed save of a watched TGA is tried
    /// again after a growing delay, and one that only has to wait, for Penumbra or for the character to
    /// show the file again, says so. A save from outside, named by <paramref name="external"/> (a Painter
    /// texture or a dropped image), isn't tried again; it is sent anew. Callers hold the queue gate.
    /// </summary>
    private void ReportSaveFailure(Runtime runtime, Exception error, string? variantName = null, string? external = null)
    {
        var s = runtime.Session;
        var fromOutside = external is not null;
        var waiting = error is TextureWaitException && !fromOutside;
        var subject = variantName is not null ? $"Variant \"{variantName}\"" : external ?? "Save";
        var message = $"{subject} {(waiting ? "waiting" : "not applied")}: {error.Message}";
        var changed = s.Status != message;
        s.Status = message;
        if (variantName is not null)
        {
            var state = runtime.StateFor(variantName);
            state.Failures = Math.Min(state.Failures + 1, 5);
            state.RetryAt = Environment.TickCount64 + Math.Min(30000, 1000 * (1 << state.Failures));
            state.Waiting = waiting;
            if (FindVariant(s, variantName) is { } variant) variant.Status = (waiting ? "Waiting: " : "Save not applied: ") + error.Message;
        }
        else if (!fromOutside)
        {
            runtime.Failures = Math.Min(runtime.Failures + 1, 5);
            runtime.RetryAt = Environment.TickCount64 + Math.Min(30000, 1000 * (1 << runtime.Failures));
            runtime.Waiting = waiting;
        }
        // Only the working image's own outcome ends a wait for it.
        if (variantName is null && !fromOutside)
            s.Waiting = waiting;
        else if (waiting)
            s.Waiting = true;
        if (error is TextureConflictException)
        {
            changed |= !s.Conflict;
            s.Conflict = true;
            s.Paused = true;
            s.Waiting = false;
            runtime.Enabled = false;
            // The file may hold one of the plugin's own writes that no history change announced, such as Restore originals.
            Volatile.Write(ref _ownWritesPending, 1);
        }
        // Penumbra running without listing the mod can last, as when its mod folder moved and the old
        // one was kept. After a while of that, the session pauses instead of trying again forever.
        var unlisted = waiting && error is TextureWaitException { ModUnlisted: true };
        if (unlisted && runtime.UnlistedSince == 0)
            runtime.UnlistedSince = Environment.TickCount64;
        else if (!unlisted && variantName is null && !fromOutside)
            runtime.UnlistedSince = 0;
        var pause = unlisted && Environment.TickCount64 - runtime.UnlistedSince >= UnlistedModPause.TotalMilliseconds;
        if (pause)
        {
            changed = true;
            s.Status = "Paused: Penumbra doesn't list the texture's mod. Resume once it does, or open the texture again.";
            s.Paused = true;
            s.Waiting = false;
            runtime.Enabled = false;
        }
        // A save that keeps waiting only needs the session list to show it.
        if (!changed)
        {
            Publish();
            return;
        }
        _log(error, pause ? "A texture session paused: Penumbra hasn't listed its mod for a while."
            : waiting ? "A texture save is waiting and will be tried again." : "Texture save failed; the previous destination remains available.");
        try { Persist(); }
        catch (Exception storageError)
        {
            runtime.Enabled = false;
            s.Paused = true;
            s.Status += " Couldn't save session data: " + storageError.Message;
            Publish();
        }
    }

    private static TextureVariant? FindVariant(TextureEditSession session, string name)
        => session.Variants.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Forgets a variant's failed save; the session stops waiting unless its working image still is.</summary>
    private static void VariantSucceeded(Runtime runtime, VariantState state)
    {
        state.FailedHash = "";
        state.Failures = 0;
        state.RetryAt = 0;
        state.Waiting = false;
        if (runtime.Failures == 0)
        {
            runtime.Session.Waiting = false;
            runtime.UnlistedSince = 0;
        }
    }

    private async Task ApplyVariantSavesAsync(Runtime runtime, bool force)
    {
        string[] files;
        try
        {
            files = Directory.EnumerateFiles(runtime.Session.Directory, "*.tga", SearchOption.TopDirectoryOnly)
                .Where(path => IsVariantFileName(runtime.Session, Path.GetFileName(path)))
                .ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
        foreach (var file in files)
        {
            if (!runtime.Enabled) return;
            var name = Path.GetFileNameWithoutExtension(file);
            try { await ApplyVariantSaveAsync(runtime, name, force).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!_life.IsCancellationRequested) { /* superseded by save or pause */ }
            catch (Exception error) when (error is not OperationCanceledException) { ReportSaveFailure(runtime, error, name); }
        }
    }

    /// <summary>
    /// Mirrors <see cref="ApplySaveAsync"/> for one variant TGA: the first changed save creates
    /// the variant's TEX and Penumbra option, later saves replace that TEX.
    /// </summary>
    private async Task ApplyVariantSaveAsync(Runtime runtime, string name, bool force, bool evenUnchanged = false)
    {
        var s = runtime.Session;
        var file = Path.Combine(s.Directory, name + ".tga");
        var state = runtime.StateFor(name);
        var existing = FindVariant(s, name);
        var generation = Interlocked.Read(ref runtime.VariantGeneration);
        var info = new FileInfo(file);
        if (!info.Exists) return;
        if (force) state.RetryAt = 0;
        var unchanged = generation == state.ObservedGeneration && info.Length == state.ObservedLength &&
            info.LastWriteTimeUtc.Ticks == state.ObservedWrite;
        // A file with the same size and write time isn't read again: a save the watcher missed still
        // changes them. After a failed save it's read again once it may be tried again.
        if (!force && unchanged && (state.Failures == 0 || Environment.TickCount64 < state.RetryAt)) return;
        // A waiting save is checked first: its file is only read and converted again once it can go through.
        if (unchanged && state.Waiting) await _backend.CheckAsync(s, _life.Token).ConfigureAwait(false);
        var tga = TextureFiles.Read(file);
        state.ObservedLength = info.Length;
        state.ObservedWrite = info.LastWriteTimeUtc.Ticks;
        state.ObservedGeneration = generation;
        var hash = TextureFiles.Hash(tga);
        if (hash == existing?.WorkingHash && !evenUnchanged)
        {
            VariantSucceeded(runtime, state);
            return;
        }
        EnsureWritable(s);
        if (hash != state.FailedHash)
        {
            state.FailedHash = hash;
            state.Failures = 0;
            state.RetryAt = 0;
        }
        if (Environment.TickCount64 < state.RetryAt) return;
        if (!PathRules.IsSafeVariantName(name))
            throw new IOException($"\"{name}\" cannot be used as a Penumbra option name. Rename the TGA.");
        if (string.Equals(name, TextureModBackend.OriginalTextureOptionName, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"\"{name}\" is reserved for the edited texture. Rename the TGA.");
        var (width, height) = TextureFiles.ValidateTga(tga);
        TextureFiles.ValidateSaveSize(width, height);
        await Task.Delay(SaveSettle, _life.Token).ConfigureAwait(false);
        bool Current() => runtime.Enabled && !_life.IsCancellationRequested &&
            generation == Interlocked.Read(ref runtime.VariantGeneration) && TextureFiles.Hash(TextureFiles.Read(file)) == hash;
        if (!Current()) return;
        s.Status = $"Converting variant \"{name}\"";
        Publish();
        var work = Path.Combine(s.Directory, VariantWorkFolder);
        TextureFiles.EnsureLocalPath(work);
        Directory.CreateDirectory(work);
        var snapshot = Path.Combine(work, "snapshot.tga");
        var pixels = Path.Combine(work, "pixels.tex");
        File.WriteAllBytes(snapshot, tga);
        await _backend.ConvertAsync(snapshot, pixels, TextureType.RgbaTex, false).ConfigureAwait(false);
        _life.Token.ThrowIfCancellationRequested();
        var rawPixels = TextureFiles.Read(pixels);
        var pixelHeader = TextureFiles.ReadTex(rawPixels);
        if (pixelHeader.Width != width || pixelHeader.Height != height) throw new IOException("Decoded dimensions do not match the variant image.");
        var pixelHash = TextureFiles.PixelHash(rawPixels);
        if (existing is not null && pixelHash == existing.PixelHash && !evenUnchanged)
        {
            if (!Current()) return;
            existing.WorkingHash = hash;
            VariantSucceeded(runtime, state);
            s.Status = $"Watching; variant \"{name}\" pixels are unchanged";
            Persist();
            return;
        }
        // Nothing is encoded for a save that can't go through now.
        await _backend.CheckAsync(s, _life.Token).ConfigureAwait(false);
        var (converted, format, kept) = await EncodeSaveAsync(s, snapshot, width, height).ConfigureAwait(false);
        if (!Current()) return;
        if (s.NeedsMod) await CreateModFromOriginalAsync(s, Current).ConfigureAwait(false);

        var variant = existing ?? new TextureVariant { Name = name };
        var variantBefore = variant.LastCommittedHash;
        var result = await _backend.CommitVariantAsync(s, variant, converted, Current, _life.Token).ConfigureAwait(false);
        // Only an overwrite of the variant's own file has a backup to undo to.
        if (result.Backup.Length > 0)
            AddHistory(history => history.Add(HistoryEntries.TextureVariantSave(s, result, name, variantBefore, DateTimeOffset.UtcNow,
                BackupOf(s.ModDirectory, result.RelativePath))));
        if (existing is null) s.Variants.Add(variant);
        variant.RelativePath = result.RelativePath;
        variant.OptionId = result.OptionId;
        variant.LastCommittedHash = result.Hash;
        variant.ExternalBaseline = false;
        variant.PixelHash = pixelHash;
        variant.WorkingHash = hash;
        variant.SavedFormat = format;
        variant.LastSaved = DateTimeOffset.UtcNow;
        variant.Status = "Saved";
        VariantSucceeded(runtime, state);
        s.VariantGroupId = result.GroupId;
        s.OriginalOptionId = result.OriginalOptionId;
        s.MappingFingerprint = result.MappingFingerprint;
        s.Status = $"Variant \"{name}\" saved";
        RaiseFileChanged(s.VariantTargetFile(variant));
        if (!PersistCommit(runtime)) return;
        _life.Token.ThrowIfCancellationRequested();
        var refresh = await RefreshOneAsync(s, variant.OptionId).ConfigureAwait(false);
        variant.Status = refresh + Uncompressed(kept);
        s.Status = $"Variant \"{name}\": {refresh}" + Uncompressed(kept);
        Persist();
    }

    /// <summary>
    /// A vanilla session has no mod until its first save. A variant needs one to live in, so the
    /// captured texture is published unchanged first; the group's Original option then shows it.
    /// </summary>
    private async Task CreateModFromOriginalAsync(TextureEditSession s, Func<bool> current)
    {
        var (original, header) = TextureFiles.ReadOriginal(TextureFiles.Read(Path.Combine(s.Directory, "original.tex")));
        var before = s.LastCommittedHash;
        var result = await _backend.CommitAsync(s, original, current, _life.Token).ConfigureAwait(false);
        s.LastCommittedHash = result.Hash;
        RecordBackup(s, result.Backup);
        RecordSave(s, result, before);
        s.SavedFormat = header.Format;
        s.Width = header.Width;
        s.Height = header.Height;
        Persist();
        // Registers the mod with Penumbra, which the variant commit's destination check requires.
        s.Status = await RefreshOneAsync(s, null).ConfigureAwait(false);
        Persist();
    }

    /// <summary>
    /// A session opened before shared game textures such as white.tex were refused never writes one;
    /// its save conflicts instead. A vanilla session's mod replaces the game path, so it stays vanilla after its first save.
    /// </summary>
    private static void EnsureWritable(TextureEditSession s)
    {
        var blocked = SharedTextures.EditBlock(s.GamePath, s.NeedsMod || s.ResolvedGamePath.Length > 0);
        if (blocked.Length > 0) throw new TextureConflictException(blocked);
    }

    /// <summary>Saves commit identity before any refresh that may fail; false when session storage failed and the session paused.</summary>
    private bool PersistCommit(Runtime runtime)
    {
        try
        {
            Persist();
            return true;
        }
        catch (Exception error)
        {
            runtime.Enabled = false;
            runtime.Session.Paused = true;
            runtime.Session.Status = "Texture saved, but session data couldn't be saved. Paused: " + error.Message;
            _log(error, runtime.Session.Status);
            Publish();
            return false;
        }
    }

    /// <param name="evenUnchanged">Commits the image also when it is the one the session saved last.</param>
    private async Task ApplySaveAsync(Runtime runtime, bool force, bool evenUnchanged = false)
    {
        var s = runtime.Session;
        var generation = Interlocked.Read(ref runtime.Generation);
        var info = new FileInfo(s.WorkingFile);
        var unchanged = info.Exists && generation == runtime.ObservedGeneration &&
            info.Length == runtime.ObservedLength && info.LastWriteTimeUtc.Ticks == runtime.ObservedWrite;
        // A file with the same size and write time isn't read again: a save the watcher missed still
        // changes them. After a failed save it's read again once it may be tried again.
        if (!force && unchanged && (runtime.Failures == 0 || Environment.TickCount64 < runtime.RetryAt)) return;
        // A waiting save is checked first: its file is only read and converted again once it can go through.
        if (unchanged && runtime.Waiting) await _backend.CheckAsync(s, _life.Token).ConfigureAwait(false);
        var tga = TextureFiles.Read(s.WorkingFile);
        runtime.ObservedLength = info.Length;
        runtime.ObservedWrite = info.LastWriteTimeUtc.Ticks;
        runtime.ObservedGeneration = generation;
        var hash = TextureFiles.Hash(tga);
        // After a Restore the game has an earlier file: the working TGA saved again is a change, even unedited.
        var resaved = s.RestoredWorkingWrite is { } restored && info.LastWriteTimeUtc.Ticks != restored;
        if (hash == s.WorkingHash && !resaved && !evenUnchanged)
        {
            // Back to what the game has: nothing is left to save.
            if (runtime.Failures > 0)
            {
                runtime.Succeeded();
                s.Status = "Watching for saves";
                Publish();
            }
            return;
        }
        EnsureWritable(s);
        if (hash != runtime.FailedHash)
        {
            runtime.FailedHash = hash;
            runtime.Failures = 0;
            runtime.RetryAt = 0;
        }
        if (Environment.TickCount64 < runtime.RetryAt) return;
        var (width, height) = TextureFiles.ValidateTga(tga);
        TextureFiles.ValidateSaveSize(width, height);
        await Task.Delay(SaveSettle, _life.Token).ConfigureAwait(false);
        bool Current() => runtime.Enabled && !_life.IsCancellationRequested && generation == Interlocked.Read(ref runtime.Generation) &&
            TextureFiles.Hash(TextureFiles.Read(s.WorkingFile)) == hash;
        if (!Current()) return;
        s.Status = "Converting saved texture";
        Publish();
        var snapshot = Path.Combine(s.Directory, "snapshot.tga");
        var pixels = Path.Combine(s.Directory, "pixels.tex");
        TextureFiles.EnsureLocalPath(snapshot);
        File.WriteAllBytes(snapshot, tga);
        await _backend.ConvertAsync(snapshot, pixels, TextureType.RgbaTex, false).ConfigureAwait(false);
        _life.Token.ThrowIfCancellationRequested();
        var rawPixels = TextureFiles.Read(pixels);
        var pixelHeader = TextureFiles.ReadTex(rawPixels);
        if (pixelHeader.Width != width || pixelHeader.Height != height) throw new IOException("Decoded dimensions do not match the working image.");
        var pixelHash = TextureFiles.PixelHash(rawPixels);
        if (pixelHash == s.PixelHash && s.RestoredWorkingWrite is null && !evenUnchanged)
        {
            if (!Current()) return;
            s.WorkingHash = hash;
            runtime.Succeeded();
            s.Status = "Watching; saved pixels are unchanged";
            Persist();
            return;
        }
        // Nothing is encoded for a save that can't go through now.
        await _backend.CheckAsync(s, _life.Token).ConfigureAwait(false);
        var (converted, format, kept) = await EncodeSaveAsync(s, snapshot, width, height).ConfigureAwait(false);
        if (!Current()) return;
        var before = s.LastCommittedHash;
        var result = await _backend.CommitAsync(s, converted, Current, _life.Token).ConfigureAwait(false);
        s.LastCommittedHash = result.Hash;
        RecordBackup(s, result.Backup);
        RecordSave(s, result, before);
        s.PixelHash = pixelHash;
        s.RestoredWorkingWrite = null;
        s.WorkingHash = hash;
        s.SavedFormat = format;
        s.MipMaps = SavesMips(s, width, height);
        s.Width = width;
        s.Height = height;
        s.LastSaved = DateTimeOffset.UtcNow;
        s.Status = result.Message;
        runtime.Succeeded();
        RaiseFileChanged(s.TargetFile);
        if (!PersistCommit(runtime)) return;
        _life.Token.ThrowIfCancellationRequested();
        // With variants, the edited texture shows only while the group's Original option is selected.
        s.Status = await RefreshOneAsync(s, s.OriginalOptionId).ConfigureAwait(false) + Uncompressed(kept);
        Persist();
    }

    /// <summary> Whether a save has mipmaps: as the texture had, and once it grows, as a small one may have had no use for them. </summary>
    private static bool SavesMips(TextureEditSession s, int width, int height) => s.MipMaps || width > s.Width || height > s.Height;

    /// <summary>
    /// Encodes a saved image. A texture captured block-compressed gets its format again when the
    /// compression check Optimize textures uses (<see cref="VerifiedEncode"/>) finds the encode keeps
    /// how it looks; otherwise it is saved uncompressed. Saves are a multiple of 4 on each side
    /// (<see cref="TextureFiles.SizeProblem"/>), so they are whole 4 × 4 blocks.
    /// Returns the TEX, its format, and why a compressed texture stayed uncompressed (empty otherwise).
    /// </summary>
    private async Task<(byte[] Tex, uint Format, string Kept)> EncodeSaveAsync(TextureEditSession s, string image, int width, int height)
    {
        var work = Path.Combine(s.Directory, CompressionWorkFolder);
        var mips = SavesMips(s, width, height);
        TextureFiles.EnsureLocalPath(work);
        Directory.CreateDirectory(work);
        try
        {
            var savedPath = Path.Combine(work, "saved.tex");
            await _backend.ConvertAsync(image, savedPath, TextureType.RgbaTex, mips).ConfigureAwait(false);
            _life.Token.ThrowIfCancellationRequested();
            var plain = TextureFiles.Read(savedPath);
            TextureFiles.ValidateOutput(plain, TextureFiles.Uncompressed, width, height, mips);
            var uses = AutoCompression.UsesFor(s.GamePath, s.RelativePath);
            if (mips && MipChain.HasOwnFilter(uses))
                plain = TextureFiles.BgraTexWithMips(TextureCost.TopLevelBgra(plain).Pixels, width, height, uses);
            if (!TextureFiles.IsBlockCompressed(s.Format))
                return (plain, TextureFiles.Uncompressed, string.Empty);
            var info = TextureCost.Read(plain) ?? throw new InvalidDataException("Penumbra wrote a texture this plugin can't read.");
            var result = await VerifiedEncode.RunAsync(new VerifiedEncodeRequest(plain, info, uses, s.Format, null, AllowSingleColor: false),
                (input, output, type, mipMaps) => _backend.ConvertAsync(input, output, type, mipMaps), work, _life.Token).ConfigureAwait(false);
            return result.Outcome == VerifiedEncodeOutcome.Encoded
                ? (await KeepOriginalBlocksAsync(s, result.Encoded!, plain, work).ConfigureAwait(false), s.Format, string.Empty)
                : (plain, TextureFiles.Uncompressed, result.Check?.Problem ?? "it can't be compressed");
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* cache cleanup skips a session that keeps it */ }
        }
    }

    /// <summary>
    /// Puts the captured texture's own blocks back wherever the saved image still shows them, so a small edit doesn't compress the rest of the
    /// texture again. The captured file is decoded as the working image was, so an untouched pixel is the same in both: by Penumbra for the
    /// TGA, by <see cref="TextureProjectStore.Decode"/> for the Texture Editor.
    /// </summary>
    private async Task<byte[]> KeepOriginalBlocksAsync(TextureEditSession s, byte[] encoded, byte[] plain, string work)
    {
        try
        {
            var path = Path.Combine(s.Directory, "original.tex");
            if (!File.Exists(path)) return encoded;
            var original = TextureFiles.Read(path);
            var from = TextureFiles.ReadOriginal(original).Header;
            var to = TextureFiles.ReadTex(encoded);
            if (from.Format != to.Format || from.Width != to.Width || from.Height != to.Height) return encoded;
            var decodedPath = Path.Combine(work, "captured.tex");
            await _backend.ConvertAsync(path, decodedPath, TextureType.RgbaTex, false).ConfigureAwait(false);
            _life.Token.ThrowIfCancellationRequested();
            var before = MemoryMarshal.Cast<byte, uint>(TextureCost.TopLevelBgra(TextureFiles.Read(decodedPath)).Pixels.AsSpan());
            var after = MemoryMarshal.Cast<byte, uint>(TextureCost.TopLevelBgra(plain).Pixels.AsSpan());
            if (before.Length != after.Length) return encoded;
            // The two round BC1 and BC3 colours differently, by one step; the other formats decode the same.
            var opened = from.Format is TextureCost.Bc1 or TextureCost.Bc3
                ? MemoryMarshal.Cast<byte, uint>(TextureDecoder.Decode(original, int.MaxValue).Bgra.AsSpan()) : before;
            var changed = new bool[after.Length];
            for (var i = 0; i < changed.Length; i++) changed[i] = after[i] != before[i] && after[i] != opened[i];
            return TextureFiles.KeepUnchanged(original, encoded, changed);
        }
        catch (Exception error) when (error is not (OperationCanceledException or TextureWaitException))
        {
            // Whatever goes wrong here (Penumbra's converter throws plain exceptions), the encoded texture is good to save.
            _log(error, "Could not keep the original's blocks, so the whole texture was compressed again.");
            return encoded;
        }
    }

    /// <summary>The status note for a save the compression check kept uncompressed.</summary>
    private static string Uncompressed(string kept) => kept.Length == 0 ? string.Empty : $" (saved uncompressed: {kept})";

    private Task<string> RefreshOneAsync(TextureEditSession session, Guid? showOption)
        => _backend.RefreshAsync([new TextureRefresh(session, showOption)], _life.Token);

    /// <summary>
    /// Applies textures exported by Substance Painter as one batch: each goes through its session's
    /// usual convert, backup and commit, then every affected mod reloads once and actors redraw once.
    /// </summary>
    internal async Task<IReadOnlyList<ExternalTextureResult>> ApplyExternalAsync(IReadOnlyList<ExternalTextureSave> saves, CancellationToken token)
    {
        var results = new List<ExternalTextureResult>();
        var refresh = new List<TextureEditSession>();
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            EnsureReady();
            // Before the unchanged check, so an unchanged export doesn't go over a compression or fix the plugin made since.
            await AdoptOwnWritesAsync().ConfigureAwait(false);
            foreach (var save in saves)
            {
                token.ThrowIfCancellationRequested();
                if (!_sessions.TryGetValue(save.SessionId, out var runtime))
                {
                    results.Add(new ExternalTextureResult(save.SessionId, ExternalTextureOutcome.Failed, "The texture session no longer exists."));
                    continue;
                }
                var s = runtime.Session;
                if (Volatile.Read(ref runtime.Claimed) == 1)
                {
                    results.Add(new ExternalTextureResult(save.SessionId, ExternalTextureOutcome.Failed, ClaimedMessage));
                    continue;
                }
                // Its status already says why, and the session card can reconnect it.
                if (s.Conflict)
                {
                    results.Add(new ExternalTextureResult(save.SessionId, ExternalTextureOutcome.Failed, s.Status));
                    continue;
                }
                try
                {
                    ResumeIfPaused(runtime);
                    var outcome = save.Tga is null
                        ? await RestoreOriginalAsync(runtime).ConfigureAwait(false)
                        : await ApplyExternalSaveAsync(runtime, save.Tga, save.DroppedFile).ConfigureAwait(false);
                    results.Add(new ExternalTextureResult(save.SessionId, outcome, s.Status));
                    if (outcome is ExternalTextureOutcome.Applied or ExternalTextureOutcome.Restored)
                        refresh.Add(s);
                }
                catch (Exception error) when (error is not OperationCanceledException || !_life.IsCancellationRequested)
                {
                    if (error is not OperationCanceledException)
                        ReportSaveFailure(runtime, error, external: save.DroppedFile is null ? "Substance Painter texture" : "Dropped image");
                    results.Add(new ExternalTextureResult(save.SessionId, ExternalTextureOutcome.Failed,
                        error is OperationCanceledException ? "The save was interrupted." : error.Message));
                }
            }
            if (refresh.Count > 0)
            {
                var status = await _backend.RefreshAsync(refresh.Select(s => new TextureRefresh(s, s.OriginalOptionId)).ToList(), _life.Token).ConfigureAwait(false);
                // A session paused to keep its working TGA goes on saying so, with any refresh warning.
                foreach (var s in refresh)
                    s.Status = !s.Paused ? status
                        : status.Contains("attention", StringComparison.Ordinal) ? s.Status + ". " + status : s.Status;
                Persist();
            }
        }
        finally { _gate.Release(); }
        return results;
    }

    /// <summary>
    /// Applies a Painter export, or an image dropped over the texture when <paramref name="dropped"/>
    /// names its file; a drop is recorded so <see cref="UndoReplaceAsync"/> can put back what it replaced.
    /// Callers hold the queue gate.
    /// </summary>
    private async Task<ExternalTextureOutcome> ApplyExternalSaveAsync(Runtime runtime, byte[] tga, string? dropped = null)
    {
        var s = runtime.Session;
        EnsureWritable(s);
        var (width, height) = TextureFiles.ValidateTga(tga);
        TextureFiles.ValidateSaveSize(width, height);
        bool Current() => runtime.Enabled && !_life.IsCancellationRequested;
        var hash = TextureFiles.Hash(tga);
        var snapshot = Path.Combine(s.Directory, "snapshot.tga");
        var pixels = Path.Combine(s.Directory, "pixels.tex");
        TextureFiles.EnsureLocalPath(snapshot);
        File.WriteAllBytes(snapshot, tga);
        await _backend.ConvertAsync(snapshot, pixels, TextureType.RgbaTex, false).ConfigureAwait(false);
        _life.Token.ThrowIfCancellationRequested();
        var rawPixels = TextureFiles.Read(pixels);
        var pixelHeader = TextureFiles.ReadTex(rawPixels);
        if (pixelHeader.Width != width || pixelHeader.Height != height) throw new IOException("Decoded dimensions do not match the exported image.");
        var pixelHash = TextureFiles.PixelHash(rawPixels);
        var holdsLastSave = HoldsLastSave(s);
        if (pixelHash == s.PixelHash && holdsLastSave && s.RestoredWorkingWrite is null)
        {
            var mirrored = MirrorWorkingFile(runtime, tga, hash);
            s.Status = (dropped is null ? "Substance Painter texture unchanged" : $"{dropped} matches the current texture") +
                (mirrored ? "" : KeptWorkingImage);
            Persist();
            return ExternalTextureOutcome.Unchanged;
        }
        // A drop replaces whatever the file holds now (a restored backup, say); the commit backs that up first.
        // A Painter export still stops at the conflict check, as watched saves do. Only the commit takes that file
        // for the last save: a drop that fails before it leaves the session's own.
        var expected = dropped is not null && !holdsLastSave ? TextureFiles.Hash(TextureFiles.Read(s.TargetFile)) : s.LastCommittedHash;
        // Nothing is encoded for a texture that can't be applied now.
        await _backend.CheckAsync(s, _life.Token).ConfigureAwait(false);
        s.Status = dropped is null ? "Converting Substance Painter texture" : $"Converting {dropped}";
        Publish();
        var (converted, format, kept) = await EncodeSaveAsync(s, snapshot, width, height).ConfigureAwait(false);
        if (!Current()) throw new OperationCanceledException("The session was paused.");
        var held = s.LastCommittedHash;
        s.LastCommittedHash = expected;
        TextureCommit result;
        try { result = await _backend.CommitAsync(s, converted, Current, _life.Token).ConfigureAwait(false); }
        catch
        {
            s.LastCommittedHash = held;
            throw;
        }
        s.LastCommittedHash = result.Hash;
        RecordBackup(s, result.Backup);
        RecordSave(s, result, expected, dropped is not null);
        s.PixelHash = pixelHash;
        s.RestoredWorkingWrite = null;
        s.SavedFormat = format;
        s.MipMaps = SavesMips(s, width, height);
        s.Width = width;
        s.Height = height;
        s.LastSaved = DateTimeOffset.UtcNow;
        s.Status = (dropped is null ? "Saved from Substance Painter" : $"Replaced with {dropped}") + Uncompressed(kept);
        if (dropped is not null)
            s.Replacement = new TextureReplacement { File = dropped, Backup = result.Backup, Hash = result.Hash, At = DateTimeOffset.UtcNow };
        RaiseFileChanged(s.TargetFile);
        if (!MirrorWorkingFile(runtime, tga, hash)) s.Status += KeptWorkingImage;
        if (!PersistCommit(runtime)) throw new IOException(s.Status);
        return ExternalTextureOutcome.Applied;
    }

    /// <summary> Whether the mod's file still holds the session's last save; a backup restore or another program may have changed it. </summary>
    private static bool HoldsLastSave(TextureEditSession s)
        => s.NeedsMod || s.PendingCopy is not null || Holds(s.TargetFile, s.LastCommittedHash);

    /// <summary> Whether <paramref name="file"/> is what a save with this hash wrote, or isn't there. </summary>
    private static bool Holds(string file, string hash) => !File.Exists(file) || TextureFiles.Hash(TextureFiles.Read(file)) == hash;

    /// <summary>Scratch folder for dropped images and undone drops, kept out of the watched top level.</summary>
    private const string DropWorkFolder = "drop-work";
    /// <summary>What the names of the Texture Editor's scratch files in it start with.</summary>
    private const string OverlayScratch = "overlay-";

    /// <summary>
    /// Puts an image file in place of a texture, as dropping one on its row in On Screen does. The
    /// texture's session opens (or carries on) without the editor, and the image is converted, backed up
    /// and committed as a Painter export is. The session keeps what the drop replaced for <see cref="UndoReplaceAsync"/>.
    /// </summary>
    internal Task<ExternalTextureResult> ReplaceAsync(TextureEditRequest request, string image)
        => ReplaceAsync(request, Path.GetFileName(image), token => ReadImageFileAsync(image, token));

    /// <summary>
    /// Puts an image in place of a texture as <see cref="ReplaceAsync(TextureEditRequest, string)"/> does, with
    /// <paramref name="read"/> giving its bytes: another texture copied onto this one, read from its mod or the
    /// game's data. <paramref name="name"/> is the image's file name, whose extension says how to decode it.
    /// </summary>
    internal Task<ExternalTextureResult> ReplaceAsync(TextureEditRequest request, string name, Func<CancellationToken, Task<byte[]>> read)
        => ReplaceWithImageAsync(request, name, session => ReadImageAsync(session, name, read));

    /// <summary>
    /// Puts the texture, read with <paramref name="read"/> as <see cref="ReplaceAsync(TextureEditRequest, string, Func{CancellationToken, Task{byte[]}})"/>
    /// does, back in place at <paramref name="width"/> × <paramref name="height"/>. Index maps are resized
    /// without blending, so every pixel keeps a colour row the material has.
    /// </summary>
    internal Task<ExternalTextureResult> ResizeAsync(TextureEditRequest request, string name, Func<CancellationToken, Task<byte[]>> read,
        int width, int height, bool index)
        => ReplaceWithImageAsync(request, $"a {width} × {height} version",
            async session => Resized(await ReadImageAsync(session, name, read).ConfigureAwait(false), width, height, index));

    /// <summary>
    /// Puts the image <paramref name="image"/> gives in place of a texture, as an image dropped on it is.
    /// <paramref name="label"/> names it in the statuses ("Replaced with a white dummy") and for Undo.
    /// </summary>
    internal async Task<ExternalTextureResult> ReplaceWithImageAsync(TextureEditRequest request, string label, Func<TextureEditSession, Task<RgbaImage>> image)
    {
        var id = await StartAsync(request, launchEditor: false).ConfigureAwait(false);
        var session = Sessions.First(s => s.Id == id);
        // The drop would land on the texture under the variant, where nobody sees it.
        if (VariantShowing(session, request) is { } variant)
            throw new IOException($"Your character is showing variant \"{variant.Name}\". " +
                "Select the texture's own option in Penumbra to replace it.");
        var tga = TgaImage.WriteBgra32(await image(session).ConfigureAwait(false));
        var results = await ApplyExternalAsync([new ExternalTextureSave(id, tga, label)], _life.Token).ConfigureAwait(false);
        return results.Single();
    }

    /// <summary>
    /// The pixels of an image file for the Texture Editor's overlays on the session's texture, read as a drop is: PNG, JPEG
    /// and TGA here, DDS and TEX through the converter. The editor places them. Its scratch files have names of their own, so
    /// a drop on the same texture can't meet them.
    /// </summary>
    internal async Task<RgbaImage> ReadOverlayAsync(Guid session, string file, CancellationToken token)
    {
        var s = Sessions.FirstOrDefault(candidate => candidate.Id == session) ?? throw new IOException("The texture edit is no longer available.");
        var bytes = await ReadImageFileAsync(file, token).ConfigureAwait(false);
        return await ReadImageAsync(s, Path.GetFileName(file), bytes, $"{OverlayScratch}{Guid.NewGuid():N}").ConfigureAwait(false);
    }

    /// <summary> The pixels of the image <paramref name="read"/> gives; <paramref name="name"/> is its file name. </summary>
    private async Task<RgbaImage> ReadImageAsync(TextureEditSession session, string name, Func<CancellationToken, Task<byte[]>> read)
    {
        CheckImageName(name);
        var bytes = await read(_life.Token).ConfigureAwait(false);
        if (bytes.Length is <= 0 or > TextureFiles.MaxBytes) throw new IOException($"{name} is empty or too large.");
        return await ReadImageAsync(session, name, bytes).ConfigureAwait(false);
    }

    /// <summary>
    /// The image at the new size. Colour stays unpremultiplied, so pixels whose alpha is 0 keep theirs: the
    /// game reads alpha as another channel. Shrinking averages each block (sides are powers of two), growing
    /// is bicubic, and an index map takes the nearest pixel.
    /// </summary>
    internal static RgbaImage Resized(RgbaImage image, int width, int height, bool index)
    {
        if (image.Width == width && image.Height == height)
            return image;
        using var pixels = SixLabors.ImageSharp.Image.LoadPixelData<SixLabors.ImageSharp.PixelFormats.Rgba32>(image.Pixels, image.Width, image.Height);
        var sampler = index ? SixLabors.ImageSharp.Processing.KnownResamplers.NearestNeighbor
            : width <= image.Width && height <= image.Height ? SixLabors.ImageSharp.Processing.KnownResamplers.Box
            : SixLabors.ImageSharp.Processing.KnownResamplers.Bicubic;
        SixLabors.ImageSharp.Processing.ProcessingExtensions.Mutate(pixels, x => SixLabors.ImageSharp.Processing.ResizeExtensions.Resize(x,
            new SixLabors.ImageSharp.Processing.ResizeOptions
            {
                Size = new SixLabors.ImageSharp.Size(width, height),
                Mode = SixLabors.ImageSharp.Processing.ResizeMode.Stretch,
                Sampler = sampler,
                PremultiplyAlpha = false,
            }));
        var result = new RgbaImage(width, height);
        pixels.CopyPixelDataTo(result.Pixels);
        return result;
    }

    private static void CheckImageName(string name)
    {
        if (Path.GetExtension(name).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".tga" or ".dds" or ".tex"))
            throw new IOException($"{name} is not a PNG, JPEG, TGA, DDS or .tex image.");
    }

    private static async Task<byte[]> ReadImageFileAsync(string image, CancellationToken token)
    {
        var name = Path.GetFileName(image);
        CheckImageName(name);
        var info = new FileInfo(image);
        if (!info.Exists) throw new IOException($"{name} no longer exists.");
        if (info.Length is <= 0 or > TextureFiles.MaxBytes) throw new IOException($"{name} is empty or too large.");
        return await File.ReadAllBytesAsync(image, token).ConfigureAwait(false);
    }

    /// <summary>
    /// The image's pixels. PNG, JPEG and TGA are decoded here; DDS and TEX go through the converter,
    /// which reads the game's formats (a TEX with its mip offsets normalized first), through scratch files named
    /// <paramref name="scratch"/> that are removed afterwards.
    /// </summary>
    private async Task<RgbaImage> ReadImageAsync(TextureEditSession s, string name, byte[] bytes, string scratch = "dropped")
    {
        var extension = Path.GetExtension(name).ToLowerInvariant();
        RgbaImage pixels;
        if (extension is ".dds" or ".tex")
        {
            var work = Path.Combine(s.Directory, DropWorkFolder);
            TextureFiles.EnsureLocalPath(work);
            Directory.CreateDirectory(work);
            var input = Path.Combine(work, scratch + extension);
            var output = Path.Combine(work, scratch + ".tga");
            try
            {
                File.WriteAllBytes(input, extension == ".tex" ? TextureFiles.NormalizeMipOffsets(bytes) : bytes);
                await _backend.ConvertAsync(input, output, TextureType.Targa, false).ConfigureAwait(false);
                pixels = TgaImage.Read(TextureFiles.Read(output));
            }
            finally { DeleteDropWork(input, output); }
        }
        else
        {
            // The size first, from the header: an image too big for the game isn't decoded at all.
            var info = SixLabors.ImageSharp.Image.Identify(StudioImages.Decoder, bytes);
            if (TextureConverter.SizeProblem(info.Width, info.Height) is { } problem)
                throw new InvalidDataException(problem);
            using var decoded = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(StudioImages.Decoder, bytes);
            pixels = new RgbaImage(decoded.Width, decoded.Height);
            decoded.CopyPixelDataTo(pixels.Pixels);
        }
        return pixels;
    }

    /// <summary>Removes a drop's scratch files once they're used, so automatic cleanup can remove the session again.</summary>
    private void DeleteDropWork(params string[] files)
    {
        foreach (var file in files)
        {
            try
            {
                TextureFiles.EnsureLocalPath(file);
                File.Delete(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _log(error, "A dropped image's scratch file could not be removed; cache cleanup removes it with its session.");
            }
        }
    }

    /// <summary>Whether the texture still holds the image dropped over it, so Undo can put back what it replaced.</summary>
    public static bool CanUndoReplace(TextureEditSession session)
        => session.Replacement is { } drop && drop.Hash == session.LastCommittedHash && !session.NeedsMod && !session.Conflict;

    /// <summary>The session whose drop over the request's texture can still be undone, if any.</summary>
    public TextureEditSession? FindUndoableReplace(TextureEditRequest request)
        => Sessions.FirstOrDefault(s => CanUndoReplace(s) && IsReusableFor(s, request) && VariantShowing(s, request) is null);

    /// <summary>
    /// Puts back the texture an image was dropped over: the backup the drop made, or the captured original
    /// when the drop created the texture's mod. The working image follows, so a later editor save starts
    /// from what the game shows.
    /// </summary>
    public async Task UndoReplaceAsync(Guid id)
    {
        EnsureUnclaimed(id);
        await _gate.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            EnsureReady();
            await AdoptOwnWritesAsync().ConfigureAwait(false);
            var runtime = Get(id);
            var s = runtime.Session;
            if (!CanUndoReplace(s) || s.Replacement is not { } drop)
                throw new IOException("The texture changed after it was replaced, so there is nothing to undo.");
            var source = drop.Backup.Length == 0 ? Path.Combine(s.Directory, "original.tex")
                : _backups.Resolve(_backups.Describe(s.ModDirectory, s.RelativePath).Id, Path.GetFileName(drop.Backup));
            // A backup of the captured file is written back with its mip offsets normalized, as a restore does.
            var (original, header) = TextureFiles.ReadOriginal(TextureFiles.Read(source));
            if (!TextureFiles.IsSessionFormat(header.Format, s)) throw new IOException("The backup does not match this session.");
            var result = await _backend.CommitAsync(s, original, () => !_life.IsCancellationRequested, _life.Token).ConfigureAwait(false);
            s.LastCommittedHash = result.Hash;
            RecordBackup(s, result.Backup);
            s.SavedFormat = header.Format;
            s.Width = header.Width;
            s.Height = header.Height;
            s.LastSaved = DateTimeOffset.UtcNow;
            s.Replacement = null;
            s.Status = $"Undid replacement with {drop.File}";
            RaiseFileChanged(s.TargetFile);
            var work = Path.Combine(s.Directory, DropWorkFolder);
            TextureFiles.EnsureLocalPath(work);
            Directory.CreateDirectory(work);
            var restored = Path.Combine(work, "restored.tex");
            try
            {
                File.WriteAllBytes(restored, original);
                if (!await FollowWorkingImageAsync(runtime, restored).ConfigureAwait(false)) s.Status += KeptWorkingImage;
            }
            finally { DeleteDropWork(restored); }
            if (!PersistCommit(runtime)) throw new IOException(s.Status);
            _life.Token.ThrowIfCancellationRequested();
            var refresh = await RefreshOneAsync(s, s.OriginalOptionId).ConfigureAwait(false);
            if (refresh.Contains("attention", StringComparison.Ordinal)) s.Status += ". " + refresh;
            Persist();
        }
        catch (TextureConflictException error) when (_sessions.TryGetValue(id, out var conflicted))
        {
            // As a failed save: the file changed outside the session, which stops until it is reconnected.
            conflicted.Session.Conflict = true;
            conflicted.Session.Paused = true;
            conflicted.Session.Waiting = false;
            conflicted.Session.Status = error.Message;
            conflicted.Enabled = false;
            Volatile.Write(ref _ownWritesPending, 1);
            Persist();
            throw;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Painter's export matched its first, untouched export: the texture should be the captured
    /// original again. Nothing happens while the destination still holds it.
    /// </summary>
    private async Task<ExternalTextureOutcome> RestoreOriginalAsync(Runtime runtime)
    {
        var s = runtime.Session;
        var originalPath = Path.Combine(s.Directory, "original.tex");
        var original = TextureFiles.NormalizeMipOffsets(TextureFiles.Read(originalPath));
        // The destination can still hold the captured file with the mip offsets its mod wrote.
        if (s.NeedsMod || (File.Exists(s.TargetFile) &&
                TextureFiles.Hash(TextureFiles.NormalizeMipOffsets(TextureFiles.Read(s.TargetFile))) == TextureFiles.Hash(original)))
            return ExternalTextureOutcome.Unchanged;
        var header = TextureFiles.ReadTex(original);
        var before = s.LastCommittedHash;
        var result = await _backend.CommitAsync(s, original, () => runtime.Enabled && !_life.IsCancellationRequested, _life.Token).ConfigureAwait(false);
        s.LastCommittedHash = result.Hash;
        RecordBackup(s, result.Backup);
        RecordSave(s, result, before);
        s.SavedFormat = header.Format;
        s.Width = header.Width;
        s.Height = header.Height;
        s.LastSaved = DateTimeOffset.UtcNow;
        s.Status = "Original restored from Substance Painter";
        RaiseFileChanged(s.TargetFile);
        if (!await FollowWorkingImageAsync(runtime, originalPath).ConfigureAwait(false)) s.Status += KeptWorkingImage;
        if (!PersistCommit(runtime)) throw new IOException(s.Status);
        return ExternalTextureOutcome.Restored;
    }

    /// <summary>
    /// After a texture went back to an earlier file, the working image follows, so a later editor save
    /// starts from what the game shows. <paramref name="tex"/> is that file, with its mip offsets normalized.
    /// False when the working image held unsaved edits and was kept (see <see cref="MirrorWorkingFile"/>).
    /// </summary>
    private async Task<bool> FollowWorkingImageAsync(Runtime runtime, string tex)
    {
        var s = runtime.Session;
        var snapshot = Path.Combine(s.Directory, "snapshot.tga");
        var pixels = Path.Combine(s.Directory, "pixels.tex");
        await _backend.ConvertAsync(tex, snapshot, TextureType.Targa, false).ConfigureAwait(false);
        await _backend.ConvertAsync(snapshot, pixels, TextureType.RgbaTex, false).ConfigureAwait(false);
        var tga = TextureFiles.Read(snapshot);
        s.PixelHash = TextureFiles.PixelHash(TextureFiles.Read(pixels));
        s.RestoredWorkingWrite = null;
        return MirrorWorkingFile(runtime, tga, TextureFiles.Hash(tga));
    }

    /// <summary>Added to the status of a texture applied while the working TGA was kept.</summary>
    private const string KeptWorkingImage = ". Paused to keep your unsaved TGA edits";

    /// <summary>
    /// Writes an applied image over the working TGA and records it, so the watcher treats it as
    /// already saved. If the file is locked the old image and hash stay, which the watcher ignores too.
    /// A working TGA with edits the game doesn't have yet (a paused session, a save that waits or failed,
    /// one still settling) is kept, as Restore keeps it, and the session pauses so those edits don't go
    /// over the applied texture; Resume saves them. Returns false then.
    /// </summary>
    private bool MirrorWorkingFile(Runtime runtime, byte[] tga, string hash)
    {
        var s = runtime.Session;
        try
        {
            TextureFiles.EnsureLocalPath(s.WorkingFile);
            if (File.Exists(s.WorkingFile) && TextureFiles.Hash(TextureFiles.Read(s.WorkingFile)) != s.WorkingHash)
            {
                s.Paused = true;
                runtime.Enabled = false;
                runtime.Succeeded();
                return false;
            }
            if (s.WorkingHash == hash)
                return true;
            File.WriteAllBytes(s.WorkingFile, tga);
            s.WorkingHash = hash;
            runtime.Succeeded();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log(error, "The working TGA could not be updated after a Painter save, a drop or its undo; the game already has the new texture.");
        }
        return true;
    }

    private Runtime Get(Guid id) => _sessions.TryGetValue(id, out var runtime) ? runtime : throw new IOException("The texture session no longer exists.");
    private static void MigrateLegacyWorkingFile(TextureEditSession session)
    {
        var legacy = Path.Combine(session.Directory, "texture.tga");
        if (string.Equals(legacy, session.WorkingFile, StringComparison.OrdinalIgnoreCase) ||
            File.Exists(session.WorkingFile) || !File.Exists(legacy)) return;

        TextureFiles.EnsureLocalPath(legacy);
        TextureFiles.EnsureLocalPath(session.WorkingFile);
        File.Move(legacy, session.WorkingFile);
    }

    private void EnsureReady()
    {
        _life.Token.ThrowIfCancellationRequested();
        if (StartupError.Length > 0) throw new IOException(StartupError);
    }
    private void Publish() => Volatile.Write(ref _snapshot, _sessions.Values
        .Select(r => r.Session with { Variants = r.Session.Variants.Select(v => v with { }).ToList() })
        .OrderBy(s => s.GamePath).ToArray());
    private void Persist()
    {
        EnsureReady();
        foreach (var r in _sessions.Values)
            if (Directory.Exists(r.Session.Directory)) TextureFiles.WriteJson(Path.Combine(r.Session.Directory, "session.json"), r.Session);
        TextureFiles.WriteJson(_catalog, _sessions.Values.Select(r => (object)r.Session).Concat(_skippedEntries.Select(entry => (object)entry)).ToArray());
        Publish();
    }

    public void Dispose()
    {
        if (_history is not null) _history.Changed -= OnHistoryChanged;
        _life.Cancel();
        foreach (var r in _sessions.Values) r.Dispose();
        // Never block the game thread: a converter or refresh can be waiting on it.
    }
}
