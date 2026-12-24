using System.Collections.Concurrent;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.History;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.Painter;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.PreviewMods;
using Lumina.Data;
using Penumbra.Api.Enums;
using Penumbra.Api.Helpers;
using Penumbra.Api.IpcSubscribers;

namespace InstantEdit.Services.FaceAsymmetry;

/// <summary> Face asymmetry previews persisted in the plugin's config folder, so a reload can still apply or discard them. </summary>
internal sealed class FaceAsymmetryPreviewStore(string configDirectory)
    : PreviewModStore<PreviewMod>(configDirectory, "FaceAsymmetryPreviews.json", "face asymmetry previews");

/// <summary>
/// The "Make face asymmetric" workflow: reads the face a character draws, gives each side of the ticked
/// parts (skin, brows and lashes) its own texture space (<see cref="FaceAsymmetryPlanner"/>), and puts the result in a preview mod, which
/// is then applied to the source mods or discarded. Previews are remembered across plugin reloads.
/// With the automatic mode on, each new face of the local player is written straight into its mods once it has loaded,
/// as applying a preview writes it, with no preview; it only rewrites the textures of a face already split by Make asymmetric,
/// never the model. A preview made by hand goes when a mod setting change can change its face.
/// </summary>
internal sealed class FaceAsymmetryService : IDisposable
{
    /// <summary> The preview mod's name; in-game tests give theirs a test mod's name. </summary>
    internal string PreviewName { get; set; } = "IE - Face Asymmetry Preview";
    internal const string FixModName = "IE - Face Asymmetry";
    // Without the character's name: the tool runs on your character only.
    private const string FixModDescription = "Face asymmetry made by XIV Instant Edit for game files your character uses.";
    /// <summary> What Apply and Discard answer while another step runs. </summary>
    public const string BusyMessage = "Wait for face asymmetry to finish.";
    private const string Recheck = "Make the face asymmetric again";
    private const string NoFaceReason = "No face model is loaded.";
    // A face change loads for a moment; the face is read once its loads settled this long.
    private const long SettleMs = 1500;

    private readonly PreviewModService _previews;
    private readonly ITextureEditBackend _textureBackend;
    private readonly IDataManager _data;
    private readonly IPluginLog _log;
    private readonly OnScreenService _onScreen;
    private readonly PenumbraIpc _penumbra;
    private readonly SourceMods _sources;
    private readonly IDalamudPluginInterface _pi;
    private readonly IFramework _framework;
    private readonly IObjectTable _objects;
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly Configuration _config;
    private readonly IReadOnlyList<IPreviewModRegistry> _otherPreviews;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _lock = new();
    private readonly FaceAutomationState _automation;
    // The "left alone" marks, kept in the config folder so a discarded face stays alone after a reload.
    private readonly string _leftAlonePath;
    // Setting changes Penumbra reported (collection, mod), handled on a worker since they need Penumbra.
    private readonly ConcurrentQueue<(Guid Collection, string Mod)> _settingChanges = new();
    private EventSubscriber<nint, string, string>? _resolved;
    private nint _localPlayer;
    // A preview the automatic mode couldn't delete: not tried again until a run succeeds or the user acts.
    private Guid? _failedDrop;
    private long _dueAt;
    private bool _wasAutomatic;
    private FaceParts _wasParts;
    private int _busy;
    private volatile string _busyText = string.Empty;
    private FaceCheckResult? _lastCheck;
    private FaceError? _lastError;

    /// <param name="store">This tool's previews.</param>
    /// <param name="configDirectory">The plugin's config folder, which keeps the faces the user's discards left alone.</param>
    /// <param name="otherPreviews">Other tools' preview stores: a face read from one of their preview mods is refused.</param>
    public FaceAsymmetryService(FaceAsymmetryPreviewStore store, PreviewModWriter previewMods, ITextureEditBackend textureBackend, IDataManager data,
        IPluginLog log, string configDirectory, OnScreenService onScreen, PenumbraIpc penumbra, SourceMods sources, IDalamudPluginInterface pi,
        IFramework framework, IObjectTable objects, IClientState clientState, ICondition condition, Configuration config,
        IReadOnlyList<IPreviewModRegistry> otherPreviews)
    {
        Store = store;
        _leftAlonePath = Path.Combine(configDirectory, "FaceAsymmetryLeftAlone.json");
        _automation = new FaceAutomationState(LoadLeftAlone(_leftAlonePath, log));
        _previews = new PreviewModService(previewMods);
        _textureBackend = textureBackend;
        _data = data;
        _log = log;
        _onScreen = onScreen;
        _penumbra = penumbra;
        _sources = sources;
        _pi = pi;
        _framework = framework;
        _objects = objects;
        _clientState = clientState;
        _condition = condition;
        _config = config;
        _otherPreviews = otherPreviews;
        _penumbra.ModSettingChanged += OnSettingChanged;
        _clientState.Login += OnLogin;
        _framework.Update += OnUpdate;
    }

    public FaceAsymmetryPreviewStore Store { get; }

    public bool Busy => Volatile.Read(ref _busy) != 0;

    /// <summary> The step a run is on ("Encoding the face textures"); empty while none runs. </summary>
    public string BusyText => _busyText;

    /// <summary> The last face check, by Make asymmetric or the automatic mode, with the face it checked; null after an error. </summary>
    public FaceCheckResult? LastCheck
    {
        get { lock (_lock) return _lastCheck; }
    }

    /// <summary> Why the last run, apply or discard failed, with the face it was for; null after a success. </summary>
    public FaceError? LastError
    {
        get { lock (_lock) return _lastError; }
    }

    /// <summary> Raised on a worker when the automatic mode wrote a face, with what it wrote. </summary>
    public event Action<string>? AutomaticallyMade;

    /// <summary> Raised on a worker when the automatic mode failed, with why. </summary>
    public event Action<string>? AutomaticFailed;

    public PreviewMod? PreviewFor(string actorName) => Store.PreviewFor(actorName);

    /// <summary> Makes the preview for the character's face. Clears the face's "left alone" mark. False while a run is busy. </summary>
    public bool Make(OnScreenObject actor)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return false;
        lock (_lock)
            _failedDrop = null;
        _ = Task.Run(() => RunAsync(actor, automatic: false));
        return true;
    }

    /// <summary>
    /// Writes the preview's files over their sources (mod files backed up, game files into a new
    /// "IE - Face Asymmetry" mod), then deletes the preview mod. Returns the status line.
    /// </summary>
    public async Task<string> ApplyAsync(PreviewMod preview)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return BusyMessage;
        lock (_lock)
            _failedDrop = null;
        try
        {
            _busyText = "Applying the preview";
            var result = await _previews.ApplyAsync(preview, FixModName, FixModDescription,
                FixModName, Recheck, new HistoryNote(HistorySource.FaceAsymmetry, "Face asymmetry fix")).ConfigureAwait(false);
            if (result.PreviewRemoved)
                Store.Remove(preview.Id);
            else
                Store.Add(preview with { Files = [] });
            lock (_lock)
                _lastError = null;
            return Status(result.Describe("Face asymmetry applied"), [.. result.Warnings, .. Warnings(preview), .. preview.Warnings]);
        }
        catch (Exception error)
        {
            _log.Warning(error, "Could not apply the face asymmetry preview.");
            lock (_lock)
                _lastError = new FaceError(error.Message, FaceOf(preview));
            return error.Message;
        }
        finally
        {
            _busyText = string.Empty;
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary> Deletes the preview mod. The automatic mode then leaves that face alone until Make asymmetric is pressed on it. </summary>
    public async Task<string> DiscardAsync(PreviewMod preview)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return BusyMessage;
        lock (_lock)
            _failedDrop = null;
        try
        {
            _busyText = "Discarding the preview";
            var result = await _previews.DiscardAsync(preview).ConfigureAwait(false);
            if (result.Removed)
            {
                Store.Remove(preview.Id);
                if (FilePath(preview, FaceAsymmetryPlanner.ModelKind) is { } model)
                {
                    bool added;
                    lock (_lock)
                        added = _automation.LeftAlone(model, preview.SourceHash.Length > 0 ? preview.SourceHash : FaceAutomationState.SourceHash(FaceSources(preview)));
                    if (added)
                        SaveLeftAlone();
                }
            }
            lock (_lock)
                _lastError = null;
            return Status(result.Message, result.Warnings);
        }
        catch (Exception error)
        {
            _log.Warning(error, "Could not discard the face asymmetry preview.");
            lock (_lock)
                _lastError = new FaceError(error.Message, FaceOf(preview));
            return error.Message;
        }
        finally
        {
            _busyText = string.Empty;
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        _clientState.Login -= OnLogin;
        _penumbra.ModSettingChanged -= OnSettingChanged;
        Unsubscribe();
        _lifetime.Cancel();
        AutomaticallyMade = null;
        AutomaticFailed = null;
    }

    /// <summary>
    /// One run: reads the face, checks it and makes its preview; the automatic mode writes it straight into the mods instead,
    /// changing only the textures of a face Make asymmetric already split (a face that needs its model split is refused),
    /// and leaves a face it wrote alone in the character's collection, so undoing the write doesn't bring it back; a write that
    /// GPose or a cutscene would interrupt waits for the next run. The automatic mode skips faces it
    /// handled or was told to leave alone, and a face a preview made by hand already shows; a face other than
    /// the preview's has the old preview discarded, and the next run writes the new one.
    /// </summary>
    private async Task RunAsync(OnScreenObject? given, bool automatic)
    {
        string? model = null;
        string? hash = null;
        FaceKey? drawn = null;
        var parts = Parts;
        try
        {
            if (parts == FaceParts.None)
                return;
            var token = _lifetime.Token;
            _busyText = "Reading the face";
            // Read now: the On Screen list, which the button's character comes from, can be older than the last change.
            var actor = _onScreen.CaptureLocalPlayer(token) ?? given;
            if (actor is null)
            {
                if (!automatic)
                    throw new InvalidOperationException("Your character isn't loaded.");
                return;
            }
            // The face as the card finds it, so the card shows this run's result only while that face is drawn.
            if (FaceAsymmetryPlanner.FaceNode(actor.ResourceRoots) is { } node)
                drawn = new FaceKey(PathRules.NormalizeGamePath(node.GamePath), node.ActualPath);
            var captured = await Task.Run(() => NeckSeamCapture.CaptureFace(actor.ResourceRoots, Read), token).ConfigureAwait(false);
            if (captured.Input.Face is not { } face)
            {
                if (!automatic)
                    lock (_lock)
                    {
                        _lastCheck = new FaceCheckResult(new FaceCheck(FaceCheckKind.Unsupported, captured.Input.FaceProblem ?? NoFaceReason, null), drawn, parts);
                        _lastError = null;
                    }
                return;
            }
            model = PathRules.NormalizeGamePath(face.GamePath);
            var preview = PreviewFor(actor.Name);
            if (!automatic)
            {
                bool cleared;
                lock (_lock)
                    cleared = _automation.Cleared(model);
                if (cleared)
                    SaveLeftAlone();
                if (preview is not null)
                    throw new InvalidOperationException(FaceAsymmetryPlanner.PreviewSourceReason);
            }
            else if (preview is not null)
            {
                // Another face was picked (Glamourer, the Aesthetician): its old preview goes, and the redraw brings the new face's run.
                // A preview that couldn't be deleted is not tried, or reported, again on every redraw.
                if (!string.Equals(FilePath(preview, FaceAsymmetryPlanner.ModelKind), model, StringComparison.OrdinalIgnoreCase))
                {
                    lock (_lock)
                        if (_failedDrop == preview.Id)
                            return;
                    try
                    {
                        await DropAsync(preview, null).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        lock (_lock)
                            _failedDrop = preview.Id;
                        throw;
                    }
                }
                return;
            }

            hash = FaceAutomationState.SourceHash(FaceSources(captured, face, parts), parts);
            // A discard leaves the face alone whatever is ticked afterwards: its mark is the hash of the skin's files, the
            // face's hash from before there were parts. Discards from before that covered the textures marked the model's and material's.
            var alone = FaceAutomationState.SourceHash(FaceSources(captured, face, FaceParts.Skin));
            var older = FaceAutomationState.SourceHash(FaceSources(captured, face, FaceParts.Skin).Take(2));
            // An automatic write marks the face in the character's collection only: its fix mod may be enabled there alone.
            var written = automatic
                ? FaceAutomationState.InCollection(alone, await _framework.RunOnFrameworkThread(() => CollectionOf(actor.ObjectIndex)).ConfigureAwait(false))
                : string.Empty;
            if (automatic)
                lock (_lock)
                    if (!_automation.ShouldRun(model, hash, alone, older, written))
                        return;
            _busyText = "Checking the face";
            var previewMods = captured.Sources.Values.Select(s => s.ModDirectory).Where(d => d.Length > 0 && HoldsPreview(d))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var check = await Task.Run(() => FaceAsymmetryPlanner.Check(face, previewMods, captured.Sources, parts, OneSideExtent(model),
                splitModel: !automatic), token).ConfigureAwait(false);
            string? made = null;
            if (check.Plan is { } plan)
            {
                if (automatic)
                {
                    made = await WriteFaceAsync(actor, plan, captured.Sources, token).ConfigureAwait(false);
                    if (made is null)
                    {
                        // GPose or a cutscene began while the face was made: nothing was written, and the run comes again once the player is free.
                        Schedule(SettleMs);
                        return;
                    }
                }
                else
                    made = await CreatePreviewAsync(actor, plan, captured.Sources, alone, token).ConfigureAwait(false);
            }
            var marked = false;
            lock (_lock)
            {
                // A made preview keeps the automatic mode off the face while it lasts; once it goes, the face may get another. A written
                // face's files change, so the redraw's run finds it asymmetric; the old files come back only through an undo.
                if (made is null)
                    _automation.Handled(model, hash);
                // Undoing an automatic write brings the old files back, which stay alone in this collection until Make asymmetric.
                if (automatic && made is not null)
                    marked = _automation.LeftAlone(model, written);
                _lastCheck = new FaceCheckResult(check, drawn, parts);
                _lastError = null;
                _failedDrop = null;
            }
            if (marked)
                SaveLeftAlone();
            if (automatic && made is not null)
                Raise(AutomaticallyMade, made);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            _log.Warning(error, "Could not make the face asymmetric.");
            lock (_lock)
            {
                // A failed face is tried again once its files change, or on Make asymmetric.
                if (model is not null && hash is not null)
                    _automation.Handled(model, hash);
                _lastCheck = null;
                _lastError = new FaceError(error.Message, drawn);
            }
            if (automatic)
                Raise(AutomaticFailed, error.Message);
        }
        finally
        {
            _busyText = string.Empty;
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary> Encodes the textures, puts the files in a new preview mod enabled for the character, and remembers it. Returns the status line. </summary>
    /// <param name="sourceHash">The hash of the face's skin files (<see cref="FaceAutomationState.SourceHash"/>) the preview was made from, which a discard leaves alone under any ticks.</param>
    private async Task<string> CreatePreviewAsync(OnScreenObject actor, FaceAsymmetryPlan plan, IReadOnlyDictionary<string, NeckSeamSource> sources,
        string sourceHash, CancellationToken token)
    {
        var id = Guid.NewGuid();
        var encoded = await EncodeTexturesAsync(plan, token).ConfigureAwait(false);
        var records = FaceAsymmetryPlanner.Records(plan, encoded, sources);
        _busyText = "Reading the face mod's options";
        var warnings = await OptionWarningsAsync(plan, sources).ConfigureAwait(false);
        List<PreviewModEntry> entries = [PreviewModEntry.At(plan.ModelPath, plan.Model),
            .. plan.Textures.Select(job => PreviewModEntry.At(job.GamePath, encoded[job.GamePath]))];
        _busyText = "Making the preview mod";
        var description = "Face asymmetry preview made by XIV Instant Edit for your character:\n" + string.Join("\n", plan.Changes) +
                          "\n\nApply or discard it from Make face asymmetric on XIV Instant Edit's Quick Actions tab.";
        var mod = await _previews.CreateAsync(PreviewName, description, entries, actor.ObjectIndex, PreviewName, token).ConfigureAwait(false);
        var preview = new PreviewMod
        {
            Id = id, ModDirectory = mod.ModDirectory, ModIdentifier = mod.Identifier, CollectionId = mod.CollectionId, CollectionName = mod.CollectionName,
            ActorName = actor.Name, ObjectIndex = actor.ObjectIndex, Created = DateTimeOffset.UtcNow, Files = records, Changes = plan.Changes.ToList(),
            Warnings = warnings, SourceHash = sourceHash,
        };
        try
        {
            token.ThrowIfCancellationRequested();
            Store.Add(preview);
        }
        catch
        {
            // A preview mod nothing remembers would stay on the character: it goes before the failure is reported.
            try
            {
                var discarded = await _previews.DiscardAsync(preview).ConfigureAwait(false);
                if (!discarded.Removed)
                    _log.Warning("Could not remove the face asymmetry preview mod {Mod}: {Message}", mod.ModDirectory, Status(discarded.Message, discarded.Warnings));
            }
            catch (Exception e)
            {
                _log.Warning(e, "Could not remove the face asymmetry preview mod {Mod}.", mod.ModDirectory);
            }
            throw;
        }
        return Status($"Created the preview mod {mod.ModDirectory} in {mod.CollectionName}.", mod.Warnings);
    }

    /// <summary>
    /// Encodes the textures and writes the face as applying its preview would, with no preview mod: mod files in place (backed up,
    /// with one save history row), game files into a new "IE - Face Asymmetry" mod. Returns the status line, or null when GPose or
    /// a cutscene began meanwhile (<see cref="Occupied"/>), so nothing was written.
    /// </summary>
    private async Task<string?> WriteFaceAsync(OnScreenObject actor, FaceAsymmetryPlan plan, IReadOnlyDictionary<string, NeckSeamSource> sources,
        CancellationToken token)
    {
        var encoded = await EncodeTexturesAsync(plan, token).ConfigureAwait(false);
        var records = FaceAsymmetryPlanner.Records(plan, encoded, sources);
        _busyText = "Reading the face mod's options";
        // Read before the write, which may map new files: nothing after a write that succeeded may fail.
        var optionWarnings = await OptionWarningsAsync(plan, sources).ConfigureAwait(false);
        // The records are the model, then the textures in the plan's order.
        List<byte[]> bytes = [plan.Model, .. plan.Textures.Select(job => encoded[job.GamePath])];
        var writes = PreviewModService.Writes(records.Zip(bytes));
        token.ThrowIfCancellationRequested();
        // The run started while the player was free; the write's reload and redraw would get in the way of what began since.
        if (await _framework.RunOnFrameworkThread(Occupied).ConfigureAwait(false))
            return null;
        _busyText = "Writing the face";
        var result = await _previews.WriteAsync(writes, actor.ObjectIndex, FixModName, FixModDescription,
            FixModName, Recheck, new HistoryNote(HistorySource.FaceAsymmetry, "Face asymmetry fix")).ConfigureAwait(false);
        var model = records[0].Source;
        return Status(result.Describe("Made automatically"),
            [.. result.Warnings, .. FaceAsymmetryPlanner.Warnings(model, records.Skip(1).Select(r => r.Source)), .. optionWarnings]);
    }

    /// <summary> The collection Penumbra draws the object with, on the framework thread; empty when it can't be read. </summary>
    private Guid CollectionOf(int objectIndex)
    {
        try
        {
            var (valid, _, (id, _)) = _penumbra.GetCollectionForObject.Invoke(objectIndex);
            return valid ? id : Guid.Empty;
        }
        catch (Exception e)
        {
            _log.Debug(e, "Could not read the collection of object {Index} for the face asymmetry.", objectIndex);
            return Guid.Empty;
        }
    }

    /// <summary> Has the texture tools encode the plan's textures in a temporary work folder; keyed by <see cref="FaceTextureJob.GamePath"/>. </summary>
    private async Task<Dictionary<string, byte[]>> EncodeTexturesAsync(FaceAsymmetryPlan plan, CancellationToken token)
    {
        _busyText = "Encoding the face textures";
        var encoded = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var work = Path.Combine(Path.GetTempPath(), "InstantEdit", "face-asymmetry", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            for (var i = 0; i < plan.Textures.Count; i++)
            {
                var job = plan.Textures[i];
                encoded[job.GamePath] = await EncodeAsync(job, $"{i}-{NeckSeamFixer.Label(job.Sampler)}", work, token).ConfigureAwait(false);
            }
        }
        finally
        {
            try { Directory.Delete(work, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.Debug(e, "Could not remove the face asymmetry work folder."); }
        }
        return encoded;
    }

    /// <summary>
    /// The planner's option warnings for each mod the face model or the plan's textures come from, read from
    /// the mod's metadata as it is now. A mod whose metadata can't be read gives none.
    /// </summary>
    private async Task<List<string>> OptionWarningsAsync(FaceAsymmetryPlan plan, IReadOnlyDictionary<string, NeckSeamSource> sources)
    {
        var model = sources.GetValueOrDefault(plan.ModelPath);
        var textures = plan.Textures.Select(job => (job.GamePath, Source: sources.GetValueOrDefault(PathRules.NormalizeGamePath(job.GamePath)))).ToList();
        var lines = new List<string>();
        foreach (var source in textures.Select(texture => texture.Source).Prepend(model).OfType<NeckSeamSource>()
                     .Where(s => s.IsModFile).DistinctBy(s => s.ModDirectory, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                // Located as applying locates it: the candidate root the file sits in, and the metadata there or beside a Files folder.
                var scan = await _sources.ResolveModScanAsync(source.ModDirectory, source.ModStableId).ConfigureAwait(false);
                var file = Path.GetFullPath(source.ActualPath);
                var root = scan?.CandidateRoots.FirstOrDefault(candidate =>
                    string.Equals(Path.GetFullPath(Path.Combine(candidate, source.RelativePath.Replace('/', Path.DirectorySeparatorChar))), file,
                        StringComparison.OrdinalIgnoreCase));
                if (root is null)
                    continue;
                var modRoot = File.Exists(Path.Combine(root, "meta.json")) || Directory.GetParent(root) is not { } parent ||
                              !File.Exists(Path.Combine(parent.FullName, "meta.json"))
                    ? root
                    : parent.FullName;
                var mappings = ModMetadata.ReadModMappings(modRoot);
                string? From(NeckSeamSource? drawn)
                    => drawn is { IsModFile: true } && string.Equals(drawn.ModDirectory, source.ModDirectory, StringComparison.OrdinalIgnoreCase) ? drawn.RelativePath : null;
                lines.AddRange(FaceAsymmetryPlanner.OptionWarnings(source.ModName,
                    [(plan.ModelPath, From(model)), .. textures.Select(texture => (texture.GamePath, From(texture.Source)))], mappings));
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
            {
                _log.Debug(e, "Could not read the options of {Mod} for the face asymmetry.", source.ModName);
            }
        }
        return lines;
    }

    /// <summary>
    /// Has the texture tools encode the widened texture in the original's format and mip setting. When
    /// the texture doubled in width, the right half copies the original unchanged but for its column 0 (see
    /// <see cref="FaceTextureMirror.Build"/>), so the original's own blocks go back in there, except the first column;
    /// a half-extent face's texture keeps its width and is encoded fresh.
    /// </summary>
    /// <param name="label">A name for the work files, unique within the run.</param>
    private async Task<byte[]> EncodeAsync(FaceTextureJob job, string label, string work, CancellationToken token)
    {
        var type = TextureType.RgbaTex;
        var mips = true;
        int? width = null;
        try
        {
            var header = TextureFiles.ReadOriginal(job.Original).Header;
            mips = header.Mips > 1;
            type = TextureFiles.OutputType(header.Format);
            width = header.Width;
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException)
        {
            // Formats the texture editor can't preserve are saved uncompressed.
        }
        var tga = Path.Combine(work, label + ".tga");
        var output = Path.Combine(work, label + ".tex");
        await File.WriteAllBytesAsync(tga, TgaImage.WriteBgra32(new RgbaImage(job.Image.Width, job.Image.Height, job.Image.Rgba)), token)
            .ConfigureAwait(false);
        await _textureBackend.ConvertAsync(tga, output, type, mips).ConfigureAwait(false);
        var bytes = await File.ReadAllBytesAsync(output, token).ConfigureAwait(false);
        _ = TextureFiles.ReadTex(bytes);
        if (width is { } originalWidth && job.Image.Width == 2 * originalWidth)
        {
            try { bytes = TextureFiles.KeepHalf(job.Original, bytes, originalWidth); }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException)
            {
                _log.Debug(e, "Could not keep the original blocks of {Label}, so the whole texture is re-encoded.", label);
            }
        }
        return bytes;
    }

    /// <summary> Discards a preview for the automatic mode (not the user's choice, so the face isn't left alone) and schedules the next run. </summary>
    /// <param name="model">The face model whose marks go, so the face is made again even with the same files; null to keep them.</param>
    private async Task DropAsync(PreviewMod preview, string? model)
    {
        _busyText = "Discarding the preview";
        var result = await _previews.DiscardAsync(preview).ConfigureAwait(false);
        if (!result.Removed)
            throw new IOException(Status(result.Message, result.Warnings));
        Store.Remove(preview.Id);
        if (model is not null)
        {
            bool cleared;
            lock (_lock)
                cleared = _automation.Cleared(model);
            if (cleared)
                SaveLeftAlone();
        }
        Schedule(SettleMs);
    }

    /// <summary>
    /// The setting changes Penumbra reported: one in the collection of the local player's preview, for
    /// a mod among the preview's sources or one that maps its face model or another of its files, discards the
    /// preview; the next run writes the face drawn then.
    /// </summary>
    private async Task SettingsChangedAsync(string actorName)
    {
        var changes = new List<(Guid Collection, string Mod)>();
        while (_settingChanges.TryDequeue(out var change))
            changes.Add(change);
        FaceKey? face = null;
        try
        {
            if (PreviewFor(actorName) is not { } preview || FilePath(preview, FaceAsymmetryPlanner.ModelKind) is not { } model)
                return;
            face = FaceOf(preview);
            var others = preview.Files.Where(f => f.Kind != FaceAsymmetryPlanner.ModelKind).Select(f => PathRules.NormalizeGamePath(f.GamePath)).ToList();
            var sourceMods = preview.Files.Select(f => f.Source).Where(s => s.IsModFile).Select(s => s.ModDirectory)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var mod in changes.Where(c => c.Collection == preview.CollectionId).Select(c => c.Mod ?? string.Empty).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                // The preview mod itself (enabled when made) and other tools' previews map the face's files too.
                if (mod.Length > 0 && HoldsPreview(mod))
                    continue;
                // No mod named: a change to many mods at once, which may change the face.
                var maps = mod.Length == 0 ||
                           !sourceMods.Contains(mod, StringComparer.OrdinalIgnoreCase) && await MapsAsync(mod, [model, .. others]).ConfigureAwait(false);
                if (!FaceAutomationState.Relevant(mod, sourceMods, maps))
                    continue;
                await DropAsync(preview, model).ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            _log.Warning(error, "Could not drop the face asymmetry preview after a mod change.");
            lock (_lock)
                _lastError = new FaceError(error.Message, face);
            Raise(AutomaticFailed, error.Message);
        }
        finally
        {
            _busyText = string.Empty;
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary> Whether a mod's files map one of the preview's game paths, in any of its options. </summary>
    private async Task<bool> MapsAsync(string mod, IReadOnlyList<string> paths)
    {
        var scan = await _sources.ResolveModScanAsync(mod, null).ConfigureAwait(false);
        return scan is not null && scan.CandidateRoots.Where(Directory.Exists).Any(root => paths.Any(path => ModMetadata.ModMapsGamePath(root, path)));
    }

    private bool HoldsPreview(string modDirectory) => Store.HoldsMod(modDirectory) || _otherPreviews.Any(store => store.HoldsMod(modDirectory));

    /// <summary> Penumbra reported a setting change, on its thread: kept for the next frame, which hands it to a worker. </summary>
    private void OnSettingChanged(Guid collection, string mod)
    {
        if (_config.AutoFaceAsymmetry)
            _settingChanges.Enqueue((collection, mod));
    }

    /// <summary> Penumbra resolved a path for a game object, on whichever thread loads it. The local player's face model schedules a run. Must stay cheap. </summary>
    private void OnResolved(nint gameObject, string gamePath, string resolvedPath)
    {
        if (gameObject == 0 || gameObject != Volatile.Read(ref _localPlayer) || !_config.AutoFaceAsymmetry ||
            !gamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) || !NeckSeamAnalyzer.IsFaceModel(gamePath))
            return;
        Schedule(SettleMs);
    }

    private void OnLogin()
    {
        if (_config.AutoFaceAsymmetry)
            Schedule(SettleMs);
    }

    private void Schedule(long delayMs) => Volatile.Write(ref _dueAt, Math.Max(1, Environment.TickCount64 + delayMs));

    /// <summary>
    /// Every frame: remembers the local player for <see cref="OnResolved"/>, follows the automatic
    /// mode's setting (turning it on looks at the face drawn now), and once the player is free hands
    /// reported setting changes, else a due run, to a worker.
    /// </summary>
    private void OnUpdate(IFramework framework)
    {
        var player = _objects.LocalPlayer;
        Volatile.Write(ref _localPlayer, player?.Address ?? 0);
        var automatic = _config.AutoFaceAsymmetry;
        if (automatic != _wasAutomatic)
        {
            _wasAutomatic = automatic;
            if (automatic)
            {
                Subscribe();
                Schedule(0);
            }
            else
            {
                Unsubscribe();
                Volatile.Write(ref _dueAt, 0);
                _settingChanges.Clear();
            }
        }
        // Other parts ticked make another face of the same files: the automatic mode looks at it again.
        var parts = Parts;
        if (parts != _wasParts)
        {
            _wasParts = parts;
            if (automatic)
                Schedule(0);
        }
        if (!automatic || Busy || player is null || !_clientState.IsLoggedIn || Occupied() || !_penumbra.Available)
            return;
        if (!_settingChanges.IsEmpty)
        {
            // The local player's preview, by the name On Screen gives it.
            if (Interlocked.CompareExchange(ref _busy, 1, 0) == 0)
                _ = Task.Run(() => SettingsChangedAsync(Actors.ActorLabels.You));
            return;
        }
        var due = Volatile.Read(ref _dueAt);
        if (due == 0 || Environment.TickCount64 < due || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return;
        // A load reported since due was read gets a run of its own after this one.
        Interlocked.CompareExchange(ref _dueAt, 0, due);
        _ = Task.Run(() => RunAsync(null, automatic: true));
    }

    /// <summary> GPose, cutscenes, zoning and combat, where the redraw a write brings would get in the way. </summary>
    private bool Occupied()
        => _clientState.IsGPosing || _condition[ConditionFlag.InCombat] || _condition[ConditionFlag.BetweenAreas] ||
           _condition[ConditionFlag.BetweenAreas51] || _condition[ConditionFlag.OccupiedInCutSceneEvent] ||
           _condition[ConditionFlag.WatchingCutscene] || _condition[ConditionFlag.WatchingCutscene78];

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
            _log.Warning(e, "Could not subscribe to Penumbra's resolved paths. Faces are made asymmetric when you turn on automatic mode or log in.");
        }
    }

    private void Unsubscribe()
    {
        _resolved?.Dispose();
        _resolved = null;
    }

    /// <summary>
    /// The captured face's model source and, for each of <paramref name="parts"/>, its materials' and their textures'
    /// (the skin's main material first), the files <see cref="FaceAutomationState.SourceHash"/> reads: textures swapped
    /// under an already split face run it again, and so does ticking another part.
    /// </summary>
    private static IEnumerable<PreviewSource> FaceSources(NeckSeamCaptured captured, NeckSeamModelInput face, FaceParts parts)
    {
        if (captured.Source(face.GamePath) is { } model)
            yield return model;
        var materials = new List<NeckSeamMaterialInput>();
        if (parts.HasFlag(FaceParts.Skin) && FaceAsymmetryPlanner.MainMaterial(face) is { } main)
            materials.Add(main);
        if (parts.HasFlag(FaceParts.Brows))
            materials.AddRange(FaceAsymmetryPlanner.BrowsMaterials(face));
        foreach (var input in materials)
        {
            if (captured.Source(input.GamePath) is { } material)
                yield return material;
            foreach (var texture in input.Textures.Keys.Order(StringComparer.OrdinalIgnoreCase))
                if (captured.Source(texture) is { } source)
                    yield return source;
        }
    }

    /// <summary> The parts the card's ticks ask for. </summary>
    private FaceParts Parts => (_config.FaceAsymmetrySkin ? FaceParts.Skin : FaceParts.None) | (_config.FaceAsymmetryBrows ? FaceParts.Brows : FaceParts.None);

    /// <summary>
    /// How much of a one-side texture's width the game's own face model at this path uses (0.5 or 1), for textures
    /// mirrored onto an already split face, whose model can't tell; 1 when that model can't be read.
    /// </summary>
    private float OneSideExtent(string modelPath)
    {
        try
        {
            return Read(modelPath) is { } bytes ? FaceAsymmetryPlanner.OneSideExtent(bytes) : 1f;
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentException or IndexOutOfRangeException)
        {
            _log.Debug(e, "Could not read the game's face model {Path} for the face asymmetry.", modelPath);
            return 1f;
        }
    }

    /// <summary> A preview's face: its model's game path, drawn from whichever file (the preview mod's while it is active). </summary>
    private static FaceKey? FaceOf(PreviewMod preview)
        => FilePath(preview, FaceAsymmetryPlanner.ModelKind) is { } model ? new FaceKey(model, null) : null;

    /// <summary> The preview's model and material records' sources, in that order. </summary>
    private static IEnumerable<PreviewSource> FaceSources(PreviewMod preview)
        => new[] { FaceAsymmetryPlanner.ModelKind, FaceAsymmetryPlanner.MaterialKind }.Select(kind => preview.Files.FirstOrDefault(f => f.Kind == kind)?.Source).OfType<PreviewSource>();

    private static string? FilePath(PreviewMod preview, string kind)
        => preview.Files.FirstOrDefault(f => f.Kind == kind) is { } file ? PathRules.NormalizeGamePath(file.GamePath) : null;

    /// <summary> The planner's warnings, from the preview's records: each names where its file lands. </summary>
    private static IReadOnlyList<string> Warnings(PreviewMod preview)
        => preview.Files.FirstOrDefault(f => f.Kind == FaceAsymmetryPlanner.ModelKind)?.Source is { } model
            ? FaceAsymmetryPlanner.Warnings(model, preview.Files.Where(f => f.Kind != FaceAsymmetryPlanner.ModelKind).Select(f => f.Source))
            : [];

    private static string Status(string message, IEnumerable<string> warnings) => string.Join(" ", warnings.Prepend(message));

    private void Raise(Action<string>? handler, string message)
    {
        try
        {
            handler?.Invoke(message);
        }
        catch (Exception e)
        {
            _log.Debug(e, "A face asymmetry listener failed.");
        }
    }

    /// <summary> The saved "left alone" marks; none, with a warning, when the file can't be read. </summary>
    private static IReadOnlyList<string> LoadLeftAlone(string path, IPluginLog log)
    {
        try
        {
            return File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.Warning(e, "Could not read the faces left alone by face asymmetry; starting without them.");
            return [];
        }
    }

    /// <summary> Writes the "left alone" marks next to a temporary file and moves it over, so a crash never leaves half a file. </summary>
    private void SaveLeftAlone()
    {
        IReadOnlyList<string> keys;
        lock (_lock)
            keys = _automation.LeftAloneKeys;
        var temporary = _leftAlonePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_leftAlonePath)!);
            DurableFile.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(keys));
            File.Move(temporary, _leftAlonePath, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); }
            catch (Exception) { /* a leftover .tmp is overwritten by the next save */ }
            _log.Warning(e, "Could not save the faces left alone by face asymmetry.");
        }
    }

    private byte[]? Read(string path)
    {
        try
        {
            if (Path.IsPathRooted(path))
            {
                var info = new FileInfo(path);
                return info.Exists && info.Length is > 0 and <= NeckSeamCapture.MaxFileBytes ? File.ReadAllBytes(info.FullName) : null;
            }
            return _data.GetFileAsync<FileResource>(PathRules.NormalizeGamePath(path), CancellationToken.None).GetAwaiter().GetResult()?.Data;
        }
        catch (Exception e)
        {
            _log.Debug(e, "Could not read {Path} for the face asymmetry.", path);
            return null;
        }
    }
}
