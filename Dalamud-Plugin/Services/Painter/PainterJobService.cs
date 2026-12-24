using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Previews;
using InstantEdit.Studio.Services;
using InstantEdit.Ui;

namespace InstantEdit.Services.Painter;

public sealed record PainterCreateResult(Guid? JobId, string Message, IReadOnlyList<string> Warnings);

/// <summary>
/// Opens On Screen models in Substance Painter and applies what Painter sends back. Textures go
/// through ordinary texture sessions, so saves keep their backups, conflict checks and
/// recompression; a Painter project only adds the batching and the channel packing.
/// </summary>
internal sealed class PainterJobService : IDisposable
{
    private static readonly TimeSpan LaunchTimeout = TimeSpan.FromMinutes(2);

    private readonly Configuration _config;
    private readonly TextureEditService _textures;
    private readonly PainterProjectBuilder _builder;
    private readonly PainterClient _client;
    private readonly PainterJobStore _store;
    private readonly Func<string, CancellationToken, Task<byte[]?>> _readGameFile;
    private readonly Action<Exception, string> _log;
    private readonly PainterLiveReader? _live;
    private readonly PainterSkinResolver? _skin;
    // Ids name the sends' export folders too, so they ignore case as paths do.
    private readonly ConcurrentDictionary<string, SendState> _sends = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _life = new();

    private sealed class SendState(Guid jobId)
    {
        public Guid JobId { get; } = jobId;
        public Task? Work { get; set; }
        public string Message { get; set; } = "";
        public bool Failed { get; set; }
        public List<(string Key, string Label, string Outcome, string Message)> Results { get; } = [];
        public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;
    }

    /// <param name="live">Reads what the character draws; without it every part of a model goes to Painter.</param>
    /// <param name="skin">Looks up a character's smallclothes for skin projects; without it they can't be made.</param>
    internal PainterJobService(Configuration config, TextureEditService textures, PainterProjectBuilder builder,
        PainterClient client, PainterJobStore store, Func<string, CancellationToken, Task<byte[]?>> readGameFile,
        Action<Exception, string> log, PainterLiveReader? live = null, PainterSkinResolver? skin = null)
    {
        _config = config;
        _textures = textures;
        _builder = builder;
        _client = client;
        _store = store;
        _readGameFile = readGameFile;
        _log = log;
        _live = live;
        _skin = skin;
        _textures.KeepSession = _store.LinksSession;
    }

    /// <summary> Raised with a message for the status strip, and whether it reports a problem. </summary>
    public event Action<string, bool>? Message;

    public IReadOnlyList<PainterJob> Jobs => _store.Jobs;

    public string StoreError => _store.LoadError;

    // ---- Preparing the dialog --------------------------------------------------------------

    public async Task<PainterDraft> PrepareAsync(PainterRequest request, CancellationToken token = default)
    {
        PainterLiveCharacter? live = null;
        if (_live is not null)
        {
            try { live = await _live.ReadAsync(request.ObjectIndex, request.ActorAddress).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log(error, "Could not read which parts the character draws.");
            }
        }
        request = request with { Live = live };
        if (request is { Scope: PainterScope.Skin, Skin: null })
            request = await (_skin ?? throw new InvalidOperationException("Couldn't look up your character's smallclothes."))
                .ResolveAsync(request, token).ConfigureAwait(false);
        return await _builder.PrepareAsync(request, token).ConfigureAwait(false);
    }

    // ---- Creating a job --------------------------------------------------------------------

    public async Task<PainterCreateResult> CreateAsync(PainterDraft draft, CancellationToken token = default)
    {
        var warnings = new List<string>();
        var selected = draft.SelectedTextures.ToList();
        if (selected.Count == 0)
            return new PainterCreateResult(null, "Select at least one texture to send back.", warnings);
        if (draft.NeedsModName && !ModPaths.IsSafeNewModName(draft.NewModName))
            return new PainterCreateResult(null, "Enter a valid name for the new mod.", warnings);
        if (_store.LoadError.Length > 0)
            return new PainterCreateResult(null, _store.LoadError, warnings);

        var jobId = Guid.NewGuid();
        var request = draft.Request;
        var cacheRoot = _textures.EnsureConfiguredCache();
        var jobDir = JobDirectory(cacheRoot, jobId);

        // Sessions first: a texture whose session can't open stays in Painter for reference only.
        // A texture already open in a session reuses it; only the sessions started here are the project's.
        var sessions = new Dictionary<PainterDraftTexture, Guid>();
        var started = new HashSet<Guid>();
        var capability = PainterJobStore.NewCapability();
        var displayName = draft.Title;
        PainterProjectFiles files;
        PainterJob job;
        try
        {
            foreach (var texture in selected)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var locator = texture.Texture.Locator!;
                    var vanilla = texture.Texture.IsVanilla;
                    var textureRequest = new TextureEditRequest(
                        texture.Texture.GamePath,
                        vanilla ? texture.Texture.SourcePath : Path.Combine(locator.SourceModRootPath ?? "", (locator.SourceRelativePath ?? "").Replace('/', Path.DirectorySeparatorChar)),
                        vanilla ? "" : locator.SourceModDirectory ?? "",
                        vanilla ? "" : locator.SourceModRootPath ?? "",
                        vanilla ? "" : locator.SourceRelativePath ?? "",
                        request.ObjectIndex, request.ActorAddress,
                        vanilla ? draft.NewModName : "",
                        jobId);
                    var existing = _textures.FindReusable(textureRequest)?.Id;
                    var session = await _textures.StartAsync(textureRequest, launchEditor: false).ConfigureAwait(false);
                    sessions[texture] = session;
                    if (session != existing)
                        started.Add(session);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    warnings.Add($"{Path.GetFileName(texture.Texture.GamePath)}: {error.Message}");
                }
            }
            if (sessions.Count == 0)
                return new PainterCreateResult(null, "None of the selected textures could be opened. " + string.Join(" ", warnings), warnings);

            files = await _builder.WriteJobAsync(draft, sessions, jobDir, jobId, capability, _config.ListenPort,
                BlenderClient.CurrentPluginVersion, displayName, token).ConfigureAwait(false);
            warnings.AddRange(files.Warnings);
            // Sessions of textures the project left out would watch for saves that never come.
            var targeted = files.Targets.Select(target => target.SessionId).ToHashSet();
            var unused = started.Where(session => !targeted.Contains(session)).ToList();
            started.IntersectWith(targeted);
            await DiscardStartedAsync(unused).ConfigureAwait(false);
            if (files.Targets.Count == 0)
            {
                DeleteQuietly(jobDir);
                return new PainterCreateResult(null, "No textures could be prepared for Painter. " + string.Join(" ", warnings), warnings);
            }

            job = new PainterJob
            {
                Id = jobId,
                Capability = capability,
                DisplayName = displayName,
                ActorName = request.ActorName,
                ModelGamePath = draft.Main.Model.GamePath,
                NewModName = draft.NeedsModName ? draft.NewModName : "",
                Created = DateTimeOffset.UtcNow,
                Targets = files.Targets
                    .Select(target => started.Contains(target.SessionId) ? target : target with { SessionReused = true })
                    .ToList(),
            };
            _store.Save(job, files.Coverage);
        }
        catch
        {
            // No saved project links what was made so far.
            await DiscardStartedAsync(started).ConfigureAwait(false);
            DeleteQuietly(jobDir);
            throw;
        }

        var opened = await OpenInPainterAsync(job, token).ConfigureAwait(false);
        return new PainterCreateResult(jobId, opened.Length == 0 ? $"Sent {files.Targets.Count} textures to Substance Painter." : opened, warnings);
    }

    internal static string JobDirectory(string cacheRoot, Guid jobId) => Path.Combine(cacheRoot, "painter", jobId.ToString("N"));

    /// <summary> Asks Painter to open the job's project, starting Painter first when it is configured and not running. </summary>
    public async Task<string> OpenInPainterAsync(PainterJob job, CancellationToken token = default)
    {
        var manifest = Path.Combine(JobDirectory(_textures.EnsureConfiguredCache(), job.Id), "job.json");
        if (!File.Exists(manifest))
            return Fail(job, "The project's files were removed from the cache. Open it from On Screen or Quick Actions again.");
        var status = await _client.GetStatusAsync(_config.PainterPort, TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
        if (!status.Reachable)
        {
            var launched = await LaunchPainterAsync(token).ConfigureAwait(false);
            if (launched.Length > 0)
                return Fail(job, launched);
        }
        var refused = await _client.OpenAsync(_config.PainterPort, job.Id, manifest, token).ConfigureAwait(false);
        if (refused.Length > 0)
            return Fail(job, refused);
        _store.Update(() =>
        {
            job.State = PainterJobState.Sent;
            job.Message = "Opening in Substance Painter";
        });
        return "";
    }

    private string Fail(PainterJob job, string message)
    {
        try
        {
            _store.Update(() =>
            {
                job.State = PainterJobState.Failed;
                job.Message = message;
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log(error, "Could not save the Painter project list.");
        }
        return message;
    }

    /// <summary> Starts Painter from Settings' executable and waits for the plugin to answer; returns an error or empty. </summary>
    public async Task<string> LaunchPainterAsync(CancellationToken token = default)
    {
        var exe = string.IsNullOrWhiteSpace(_config.PainterExecutablePath) ? PainterInstallation.DetectExecutable() : _config.PainterExecutablePath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return "Substance Painter isn't running. Start it with the XIV Instant Edit plugin enabled, or set its executable in Settings.";
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return "Couldn't start Substance Painter: " + error.Message;
        }
        var deadline = DateTime.UtcNow + LaunchTimeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(2000, token).ConfigureAwait(false);
            if ((await _client.GetStatusAsync(_config.PainterPort, TimeSpan.FromSeconds(1), token).ConfigureAwait(false)).Reachable)
                return "";
        }
        return "Substance Painter started, but the XIV Instant Edit plugin didn't respond. Enable it under Python in Painter.";
    }

    public Task<PainterStatus> GetStatusAsync(CancellationToken token = default)
        => _client.GetStatusAsync(_config.PainterPort, TimeSpan.FromSeconds(1), token);

    /// <summary> Forgets a project: its texture sessions and cache files go; the mods and their backups stay. </summary>
    public async Task DiscardAsync(Guid jobId)
    {
        var job = _store.Find(jobId) ?? throw new IOException("The Painter project no longer exists.");
        // The Texture Editor's session can't go now, and once the project is forgotten nothing would remove the rest.
        if (job.Targets.Any(target => !target.SessionReused && !_store.LinksSession(target.SessionId, jobId) && _textures.IsClaimed(target.SessionId)))
            throw new InvalidOperationException(TextureEditService.ClaimedMessage);
        _store.Remove(jobId);
        foreach (var target in job.Targets)
        {
            // A reused session was open before the project and stays, with anything kept beside its TGA.
            if (target.SessionReused || _store.LinksSession(target.SessionId))
                continue;
            try { await _textures.DiscardAsync(target.SessionId).ConfigureAwait(false); }
            catch (IOException) { /* already gone */ }
        }
        try
        {
            var directory = JobDirectory(_textures.EnsureConfiguredCache(), jobId);
            TextureFiles.EnsureLocalPath(directory);
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log(error, "Could not remove a Painter project's cache folder.");
        }
    }

    /// <summary> Discards sessions a project being created started but won't use. </summary>
    private async Task DiscardStartedAsync(IEnumerable<Guid> sessions)
    {
        foreach (var session in sessions.ToList())
        {
            try { await _textures.DiscardAsync(session).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log(error, "Could not discard a texture session the Painter project doesn't use.");
            }
        }
    }

    // ---- Requests from Painter ---------------------------------------------------------------

    /// <summary> Handles /painter/* requests from Painter's plugin; returns the HTTP status and JSON body. </summary>
    internal (int Status, string Body) Handle(string path, byte[] body)
    {
        JsonObject request;
        try
        {
            request = JsonNode.Parse(new UTF8Encoding(false, true).GetString(body)) as JsonObject
                ?? throw new JsonException("The request must be a JSON object.");
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or ArgumentException)
        {
            return Error(400, ResultCode.InvalidRequest, error.Message);
        }
        var job = _store.Authorize(Text(request, "jobId"), Text(request, "capability"));
        if (job is null)
            return Error(404, ResultCode.UnknownProject, "Instant Edit doesn't know this Painter project. Open it from On Screen or Quick Actions again.");
        try
        {
            return path switch
            {
                "/painter/attach" => Attach(job, request),
                "/painter/baseline" => Baseline(job, request),
                "/painter/send" => Send(job, request),
                "/painter/send/status" => SendStatus(job, request),
                _ => Error(404, ResultCode.EndpointNotFound, "Unknown Painter endpoint."),
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Error(400, ResultCode.RequestFailed, error.Message);
        }
    }

    private (int, string) Attach(PainterJob job, JsonObject request)
    {
        var projectPath = Text(request, "projectPath");
        var jobDir = JobDirectory(_textures.EnsureConfiguredCache(), job.Id);
        _store.Update(() =>
        {
            if (projectPath.Length > 0 && projectPath.Length < 1024)
                job.ProjectPath = projectPath;
        });
        return (200, Json(new { ok = true, jobDir, displayName = job.DisplayName }));
    }

    private (int, string) Baseline(PainterJob job, JsonObject request)
    {
        if (request["ok"] is not JsonValue okValue || !okValue.TryGetValue<bool>(out var ok) || !ok)
        {
            var message = Text(request, "message");
            Fail(job, message.Length > 0 ? message : "Painter could not set up the project.");
            Message?.Invoke($"Substance Painter: {job.Message}", true);
            return (200, Json(new { ok = true }));
        }
        var jobDir = JobDirectory(_textures.EnsureConfiguredCache(), job.Id);
        var files = ReadFiles(request, Path.Combine(jobDir, "baseline"), job);
        _ = Task.Run(() =>
        {
            try
            {
                var hashes = files.ToDictionary(file => file.Key, file => ReadExport(job, file.Key, file.Path).PixelHash(), StringComparer.OrdinalIgnoreCase);
                _store.Update(() =>
                {
                    foreach (var target in job.Targets)
                        if (hashes.TryGetValue(target.Key, out var hash))
                            target.BaselineHash = hash;
                    job.State = PainterJobState.Ready;
                    job.Message = "Ready in Substance Painter";
                });
                // Seeds stay until the project is discarded: Painter may read them again before its first save.
                DeleteQuietly(Path.Combine(jobDir, "baseline"));
                Message?.Invoke($"{job.DisplayName} is ready in Substance Painter.", false);
            }
            catch (Exception error)
            {
                _log(error, "Could not record the Painter project's first export.");
                Fail(job, "Could not read Painter's first export: " + error.Message);
                Message?.Invoke($"Substance Painter: {job.Message}", true);
            }
        });
        return (202, Json(new { ok = true }));
    }

    private (int, string) Send(PainterJob job, JsonObject request)
    {
        var sendId = Text(request, "sendId");
        if (sendId.Length != 32 || !sendId.All(Uri.IsHexDigit))
            return Error(400, ResultCode.InvalidSend, "The send id is invalid.");
        var jobDir = JobDirectory(_textures.EnsureConfiguredCache(), job.Id);
        var folder = Path.Combine(jobDir, "export", sendId);
        var state = new SendState(job.Id);
        // Taken before anything is refused: the folder of a send already listed is that send's.
        if (!_sends.TryAdd(sendId, state))
            return Error(409, ResultCode.DuplicateSend, "This send is already being applied.");
        IReadOnlyList<(string Key, string Path)> files;
        try { files = ReadFiles(request, folder, job); }
        catch
        {
            DeleteQuietly(folder);
            _sends.TryRemove(sendId, out _);
            throw;
        }
        foreach (var stale in _sends.Where(pair => pair.Value.Work?.IsCompleted == true && DateTimeOffset.UtcNow - pair.Value.Started > TimeSpan.FromHours(1)).ToList())
            _sends.TryRemove(stale.Key, out _);
        state.Work = Task.Run(() => ApplySendAsync(job, files, folder, state));
        return (202, Json(new { ok = true, sendId }));
    }

    private (int, string) SendStatus(PainterJob job, JsonObject request)
    {
        if (!_sends.TryGetValue(Text(request, "sendId"), out var state) || state.JobId != job.Id)
            return Error(404, ResultCode.UnknownSend, "Instant Edit has no record of this send.");
        // Listed just before its work starts, so a send without any yet hasn't been applied either.
        if (state.Work is null or { IsCompleted: false })
            return (200, Json(new { ok = true, state = "pending" }));
        return (200, Json(new
        {
            ok = true,
            state = state.Failed ? "failed" : "done",
            message = state.Message,
            results = state.Results.Select(r => new { key = r.Key, label = r.Label, outcome = r.Outcome, message = r.Message }),
        }));
    }

    private async Task ApplySendAsync(PainterJob job, IReadOnlyList<(string Key, string Path)> files, string folder, SendState state)
    {
        try
        {
            var saves = new List<ExternalTextureSave>();
            var targets = new Dictionary<Guid, PainterTarget>();
            var unpainted = new HashSet<Guid>();
            var saved = new Lazy<IReadOnlyDictionary<string, Vector2[]>?>(() => _store.LoadCoverage(job.Id));
            var meshCache = new Dictionary<string, ModelMesh>(StringComparer.OrdinalIgnoreCase);
            var refused = 0;
            foreach (var (key, path) in files)
            {
                var target = job.Targets.First(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));
                targets[target.SessionId] = target;
                var image = ReadExport(job, key, path);
                if (target.BaselineHash.Length > 0 && image.PixelHash() == target.BaselineHash)
                {
                    // Every send exports all textures. One this project never changed keeps what other edits made of it since.
                    if (!(target.Sent ?? job.LastSent is not null))
                    {
                        state.Results.Add((target.Key, Path.GetFileName(target.GamePath), "unchanged", ""));
                        continue;
                    }
                    unpainted.Add(target.SessionId);
                    // Back to the first export means the session's original, unless the session is older
                    // than the project: then its original predates it, and the export is applied as painted.
                    if (!target.SessionReused)
                    {
                        saves.Add(new ExternalTextureSave(target.SessionId, null));
                        continue;
                    }
                }
                if (SendRefusal(target) is { } refusal)
                {
                    state.Results.Add((target.Key, Path.GetFileName(target.GamePath), "failed", refusal));
                    refused++;
                    continue;
                }
                var (merged, problem) = await MergeWithCoverageAsync(target, image, saved, meshCache).ConfigureAwait(false);
                if (merged is null)
                {
                    state.Results.Add((target.Key, Path.GetFileName(target.GamePath), "failed", problem));
                    refused++;
                    continue;
                }
                image = merged;
                saves.Add(new ExternalTextureSave(target.SessionId, TgaImage.WriteBgra32(image)));
            }
            var results = await _textures.ApplyExternalAsync(saves, _life.Token).ConfigureAwait(false);
            foreach (var result in results)
            {
                var target = targets[result.SessionId];
                state.Results.Add((target.Key, Path.GetFileName(target.GamePath), result.Outcome switch
                {
                    ExternalTextureOutcome.Applied => "applied",
                    ExternalTextureOutcome.Restored => "restored",
                    ExternalTextureOutcome.Unchanged => "unchanged",
                    _ => "failed",
                }, result.Outcome == ExternalTextureOutcome.Failed ? result.Message : ""));
            }
            var applied = results.Count(r => r.Outcome is ExternalTextureOutcome.Applied or ExternalTextureOutcome.Restored);
            var failed = results.Count(r => r.Outcome == ExternalTextureOutcome.Failed) + refused;
            state.Message = failed > 0
                ? $"{applied} applied, {failed} failed."
                : applied == 0 ? "Nothing changed since the last send." : $"{applied} texture{(applied == 1 ? "" : "s")} applied in game.";
            state.Failed = failed > 0 && applied == 0;
            _store.Update(() =>
            {
                foreach (var result in results.Where(r => r.Outcome != ExternalTextureOutcome.Failed))
                {
                    if (unpainted.Contains(result.SessionId))
                        targets[result.SessionId].Sent = false;
                    else if (result.Outcome == ExternalTextureOutcome.Applied)
                        targets[result.SessionId].Sent = true;
                }
                job.LastSent = DateTimeOffset.UtcNow;
                job.Message = state.Message;
            });
            Message?.Invoke($"Substance Painter: {state.Message}", failed > 0);
        }
        catch (Exception error)
        {
            _log(error, "A Painter send failed.");
            state.Failed = true;
            state.Message = error.Message;
            Message?.Invoke($"Substance Painter send failed: {error.Message}", true);
        }
        finally
        {
            DeleteQuietly(folder);
        }
    }

    /// <summary> Why a target can't take Painter's export; null when it can. </summary>
    internal const string OldProjectRefusal = "Made by an older version. Start the Painter project again.";

    /// <summary>
    /// Projects made before every texture kept its texels outside the project's UV islands have targets without
    /// <see cref="PainterTarget.Protect"/> and no coverage: their send would replace the whole texture, wiping parts other
    /// models draw (a face texture's teeth), so they are refused.
    /// </summary>
    internal static string? SendRefusal(PainterTarget target) => target.Protect ? null : OldProjectRefusal;

    /// <summary>
    /// Painter's pixels inside this project's UV islands (plus a seam margin), and the texture's current pixels
    /// everywhere else, which other faces, races or meshes may draw. Null, with why, when the current pixels or
    /// the islands can't be read: taking Painter's whole image would wipe what they draw. The islands are the
    /// ones the project was made with; projects older than <paramref name="saved"/> read their models again.
    /// </summary>
    private async Task<(RgbaImage? Image, string Problem)> MergeWithCoverageAsync(PainterTarget target, RgbaImage painter,
        Lazy<IReadOnlyDictionary<string, Vector2[]>?> saved, Dictionary<string, ModelMesh> meshCache)
    {
        var session = _textures.Sessions.FirstOrDefault(s => s.Id == target.SessionId);
        if (session is null || !File.Exists(session.WorkingFile))
            return (null, "Its texture session is gone.");
        var working = TextureFiles.Read(session.WorkingFile);
        // Edits a paused session hasn't saved would reach the mod outside the islands. A conflict gives its own reason.
        if (session.Paused && !session.Conflict && TextureFiles.Hash(working) != session.WorkingHash)
            return (null, "Its paused session has unsaved TGA edits; resume it first.");
        var current = TgaImage.Read(working);
        // Painter works in powers of two, so a texture of another size comes back larger and takes that size,
        // as does one that was too small to paint on.
        if (painter.Width == target.Width && painter.Height == target.Height &&
            (PainterChannelMap.NextPowerOfTwo(current.Width) == painter.Width && PainterChannelMap.NextPowerOfTwo(current.Height) == painter.Height ||
             current.Width == target.SourceWidth && current.Height == target.SourceHeight))
            current = TextureEditService.Resized(current, painter.Width, painter.Height,
                index: AutoCompression.UsesFor(session.GamePath, session.RelativePath).All(use => use.Role == TextureRole.Index));
        if (current.Width != painter.Width || current.Height != painter.Height)
            return (null, "Its size changed since the project started.");
        var triangles = new List<(Vector2, Vector2, Vector2)>();
        if (saved.Value?.GetValueOrDefault(target.TextureSet) is { } corners)
            for (var i = 0; i + 2 < corners.Length; i += 3)
                triangles.Add((corners[i], corners[i + 1], corners[i + 2]));
        foreach (var model in saved.Value is null ? target.Coverage : [])
        {
            if (!meshCache.TryGetValue(model.Source, out var mesh))
            {
                var bytes = model.Vanilla
                    ? await _readGameFile(model.Source, _life.Token).ConfigureAwait(false)
                    : File.Exists(model.Source) ? await File.ReadAllBytesAsync(model.Source, _life.Token).ConfigureAwait(false) : null;
                if (bytes is null)
                    continue;
                meshCache[model.Source] = mesh = ModelMeshReader.Read(bytes);
            }
            foreach (var part in mesh.Meshes.Where(part => model.Meshes.Contains(part.MeshIndex)))
                foreach (var submesh in part.Submeshes.Where(model.Draws))
                    for (var i = 0; i + 2 < submesh.Indices.Length; i += 3)
                        triangles.Add((part.Uvs[submesh.Indices[i]], part.Uvs[submesh.Indices[i + 1]], part.Uvs[submesh.Indices[i + 2]]));
        }
        if (triangles.Count == 0)
            return (null, "Its model couldn't be read.");
        var coverage = UvCoverage.Rasterize(painter.Width, painter.Height, triangles, UvCoverage.MarginFor(painter.Width, painter.Height));
        return (coverage.Merge(painter, current), "");
    }

    /// <summary>
    /// A texture Painter exported for a target. From a square set laid out for a non-square texture
    /// the file is the whole set, and the texture is its top-left corner.
    /// </summary>
    internal static RgbaImage ReadExport(PainterJob job, string key, string path)
    {
        var target = job.Targets.First(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));
        var image = TgaImage.Read(TextureFiles.Read(path));
        if (target.ExportWidth <= 0 || target.ExportHeight <= 0)
            return image;
        if (image.Width != target.ExportWidth || image.Height != target.ExportHeight)
            throw new InvalidDataException($"Painter exported {key} at {image.Width}×{image.Height} instead of {target.ExportWidth}×{target.ExportHeight}.");
        return image.Width == target.Width && image.Height == target.Height ? image : image.Crop(target.Width, target.Height);
    }

    /// <summary> The request's files, each checked to be one of the job's targets inside the expected folder. </summary>
    private static IReadOnlyList<(string Key, string Path)> ReadFiles(JsonObject request, string folder, PainterJob job)
    {
        if (request["files"] is not JsonArray array || array.Count == 0 || array.Count > 256)
            throw new InvalidDataException("The request lists no files.");
        var files = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in array)
        {
            if (item is not JsonObject entry)
                throw new InvalidDataException("A file entry is invalid.");
            var key = Text(entry, "key");
            var path = Text(entry, "path");
            if (!job.Targets.Any(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase)) || !seen.Add(key))
                throw new InvalidDataException($"{key} is not one of this project's textures.");
            if (path.Length == 0 || !Path.IsPathFullyQualified(path) || !PathRules.IsPathWithin(path, folder) ||
                !string.Equals(Path.GetFileName(path), key + ".tga", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new InvalidDataException($"The exported file for {key} is not where Instant Edit expects it.");
            TextureFiles.EnsureLocalPath(path);
            files.Add((key, Path.GetFullPath(path)));
        }
        return files;
    }

    private void DeleteQuietly(string directory)
    {
        try
        {
            TextureFiles.EnsureLocalPath(directory);
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log(error, "Could not remove a Painter export folder.");
        }
    }

    private static string Text(JsonObject node, string name)
        => node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static string Json(object value) => JsonSerializer.Serialize(value);

    // "error" is the field ExportServer passes on as the reason; it rewrites every error body.
    internal static (int, string) Error(int status, ResultCode code, string message)
        => (status, Json(new { ok = false, code, error = message }));

    public void Dispose()
    {
        _life.Cancel();
        _client.Dispose();
    }
}
