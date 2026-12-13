using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using InstantEdit.Services.Materials.Presets;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Studio.Services;

/// <summary>
/// One running (or finished) update of the mod. The worker only ever writes <see cref="Progress"/>
/// (an immutable snapshot swapped atomically), <see cref="Committing"/> and the task result; the
/// render thread only reads them. Nothing else is shared, so there is no field for the two threads
/// to race on.
/// </summary>
internal sealed class WriteJob
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly CancellationTokenSource _stop = new();
    private volatile WriteProgress _progress = new(0, 0, "Starting");
    private volatile bool _committing;

    public WriteJob(WriteRequest request)
    {
        Request = request;
        Task = System.Threading.Tasks.Task.Run(() => new ModWriter(this).Run(_cancel.Token, _stop.Token));
    }

    public WriteRequest       Request  { get; }
    public Task<WriteReport>  Task     { get; }
    public WriteProgress      Progress => _progress;
    public bool               IsDone   => Task.IsCompleted;

    /// <summary>
    /// Whether the update has started writing into the mod. Until then it has only read and
    /// converted, and stopping it leaves the mod exactly as it was; from then on it runs to the end.
    /// </summary>
    public bool Committing => _committing;

    /// <summary>Stops the update before it writes anything (a newer change is waiting). A conversion under way finishes first, and is kept for next time.</summary>
    public void Cancel() => _cancel.Cancel();

    /// <summary>Stops it as soon as it can, not waiting on Penumbra either: the plugin is going away.</summary>
    public void Stop()
    {
        _cancel.Cancel();
        _stop.Cancel();
    }

    internal void Report(WriteProgress progress) => _progress = progress;
    internal void BeginCommit() => _committing = true;
}

/// <summary>
/// Updates a mod open in Edit mode from the replacements set up for it: images converted to the
/// game's texture format (a .tex as it is), materials made here generated, every other file taken
/// unchanged — folded into the mod's meta.json, leaving everything else in the mod as it was.
///
/// It works in two steps. <b>Preparing</b> works out every file the replacements make and compares
/// each with what the last update wrote (the sidecar's ledger): a file asked for the same way is
/// left alone, whatever happened to it since — a material edited in Penumbra survives any number of
/// unrelated changes here — and only what changed is made again (converted, generated, read).
/// Nothing in the mod folder is touched while preparing, so an update can be stopped then.
/// <b>Committing</b> writes what changed: over this plugin's own file while it is still as written;
/// onto a material changed elsewhere by carrying over only the texture changes made here; and not
/// at all over anything else changed elsewhere, which waits for the user (see
/// <see cref="WriteConflict"/>). Then meta.json is read again, merged and written, and the new
/// ledger saved into the sidecar.
///
/// A file that cannot be made this time (its source went missing, a conversion failed) is not taken
/// out of the mod: what the mod has from before stays until it can be made again. Only what no
/// replacement asks for any more is taken back out.
///
/// A file only ever goes where nothing of the mod's own lives: if the place a file would naturally
/// go already holds a file this plugin did not write, it is written under "instant_edit\" instead and the
/// entry is pointed there, so the mod's own file survives (and comes back if the replacement goes).
///
/// Runs on a worker thread against a <see cref="WriteRequest"/> snapshot. Telling Penumbra to read
/// the mod again happens afterwards on the render thread.
/// </summary>
internal sealed class ModWriter
{
    /// <summary>An intent nothing produces: for a file that failed before its intent was known.</summary>
    private const string NoIntent = "?";

    private enum PlanState
    {
        /// <summary>Has to be written (made, if it has no content yet).</summary>
        Write,

        /// <summary>Asked for the way it was asked last time: the mod keeps it as it is.</summary>
        Unchanged,

        /// <summary>Could not be made this time: what the last update wrote stays.</summary>
        KeepPrevious,
    }

    /// <summary>One file an update puts into the mod: decided while preparing, written (or not) when committing.</summary>
    private sealed class Planned
    {
        public required string GamePath { get; init; }
        public required OptionRef Option { get; init; }
        public required string RelPath { get; init; }
        public required string Intent { get; set; }
        public LedgerFile? Previous { get; init; }

        /// <summary>The file the last update wrote is gone from the folder, while the mod still points at it.</summary>
        public bool Missing { get; init; }

        /// <summary>Other entries point at the file the last update wrote, so this one is written to a file of its own (<see cref="RelPath"/>).</summary>
        public bool Moved { get; init; }

        public PlanState State { get; set; }
        public Content? Content { get; set; }
        public MaterialRecipe? Material { get; set; }

        /// <summary>The replacement it is made for, when that one is made from a file outside the mod and is let go of once written (its file is backed up first).</summary>
        public ResourceReplacement? Adopts { get; init; }

        /// <summary>Written over a copy an earlier update made from a file of the user's own (see <see cref="StudioProject.AdoptedCopies"/>), not beside it.</summary>
        public bool ReusesCopy { get; init; }

        // What the report says about it.
        public required string Label { get; init; }
        public Target? Source { get; init; }
        public string? Detail { get; set; }

        public bool NeedsContent => State == PlanState.Write && Content == null;
    }

    /// <summary>What a file is made of: bytes in memory, or a file to copy (a converted texture in the cache, a source taken as it is).</summary>
    private sealed class Content
    {
        private string? _sha;

        private Content(byte[]? bytes, string? file)
        {
            Bytes = bytes;
            File  = file;
        }

        public byte[]? Bytes { get; }
        public string? File { get; }

        public static Content Of(byte[] bytes) => new(bytes, null);
        public static Content FromFile(string path) => new(null, path);

        public string Sha256 => _sha ??= Bytes != null ? Convert.ToHexString(SHA256.HashData(Bytes)) : HashFile(File!);
    }

    /// <summary>A material as it is made here: its shader package and the texture of each role — what is carried over onto a copy changed elsewhere.</summary>
    private sealed record MaterialRecipe(string Shader, IReadOnlyDictionary<TextureType, string> Textures)
    {
        public LedgerMaterial ToLedger() => new()
        {
            Shader   = Shader,
            Textures = Textures.ToDictionary(t => t.Key.ToString(), t => t.Value),
        };
    }

    private readonly WriteJob _job;
    private readonly WriteRequest _req;
    private readonly TextureCache _textures;
    private readonly WriteOutput _output = new();
    private readonly List<Planned> _files = new();

    /// <summary>Entries this update takes out of their option (see <see cref="ResourceReplacement.Removes"/>).</summary>
    private readonly List<OutputFile> _removals = new();

    /// <summary>What the mod was last updated with.</summary>
    private WriteLedger _previous = new();

    /// <summary>Its files, by <see cref="WriteConflict.KeyFor"/>.</summary>
    private readonly Dictionary<string, LedgerFile> _previousFiles = new(StringComparer.Ordinal);

    /// <summary>Every place this update writes to (relative-path keys), and the entry (<see cref="WriteConflict.KeyFor"/>) writing it.</summary>
    private readonly Dictionary<string, string> _claimed = new(StringComparer.Ordinal);

    /// <summary>Places the last update wrote to, and the entry each was written for; only that entry may write there again.</summary>
    private Dictionary<string, string> _owned = new(StringComparer.Ordinal);

    /// <summary>Every mod-relative path meta.json pointed at when the update was asked for.</summary>
    private HashSet<string> _inUse = new(StringComparer.Ordinal);

    /// <summary>For each of those paths, the entries (<see cref="WriteConflict.KeyFor"/>) pointing at it.</summary>
    private readonly Dictionary<string, HashSet<string>> _mappedBy = new(StringComparer.Ordinal);

    private WriteReport _report = null!;
    private string _modPath = string.Empty;
    private int _done;
    private int _total;

    /// <summary>The last Auto texture was written uncompressed without being checked; <see cref="Provide"/> takes it.</summary>
    private bool _autoUnchecked;

    /// <summary>The replacement being prepared, and whether it is made from a file outside the mod (see <see cref="SourceLinks"/>).</summary>
    private ResourceReplacement? _current;
    private bool _currentAdopts;

    /// <summary>
    /// The backup of what the files made from outside the mod change: they are let go of once written,
    /// so this is how the user undoes them. Null when there is none to take.
    /// </summary>
    private Backups.BackupOperation? _adoption;

    /// <summary>Whether any file made from outside the mod was written: a backup with only meta.json in it is not recorded.</summary>
    private bool _adoptedWritten;

    /// <summary>Stops the update between steps, before it writes anything.</summary>
    private CancellationToken _cancel;

    /// <summary>Also stops waiting on Penumbra: the plugin is going away.</summary>
    private CancellationToken _stop;

    public ModWriter(WriteJob job)
    {
        _job = job;
        _req = job.Request;
        _textures = new TextureCache(_req.CacheDirectory);
    }

    public WriteReport Run(CancellationToken cancel, CancellationToken stop)
    {
        _cancel = cancel;
        _stop = stop;
        _modPath = _req.ModPath;
        var snapshot = _req.Meta;
        var report = _report = new WriteReport
        {
            ModName    = string.IsNullOrWhiteSpace(snapshot.Name) ? _req.ModFolderName : snapshot.Name,
            ModPath    = _modPath,
            FolderName = _req.ModFolderName,
            Revision   = _req.Revision,
        };
        var clock = Stopwatch.StartNew();

        try
        {
            if (!Directory.Exists(_modPath))
                throw new DirectoryNotFoundException("the mod folder is missing");

            LoadPrevious();
            _total = 1 + _req.Replacements.Count;   // meta.json, replacements

            // ── Prepare: nothing in the mod folder changes ──────────────────
            PrepareReplacements(snapshot);

            // ── Commit: from here on, it runs to the end ────────────────────
            cancel.ThrowIfCancellationRequested();
            Commit();
        }
        catch (OperationCanceledException) when (!_job.Committing)
        {
            report.Cancelled = true;
        }
        catch (Exception ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Updating {0} stopped", _req.ModFolderName);
            report.FatalError = ex.Message;
        }

        _textures.Prune();
        report.Duration   = clock.Elapsed;
        report.FinishedAt = DateTime.UtcNow;
        _job.Report(new WriteProgress(_total, _total, report.Cancelled ? "Stopped" : "Done"));

        if (report.ChangedMod || report.FatalError != null || report.Conflicts.Count > 0)
            StudioServices.Log.Information("[Studio] Updated {0}: {1}", _req.ModFolderName, report.Summary());
        return report;
    }

    /// <summary>
    /// What the mod was last updated with: the sidecar's own copy (an update of this mod may have
    /// finished after the request was taken), else the one the session had.
    /// </summary>
    private void LoadPrevious()
    {
        _previous = StudioProjectStore.LoadLedger(_modPath) ?? _req.PreviousLedger;
        foreach (var file in _previous.Files)
            _previousFiles[WriteConflict.KeyFor(OptionRef.Parse(file.Option), file.GamePath)] = file;
        _owned = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in _previous.Files.Where(f => !f.Removed))
            _owned.TryAdd(PathNormalizer.RelKey(file.RelPath), WriteConflict.KeyFor(OptionRef.Parse(file.Option), file.GamePath));
        _inUse = _req.Meta.ReferencedRelKeys();
        foreach (var file in _req.Meta.AllFiles().Where(f => !f.IsAbsolute))
        {
            var rel = PathNormalizer.RelKey(file.RelPath);
            if (!_mappedBy.TryGetValue(rel, out var entries))
                _mappedBy[rel] = entries = new HashSet<string>(StringComparer.Ordinal);
            entries.Add(WriteConflict.KeyFor(file.Option, file.GamePath));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Planning
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Plans one file: where it goes in the mod folder, and whether this update has anything to
    /// write for it — <see cref="Planned.NeedsContent"/> says whether the caller should make it.
    /// A later plan for the same entry replaces an earlier one.
    /// </summary>
    private Planned Plan(string gamePath, OptionRef option, string preferredRel, string intent, string label, Target? source)
    {
        var entry = WriteConflict.KeyFor(option, gamePath);
        _previousFiles.TryGetValue(entry, out var previous);
        if (previous is { Removed: true })
            previous = null;   // a removal wrote no file; the merge carries what the entry pointed at before
        bool reuses = false;
        if (previous == null && _currentAdopts && AdoptedCopyAt(entry, option, gamePath) is { } copy)
        {
            // The mod's own copy of an earlier pick here: written over in place (backed up first), with
            // no hash to check, as a file replaced in the mod is.
            previous = new LedgerFile { GamePath = gamePath, Option = option.Serialize(), RelPath = copy };
            reuses = true;
        }
        _removals.RemoveAll(r => r.Option == option && PathNormalizer.SameGamePath(r.GamePath, gamePath));
        string rel;
        bool moved = false;
        if (previous != null && PathNormalizer.IsSafeRel(previous.RelPath))
        {
            var key = PathNormalizer.RelKey(previous.RelPath);
            if (_mappedBy.TryGetValue(key, out var mappedBy) && mappedBy.Any(e => e != entry))
            {
                // Other entries point at it too (a duplicate clean-up elsewhere re-pointed them): it stays
                // theirs as it is, and this entry gets a file of its own. No entry here takes the old place.
                _claimed[key] = string.Empty;
                rel = Place(preferredRel, entry);
                moved = true;
            }
            else
            {
                // Where it was written before, so it stays put however the mod's own files moved.
                rel = previous.RelPath;
                _claimed.TryAdd(key, entry);
            }
        }
        else
        {
            rel = Place(preferredRel, entry);
        }

        _files.RemoveAll(p => p.Option == option && PathNormalizer.SameGamePath(p.GamePath, gamePath));

        bool missing = previous != null && !File.Exists(Disk(previous.RelPath)) && _inUse.Contains(PathNormalizer.RelKey(previous.RelPath));
        bool same = previous?.Intent != null && previous.Intent == intent;
        var plan = new Planned
        {
            GamePath = gamePath,
            Option   = option,
            RelPath  = rel,
            Intent   = intent,
            Previous = previous,
            Missing  = missing,
            Moved    = moved,
            State    = same && !missing ? PlanState.Unchanged : PlanState.Write,
            Label    = label,
            Source   = source,
            Adopts   = _currentAdopts ? _current : null,
            ReusesCopy = reuses,
        };
        _files.Add(plan);
        return plan;
    }

    /// <summary>
    /// The copy an earlier update left at this entry (see <see cref="StudioProject.AdoptedCopies"/>),
    /// while the option still points at it and no other entry does. Null otherwise.
    /// </summary>
    private string? AdoptedCopyAt(string entry, OptionRef option, string gamePath)
    {
        var copy = _req.Sidecar.AdoptedCopies.FirstOrDefault(c => WriteConflict.KeyFor(OptionRef.Parse(c.Option), c.GamePath) == entry);
        if (copy == null || !PathNormalizer.IsSafeRel(copy.RelPath)
            || !_req.Meta.TryGetFile(option, gamePath, out var rel) || !PathNormalizer.SameRel(rel, copy.RelPath))
            return null;
        var key = PathNormalizer.RelKey(copy.RelPath);
        if (_mappedBy.TryGetValue(key, out var mappedBy) && mappedBy.Any(e => e != entry) || _owned.ContainsKey(key))
            return null;
        return copy.RelPath;
    }

    /// <summary>
    /// Hands a planned file what it is made of. A file last written by a version that kept no intent
    /// is compared by its bytes instead: the same bytes as were written then mean nothing changed.
    /// </summary>
    private void Provide(Planned plan, Content content, string? detail = null)
    {
        plan.Content = content;
        plan.Detail  = detail;

        // Auto wrote it uncompressed without checking (no Penumbra, or it failed): kept under an
        // intent no plan asks for, so the next update tries Auto again.
        if (_autoUnchecked)
        {
            _autoUnchecked = false;
            plan.Intent    = $"{plan.Intent}#unchecked";
        }

        if (plan.Previous is { Intent: null } previous && !plan.Missing && previous.Sha256.Length > 0
            && SameHash(previous.Sha256, content.Sha256))
        {
            plan.State   = PlanState.Unchanged;
            plan.Content = null;
        }
    }

    /// <summary>
    /// The file could not be made this time. Whatever the mod has there from the last update stays,
    /// rather than being taken out. Returns whether there is such a thing.
    /// </summary>
    private bool Fail(Planned plan, string error)
    {
        bool keeps = plan.Previous != null && !plan.Missing && !plan.ReusesCopy;
        _report.Add(WriteOutcome.Failed, plan.Label, plan.GamePath, keeps ? $"{error} — keeping the existing file" : error, plan.Source);

        if (keeps)
        {
            plan.State   = PlanState.KeepPrevious;
            plan.Content = null;
        }
        else
        {
            _files.Remove(plan);
        }
        return keeps;
    }

    /// <summary>What a file made from <paramref name="source"/> is asked for as: the file as it is now (path, size, timestamp) and the settings that shape the result.</summary>
    private static string Intent(string kind, string source, params object[] settings)
        => $"{kind}:{TextureCache.KeyFor(source, settings)}";

    /// <summary>What a generated file is asked for as: the bytes it comes out as.</summary>
    private static string Generated(string kind, byte[] bytes)
        => $"{kind}:{Convert.ToHexString(SHA256.HashData(bytes))[..32].ToLowerInvariant()}";

    /// <summary>A texture made from an image (or a .tex taken as it is). Auto's result also depends on how the texture is read.</summary>
    private static string TextureIntent(string source, TextureCompression compression, IReadOnlyList<TextureUse> uses)
        => TextureSources.IsTex(source) ? Recompresses(source, compression) ? Intent("retex", source, compression) : Intent("copy", source)
            : compression == TextureCompression.Auto ? Intent("tex", source, compression, AutoCompression.KeyOf(uses))
            : Intent("tex", source, compression);

    /// <summary>
    /// Whether a .tex is written at another format than it has: its slot asks for one (not Auto) that
    /// differs from the file's. Otherwise it is copied as it is.
    /// </summary>
    private static bool Recompresses(string texPath, TextureCompression compression)
        => compression != TextureCompression.Auto && TexHeader.TryRead(texPath, out var head) && CompressionOf(head.Format) != compression;

    /// <summary>The compression a .tex format is, as the slots name them; null for a format no slot writes.</summary>
    private static TextureCompression? CompressionOf(uint format) => format switch
    {
        0x1450 or 0x1451 => TextureCompression.None,
        0x3431           => TextureCompression.Bc3,
        0x6230           => TextureCompression.Bc5,
        0x6432           => TextureCompression.Bc7,
        _                => null,
    };

    /// <summary>A texture slot of a material made here: its placeholder, or its image.</summary>
    private string SlotIntent(TextureSlot tex, IReadOnlyList<TextureUse> uses, ShaderType shader, float opacityScale = 1f)
    {
        if (!tex.UseWhiteDummy)
            return TextureIntent(AlphaNormal.SourceOf(tex, _req.CacheDirectory, out _, out _, shader, opacityScale) ?? tex.SourcePath, tex.Compression, uses);

        var option = DummyTextureLibrary.Resolve(tex.Type, tex.DummyPreset);
        return $"dummy:{TextureCache.KeyForGenerated(option, DummyTextureLibrary.Size, TextureCompressionInfo.ForPlaceholder(tex.Compression))}";
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Where files go
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The relative path a file goes to: <paramref name="preferredRel"/>, unless a file this plugin
    /// did not write already lives there — then under "instant_edit\", so the mod's own file is left alone.
    /// A place this plugin writes (or wrote) for another entry is passed over too: two options whose
    /// names come out the same as folders ("Red" and "red", "A/B" and "A_B") get places of their own.
    /// </summary>
    private string Place(string preferredRel, string entry)
    {
        var rel = PathNormalizer.RelPathForMeta(preferredRel);
        if (!PathNormalizer.IsSafeRel(rel))
            throw new InvalidOperationException($"cannot write outside the mod folder ({preferredRel})");

        for (int attempt = 0; ; attempt++)
        {
            string candidate;
            if (attempt == 0)
                candidate = rel;
            else if (attempt == 1)
                candidate = $"instant_edit\\{rel}";
            else
            {
                var dir  = Path.GetDirectoryName(rel) ?? string.Empty;
                var stem = Path.GetFileNameWithoutExtension(rel);
                var ext  = Path.GetExtension(rel);
                candidate = dir.Length > 0 ? $"instant_edit\\{dir}\\{stem}_{attempt}{ext}" : $"instant_edit\\{stem}_{attempt}{ext}";
            }

            var key = PathNormalizer.RelKey(candidate);
            bool free = _claimed.TryGetValue(key, out var claimedBy)
                ? claimedBy == entry
                : _owned.TryGetValue(key, out var ownedBy) ? ownedBy == entry : !File.Exists(Disk(candidate));
            if (free)
            {
                _claimed[key] = entry;
                return candidate;
            }
        }
    }

    private string Disk(string rel) => PathNormalizer.ToDiskPath(_modPath, rel);

    /// <summary>Where a replacement naturally goes: at its game path for the default files, in a folder per option otherwise.</summary>
    internal static string ReplacementRel(PenumbraModMeta meta, string gamePath, OptionRef option)
    {
        var path = PathNormalizer.GamePath(gamePath).Replace('/', '\\');
        if (option.IsDefault)
            return path;
        var group = meta.FindGroupView(option.Group)?.Name ?? "group";
        return $"{PathNormalizer.SafeSegment(group)}\\{PathNormalizer.SafeSegment(meta.OptionName(option))}\\{path}";
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Replaced and added resources
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Every replacement: images converted to the game's texture format (a .tex as it is), every
    /// other file taken unchanged. Each goes to its own place in the mod and the option's entry is
    /// pointed at it; the file it replaces stays where it was.
    /// </summary>
    private void PrepareReplacements(PenumbraModMeta meta)
    {
        foreach (var replacement in _req.Replacements)
        {
            Checkpoint();
            _current       = replacement;
            _currentAdopts = SourceLinks.LinksOutside(replacement, _modPath);
            var option   = OptionRef.Parse(replacement.Option);
            var gamePath = replacement.GamePath;
            var label    = Path.GetFileName(gamePath);
            var target   = new Target(TargetKind.Resource, Path: gamePath, Option: replacement.Option);
            Step(label);

            if (!meta.OptionExists(option))
            {
                _report.Add(WriteOutcome.Failed, label, gamePath, "its option is no longer in the mod", target);
                continue;
            }
            // A game path with ".." in it would be written outside the mod folder (Place refuses it):
            // only this replacement fails, the rest of the update goes ahead.
            if (!PathNormalizer.IsSafeRel(PathNormalizer.GamePath(gamePath)))
            {
                _report.Add(WriteOutcome.Failed, label, gamePath, "invalid game path: would write outside the mod folder", target);
                continue;
            }
            if (replacement.Removes)
            {
                PrepareRemoval(meta, option, gamePath, label, target);
                continue;
            }
            if (replacement.Generated is { } generated)
            {
                switch (generated.Kind)
                {
                    case GeneratedKind.Model:
                        PrepareGeneratedModel(meta, replacement, generated, option, gamePath, target);
                        break;
                    case GeneratedKind.DummyModel:
                        PrepareDummyModel(meta, generated, option, gamePath, target);
                        break;
                    case GeneratedKind.Texture:
                        PrepareSlotTexture(meta, generated, option, gamePath, target);
                        break;
                }
                continue;
            }
            if (replacement.Authored is { } authored)
            {
                PrepareAuthoredMaterial(meta, replacement, authored, option, gamePath, target);
                continue;
            }
            if (replacement.ReassignsMaterials && ResourceKinds.FromGamePath(gamePath) == ResourceKind.Model)
            {
                PrepareReassignedModel(meta, replacement, option, gamePath, target);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(replacement.GameSource))
            {
                PrepareGameCopy(meta, replacement, option, gamePath, label, target);
                continue;
            }

            var source = replacement.SourcePath;
            if (string.IsNullOrWhiteSpace(source))
            {
                _report.Add(WriteOutcome.Skipped, label, gamePath, "no file set", target);
                continue;
            }

            bool texture = ResourceKinds.IsTexturePath(gamePath);
            var uses = texture && replacement.Compression == TextureCompression.Auto ? AutoCompression.UsesFor(gamePath, source) : Array.Empty<TextureUse>();
            var plan = Plan(gamePath, option, ReplacementRel(meta, gamePath, option),
                texture ? TextureIntent(source, replacement.Compression, uses) : Intent("copy", source), label, target);
            if (!plan.NeedsContent)
                continue;

            if (!File.Exists(source))
            {
                Fail(plan, $"file not found ({source})");
                continue;
            }

            var how   = replacement.IsNew ? "added" : "replaced";
            var where = option.IsDefault ? string.Empty : $" · {meta.OptionLabel(option)}";
            if (texture)
            {
                if (!ConvertTexture(source, replacement.Compression, uses, label, out var content, out var error, out var detail))
                {
                    Fail(plan, error);
                    continue;
                }
                Provide(plan, content, $"{how} from {detail} → {plan.RelPath}{where}");
            }
            else
            {
                Provide(plan, Content.FromFile(source), $"{how} from {Path.GetFileName(source)}, copied unchanged → {plan.RelPath}{where}");
            }
        }
    }

    /// <summary>
    /// A game file copied to another game path (<see cref="ResourceReplacement.GameSource"/>): an item's
    /// effect, which the game only loads from the set's own effect folder.
    /// </summary>
    private void PrepareGameCopy(PenumbraModMeta meta, ResourceReplacement replacement, OptionRef option, string gamePath, string label, Target target)
    {
        var name  = Path.GetFileName(replacement.GameSource);
        var bytes = _req.Vanilla?.TryReadBytes(PathNormalizer.GamePath(replacement.GameSource));
        var plan  = Plan(gamePath, option, ReplacementRel(meta, gamePath, option), bytes != null ? Generated("copy", bytes) : NoIntent, label, target);
        if (bytes == null)
        {
            Fail(plan, $"could not read the game's {name}");
            return;
        }
        if (!plan.NeedsContent)
            return;

        var how   = replacement.IsNew ? "added" : "replaced";
        var where = option.IsDefault ? string.Empty : $" · {meta.OptionLabel(option)}";
        Provide(plan, Content.Of(bytes), $"{how} from the game's {name}, copied unchanged → {plan.RelPath}{where}");
    }

    /// <summary>
    /// Takes the option's entry at a game path out of the mod. No file is written or deleted: the
    /// mod's own file stays on disk, and the merge puts the entry back when the removal goes.
    /// </summary>
    private void PrepareRemoval(PenumbraModMeta meta, OptionRef option, string gamePath, string label, Target target)
    {
        _files.RemoveAll(p => p.Option == option && PathNormalizer.SameGamePath(p.GamePath, gamePath));
        _removals.RemoveAll(r => r.Option == option && PathNormalizer.SameGamePath(r.GamePath, gamePath));
        _removals.Add(new OutputFile
        {
            GamePath = gamePath,
            RelPath  = string.Empty,
            Option   = option,
            Removes  = true,
            Ledger   = new LedgerFile { GamePath = gamePath, Option = option.Serialize(), Removed = true },
        });
        var where = option.IsDefault ? string.Empty : $" · {meta.OptionLabel(option)}";
        _report.Add(WriteOutcome.Ok, label, gamePath, $"removed from the mod{where}", target);
    }

    /// <summary>
    /// A model the builder writes: its meshes pointed at the item's materials and its hair meshes
    /// given a second UV map, as a build writes it (<see cref="ModelFiles.Make"/>). Made from the
    /// user's file or the mod's own; the mod's own file is never written over.
    /// </summary>
    private void PrepareGeneratedModel(PenumbraModMeta meta, ResourceReplacement replacement, GeneratedFile generated, OptionRef option,
        string gamePath, Target target)
    {
        var label = Path.GetFileName(gamePath);
        var source = replacement.SourcePath;
        if (string.IsNullOrWhiteSpace(source))
        {
            _report.Add(WriteOutcome.Skipped, label, gamePath, "no file set", target);
            return;
        }

        byte[]? bytes = null;
        string? error = null;
        try
        {
            bytes = File.ReadAllBytes(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = File.Exists(source) ? $"could not be read ({ex.Message})" : $"file not found ({source})";
        }

        var made = bytes != null ? ModelFiles.Make(bytes, generated.Links, generated.WrittenNames, generated.HairNames) : default;
        var plan = Plan(gamePath, option, ReplacementRel(meta, gamePath, option),
            bytes != null && !made.Failed ? Generated("mdl", made.Bytes) : NoIntent, label, target);
        if (bytes == null)
        {
            Fail(plan, error!);
            return;
        }
        if (made.Failed)
        {
            Fail(plan, made.Detail ?? "could not assign the item's materials");
            return;
        }
        if (!plan.NeedsContent)
            return;

        var how   = replacement.IsNew ? "added" : "replaced";
        var where = option.IsDefault ? string.Empty : $" · {meta.OptionLabel(option)}";
        Provide(plan, Content.Of(made.Bytes), $"{how} from {Path.GetFileName(source)}{(made.Detail != null ? $", {made.Detail}" : string.Empty)} → {plan.RelPath}{where}");
    }

    /// <summary>A dummy model: the game's model at <see cref="GeneratedFile.BaseModelPath"/> with one empty mesh part per material of the item.</summary>
    private void PrepareDummyModel(PenumbraModMeta meta, GeneratedFile generated, OptionRef option, string gamePath, Target target)
    {
        var label = Path.GetFileName(gamePath);
        byte[]? made = null;
        string? error = null;
        if (generated.WrittenNames.Count == 0)
        {
            error = "a dummy model needs at least one material";
        }
        else if (_req.Vanilla?.TryReadBytes(PathNormalizer.GamePath(generated.BaseModelPath)) is not { } game)
        {
            error = "could not read the game model";
        }
        else
        {
            try
            {
                made = DummyModelBuilder.Build(VanillaModelReader.Read(game), generated.WrittenNames);
            }
            catch (Exception ex)
            {
                error = $"could not be generated ({ex.Message})";
            }
        }

        var plan = Plan(gamePath, option, ReplacementRel(meta, gamePath, option), made != null ? Generated("mdl", made) : NoIntent, label, target);
        if (made == null)
        {
            Fail(plan, error!);
            return;
        }
        if (plan.NeedsContent)
            Provide(plan, Content.Of(made), $"generated: the game's skeleton with {generated.WrittenNames.Count} empty mesh part(s) → {plan.RelPath}");
    }

    /// <summary>A texture of a material the builder makes, from its slot: placeholder, made mask, alpha overlay or image, as a build makes it.</summary>
    private void PrepareSlotTexture(PenumbraModMeta meta, GeneratedFile generated, OptionRef option, string gamePath, Target target)
    {
        var label = Path.GetFileName(gamePath);
        if (generated.Slot is not { } slot)
        {
            _report.Add(WriteOutcome.Skipped, label, gamePath, "no texture set", target);
            return;
        }
        if (generated.Dyeable is { } dyeable)
        {
            PrepareDyeableTexture(meta, generated, slot, dyeable, option, gamePath, target);
            return;
        }
        if (!slot.UseWhiteDummy && !(slot.UseMadeMask && slot.Type == TextureType.Mask) && string.IsNullOrWhiteSpace(slot.SourcePath))
        {
            _report.Add(WriteOutcome.Skipped, label, gamePath, "no image set", target);
            return;
        }

        var uses = slot.Compression == TextureCompression.Auto ? AutoCompression.UsesFor(slot.Type, generated.Shader, null) : Array.Empty<TextureUse>();
        if (generated.OpacityFrom.Length > 0)
        {
            // A normal of a material made dyeable: the diffuse's alpha in its blue, unless the diffuse is fully opaque.
            var opacity = DyeableBuild.OpacityNormal(slot, generated.OpacityFrom, _req.CacheDirectory, generated.OpacityScale, out var opacityError);
            if (opacity == null && opacityError.Length > 0)
            {
                Fail(Plan(gamePath, option, ReplacementRel(meta, gamePath, option), NoIntent, label, target), opacityError);
                return;
            }
            if (opacity != null)
            {
                var made = Plan(gamePath, option, ReplacementRel(meta, gamePath, option), TextureIntent(opacity, slot.Compression, uses), label, target);
                if (!made.NeedsContent)
                    return;
                if (!ConvertTexture(opacity, slot.Compression, uses, label, out var content, out var error, out var detail))
                {
                    Fail(made, error);
                    return;
                }
                Provide(made, content, $"{DyeableBuild.Note(slot, generated.OpacityFrom)}: {detail}");
                return;
            }
        }

        var plan = Plan(gamePath, option, ReplacementRel(meta, gamePath, option), SlotIntent(slot, uses, generated.Shader, generated.OpacityScale), label, target);
        MakeTexture(plan, slot, uses, generated.Shader, string.Empty, generated.OpacityScale);
    }

    /// <summary>
    /// The index or shaded mask of a material made dyeable, from its diffuse's analysis, as a build makes them. Written
    /// as made: neither goes through Auto. Asked for by the dyeable source and its files as they are now.
    /// </summary>
    private void PrepareDyeableTexture(PenumbraModMeta meta, GeneratedFile generated, TextureSlot slot, DyeableBuildSource dyeable, OptionRef option,
        string gamePath, Target target)
    {
        var label = Path.GetFileName(gamePath);
        bool index = slot.Type == TextureType.Index;
        var key = DyeableBuild.StampedKey(dyeable);
        var intent = index ? $"dyeindex:{TextureCache.KeyForGenerated(key)}"
            : $"dyemask:{TextureCache.KeyForGenerated(key, slot.UseVariants ? "none" : SlotIntent(slot, Array.Empty<TextureUse>(), generated.Shader))}";
        var plan = Plan(gamePath, option, ReplacementRel(meta, gamePath, option), intent, label, target);
        if (!plan.NeedsContent)
            return;

        if (DyeableBuild.Analyze(dyeable, out var error) is not { } result)
        {
            Fail(plan, error);
            return;
        }
        var bytes = index ? DyeableBuild.IndexTex(result) : DyeableBuild.MaskOf(slot, result, _req.CacheDirectory, generated.Shader, out error);
        if (bytes == null)
        {
            Fail(plan, error);
            return;
        }
        Provide(plan, Content.Of(bytes), DyeableBuild.Note(slot, dyeable.DiffusePath));
    }

    /// <summary>
    /// A model whose material slots are pointed at other materials: the file of the user's own when
    /// one is set, else the mod's own model at this path, else the game's — with those slots' names
    /// rewritten, and everything else of the file kept byte for byte.
    /// </summary>
    private void PrepareReassignedModel(PenumbraModMeta meta, ResourceReplacement replacement, OptionRef option, string gamePath, Target target)
    {
        var label = Path.GetFileName(gamePath);
        var names = replacement.MaterialNames.Select(n => string.IsNullOrWhiteSpace(n) ? null : n.Trim()).ToList();
        bool perMesh = replacement.MaterialNamesPerMesh;
        var namesKey = (perMesh ? "mesh:" : string.Empty) + string.Join(",", names.Select(n => n ?? string.Empty));

        string? file = null;
        string from;
        if (!string.IsNullOrWhiteSpace(replacement.SourcePath))
        {
            file = replacement.SourcePath;
            from = Path.GetFileName(file);
        }
        else if (OwnFile(meta, option, gamePath) is { } own)
        {
            file = own;
            from = "the mod's own model";
        }
        else
        {
            from = "the game's own model";
        }

        var intent = file != null
            ? Intent("mdl", file, namesKey)
            : $"mdl:{TextureCache.KeyForGenerated("game", PathNormalizer.GamePath(gamePath), namesKey)}";
        var plan = Plan(gamePath, option, ReplacementRel(meta, gamePath, option), intent, label, target);
        if (!plan.NeedsContent)
            return;

        byte[]? bytes;
        if (file != null)
        {
            if (!File.Exists(file))
            {
                Fail(plan, $"file not found ({file})");
                return;
            }
            bytes = File.ReadAllBytes(file);
        }
        else
        {
            bytes = _req.Vanilla?.TryReadBytes(PathNormalizer.GamePath(gamePath));
        }
        if (bytes == null)
        {
            Fail(plan, "neither the mod nor the game has this model");
            return;
        }

        byte[] rewritten;
        try
        {
            // By mesh: meshes sharing a slot that now load different materials get that slot split.
            rewritten = perMesh ? ModelMaterialRewriter.RewriteMeshes(bytes, names) : ModelMaterialRewriter.Rewrite(bytes, names);
            var loads = perMesh ? ModelMaterialRewriter.ReadMeshMaterialsStrict(rewritten) : ModelMaterialRewriter.ReadMaterialsStrict(rewritten);
            for (int i = 0; i < names.Count && i < loads.Count; i++)
            {
                if (names[i] != null && !string.Equals(loads[i], names[i], StringComparison.Ordinal))
                {
                    Fail(plan, perMesh ? $"mesh {i} would not load {names[i]} in the rewritten model"
                                       : $"material slot {i + 1} would not load {names[i]} in the rewritten model");
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Fail(plan, $"could not reassign materials ({ex.Message})");
            return;
        }

        int changed = names.Count(n => n != null);
        var how   = replacement.IsNew ? "added" : "replaced";
        var where = option.IsDefault ? string.Empty : $" · {meta.OptionLabel(option)}";
        Provide(plan, Content.Of(rewritten), $"{how} from {from}, {changed} {(perMesh ? "mesh(es)" : "material slot(s)")} reassigned → {plan.RelPath}{where}");
    }

    /// <summary>
    /// The mod's own file at a game path in an option, on disk: what the entry pointed at before this
    /// plugin repointed it, or what it points at now when this plugin never wrote there. Null when the
    /// entry is this plugin's own addition, or the option has nothing there.
    /// </summary>
    private string? OwnFile(PenumbraModMeta meta, OptionRef option, string gamePath)
    {
        string? rel;
        if (_previousFiles.TryGetValue(WriteConflict.KeyFor(option, gamePath), out var previous))
            rel = previous.OriginalRelPath;
        else if (!meta.TryGetFile(option, gamePath, out rel) || _owned.ContainsKey(PathNormalizer.RelKey(rel)))
            rel = null;

        if (string.IsNullOrEmpty(rel) || !PathNormalizer.IsSafeRel(rel))
            return null;
        var full = Disk(rel);
        return File.Exists(full) ? full : null;
    }

    /// <summary>
    /// The mod's own file at a game path in another place than <paramref name="option"/>: the one in <paramref name="copiedFrom"/>
    /// (the option the copy was copied from) first, then the default files', then the options' in order. An option's own copy of a
    /// material, written there for the first time or moved there, starts from it.
    /// </summary>
    private string? OwnFileElsewhere(PenumbraModMeta meta, OptionRef option, string gamePath, string? copiedFrom)
    {
        if (copiedFrom != null && OptionRef.Parse(copiedFrom) is var from && from != option && OwnFile(meta, from, gamePath) is { } copied)
            return copied;
        if (!option.IsDefault && OwnFile(meta, OptionRef.Default, gamePath) is { } inDefault)
            return inDefault;
        foreach (var other in meta.AllFiles().Where(f => !f.Option.IsDefault && f.Option != option && PathNormalizer.SameGamePath(f.GamePath, gamePath))
                     .Select(f => f.Option).Distinct().ToList())
            if (OwnFile(meta, other, gamePath) is { } found)
                return found;
        return null;
    }

    /// <summary>The file the mod serves at a game path now, in an option or else its default files — whoever wrote it.</summary>
    private string? CurrentFile(PenumbraModMeta meta, OptionRef option, string gamePath)
    {
        foreach (var where in option.IsDefault ? new[] { option } : new[] { option, OptionRef.Default })
        {
            if (meta.TryGetFile(where, gamePath, out var rel) && !string.IsNullOrEmpty(rel) && PathNormalizer.IsSafeRel(rel) && File.Exists(Disk(rel)))
                return Disk(rel);
        }
        return null;
    }

    /// <summary>
    /// What a material cloned here starts from: the mod's own material (when that is asked for), else
    /// the game's. Its own path is read from the mod's own file — never from what this plugin wrote
    /// there, so edits do not pile up on each other; another path from whatever the mod serves there. With no own file in
    /// <paramref name="option"/>, its own path is read from the mod's own file elsewhere, and Elsewhere says so.
    /// </summary>
    private (MtrlInfo? Template, string From, string? Error, bool Elsewhere) CloneTemplate(PenumbraModMeta meta, ResourceReplacement replacement, OptionRef option, string gamePath)
    {
        var path = PathNormalizer.GamePath(replacement.TemplateGamePath);
        bool own = PathNormalizer.SameGamePath(path, gamePath);
        var name = own ? "own material" : Path.GetFileName(path);

        byte[]? bytes = null;
        string from = string.Empty;
        var here = replacement.CloneModMaterial && own ? OwnFile(meta, option, gamePath) : null;
        var elsewhere = replacement.CloneModMaterial && own && here == null ? OwnFileElsewhere(meta, option, gamePath, replacement.TemplateOption) : null;
        if (replacement.CloneModMaterial && (own ? here ?? elsewhere : CurrentFile(meta, option, path)) is { } file)
        {
            bytes = File.ReadAllBytes(file);
            from = $"the mod's {name}";
        }
        else if (_req.Vanilla?.TryReadBytes(path) is { } game)
        {
            bytes = game;
            from = $"the game's {name}";
        }

        if (bytes == null)
            return (null, from, own ? "neither the mod nor the game has a material at this path" : $"neither the mod nor the game has {path}", false);
        try
        {
            return (MtrlReader.Read(bytes), from, null, elsewhere != null);
        }
        catch (Exception ex)
        {
            return (null, from, $"{from} could not be read ({ex.Message})", false);
        }
    }

    /// <summary>
    /// A material made here: each texture slot's image converted beside it (into the model set's
    /// texture folder), then a bundled preset — or the material it is cloned from — rewired to those
    /// textures and written at the material's game path. A slot kept as the material had it points at
    /// the same texture again. Everything goes into the option the material is in.
    /// </summary>
    private void PrepareAuthoredMaterial(PenumbraModMeta meta, ResourceReplacement replacement, MaterialSetup mat, OptionRef option,
        string gamePath, Target target)
    {
        var label = Path.GetFileName(gamePath);
        var textures = new Dictionary<TextureType, string>();

        // Found before the textures are made: Auto checks each one against how this material reads it.
        MtrlInfo? template = null;
        bool isPreset = false;
        string from = string.Empty;
        string? templateError = null;
        bool elsewhere = false;
        bool clones = replacement.CloneGameMaterial || replacement.CloneModMaterial;
        if (clones)
        {
            (template, from, templateError, elsewhere) = CloneTemplate(meta, replacement, option, gamePath);
        }
        else
        {
            var presetPath = MaterialPresetLibrary.FindPresetPath(mat);
            if (presetPath != null && File.Exists(Path.Combine(_req.PluginDirectory, presetPath)))
            {
                template = MtrlReader.Read(File.ReadAllBytes(Path.Combine(_req.PluginDirectory, presetPath)));
                isPreset = true;
                from = $"preset ({ShaderInfo.DisplayName(mat.ShaderType)})";
            }
            else
            {
                templateError = $"no bundled preset for {ShaderInfo.DisplayName(mat.ShaderType)} with these textures";
            }
        }

        bool translucent = false, backfaces = false;
        if (template != null)
        {
            var flagged = template;
            translucent = PresetChecks.ApplyTranslucent(ref flagged, mat.Translucent);
            backfaces = PresetChecks.ApplyBackfaces(ref flagged, mat.ShowBackfaces);
            template = flagged;
        }
        if (translucent)
            from += ", translucent";
        if (backfaces)
            from += ", backfaces shown";
        var opacityScale = PresetChecks.OpacityScale(mat.Translucent, template);

        foreach (var tex in mat.Textures)
        {
            Checkpoint();
            if (tex.IsShared)
            {
                textures[tex.Type] = PathNormalizer.GamePath(tex.SharedGamePath);
                continue;
            }

            var texPath = ResourceNaming.SlotTexturePath(gamePath, tex);
            var texLabel = Path.GetFileName(texPath);

            if (replacement.Dyeable != null && tex.Type == TextureType.Diffuse)
            {
                _report.Add(WriteOutcome.Skipped, texLabel, texPath, "not written (made dyeable)", target);
                continue;
            }
            if (tex.UseVariants)
            {
                _report.Add(WriteOutcome.Skipped, texLabel, texPath,
                    "variant folders are not supported here — pick one image", target);
                continue;
            }
            if (!tex.UseWhiteDummy && !(tex.UseMadeMask && tex.Type == TextureType.Mask) && string.IsNullOrWhiteSpace(tex.SourcePath))
            {
                _report.Add(WriteOutcome.Skipped, texLabel, texPath, "no image set", target);
                continue;
            }

            var uses = tex.Compression == TextureCompression.Auto ? AutoCompression.UsesFor(tex.Type, mat.ShaderType, template) : Array.Empty<TextureUse>();
            var plan = Plan(texPath, option, ReplacementRel(meta, texPath, option), SlotIntent(tex, uses, mat.ShaderType, opacityScale), texLabel, target);
            if (MakeTexture(plan, tex, uses, mat.ShaderType, $"{TextureTypeInfo.DisplayName(tex.Type)} for {label}, from ", opacityScale))
                textures[tex.Type] = texPath;
        }

        if (textures.Count == 0)
        {
            _report.Add(WriteOutcome.Skipped, label, gamePath, "none of its textures are in the mod yet", target);
            return;
        }

        var rel = ReplacementRel(meta, gamePath, option);
        if (template == null)
        {
            Fail(Plan(gamePath, option, rel, NoIntent, label, target), templateError ?? "no template material to build from");
            return;
        }

        // Cloned from its own path with every texture kept as it was: nothing to write yet, and the
        // mod keeps its own file (or the game's) until something is changed. An option's own copy of the
        // mod's file in another place is written: the option has no file of its own there yet.
        if (clones && !elsewhere && !translucent && !backfaces && PathNormalizer.SameGamePath(replacement.TemplateGamePath, gamePath) && mat.Textures.All(t => t.IsShared)
            && SameTextures(template, textures))
        {
            _report.Add(WriteOutcome.Skipped, label, gamePath, "no changes from the original material yet", target);
            return;
        }

        if (!MaterialPatcher.TryBuildPatchedMaterial(template, textures, isPreset, out var mtrlData, out var patchPlan, out var patchError))
        {
            Fail(Plan(gamePath, option, rel, NoIntent, label, target), patchError ?? "could not be written");
            return;
        }

        // Made dyeable: its colour table comes from the diffuse's analysis, asked for by the source and its files as they are now.
        var intent = Generated("mtrl", mtrlData);
        if (replacement.Dyeable is { } dyeable)
            intent = $"{intent}|{TextureCache.KeyForGenerated(DyeableBuild.StampedKey(dyeable))}";
        var materialPlan = Plan(gamePath, option, rel, intent, label, target);
        materialPlan.Material = new MaterialRecipe(template.ShaderPackageName, textures);
        if (materialPlan.NeedsContent)
        {
            var changes = patchPlan.Describe();
            if (replacement.Dyeable is { } source)
            {
                if (DyeableBuild.Analyze(source, out var dyeError) is not { } result)
                {
                    Fail(materialPlan, dyeError);
                    return;
                }
                mtrlData = DyeableBuild.Material(mtrlData, result, source.KeepShading);
                changes = changes.Length > 0 ? $"{changes}; {DyeableBuild.Describe(result, source.DiffusePath)}" : DyeableBuild.Describe(result, source.DiffusePath);
            }
            Provide(materialPlan, Content.Of(mtrlData), $"created from {from}{(changes.Length > 0 ? $"; {changes}" : string.Empty)} → {materialPlan.RelPath}");
        }
    }

    /// <summary>Whether a material already uses exactly these textures, role for role.</summary>
    private static bool SameTextures(MtrlInfo material, IReadOnlyDictionary<TextureType, string> textures)
    {
        var has = new Dictionary<TextureType, string>();
        for (int i = 0; i < material.TextureOffsets.Length; i++)
            if (MaterialPatcher.TypeOf(material, i) is { } type && !has.ContainsKey(type))
                has[type] = material.TextureOffsets[i].Path;
        return has.Count == textures.Count
            && textures.All(t => has.TryGetValue(t.Key, out var path) && PathNormalizer.SameGamePath(path, t.Value));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Textures
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Makes a planned texture from its slot, if the plan needs it: the placeholder, or the image
    /// converted. Returns whether the mod has the texture afterwards.
    /// </summary>
    private bool MakeTexture(Planned plan, TextureSlot tex, IReadOnlyList<TextureUse> uses, ShaderType shader, string prefix = "", float opacityScale = 1f)
    {
        if (!plan.NeedsContent)
            return true;

        Content content;
        string detail;
        if (tex.UseWhiteDummy)
        {
            if (!DummyTexture(tex, out content, out var error, out detail))
                return Fail(plan, error);
        }
        else
        {
            if (!(tex.UseMadeMask && tex.Type == TextureType.Mask) && !File.Exists(tex.SourcePath))
                return Fail(plan, $"file not found ({tex.SourcePath})");
            if (AlphaNormal.SourceOf(tex, _req.CacheDirectory, out var alphaError, out var note, shader, opacityScale) is not { } sourcePath)
                return Fail(plan, alphaError);
            if (!ConvertTexture(sourcePath, tex.Compression, uses, plan.Label, out content, out var error, out detail))
                return Fail(plan, error);
            if (tex.UseAlphaOverlay)
                detail = $"{Path.GetFileName(tex.SourcePath)} with {(GameNormal.ReadsBlueAsOpacity(shader) ? "opacity" : "alpha")} from {Path.GetFileName(tex.AlphaSourcePath)}: {detail}";
            else if (tex.UseDiffuseNormal)
                detail = $"{ModBuilder.MadeNormalNote(tex, shader)}: {detail}";
            else if (note.Length > 0)
                detail = $"{note}: {detail}";
        }

        Provide(plan, content, prefix + detail);
        return true;
    }

    /// <summary>Converts one image as <see cref="ConvertTexture(string, TextureCompression, string, out Content, out string, out bool)"/> does, or picks its format first for Auto; <paramref name="detail"/> is its report line.</summary>
    private bool ConvertTexture(string sourcePath, TextureCompression compression, IReadOnlyList<TextureUse> uses, string label,
        out Content content, out string error, out string detail)
    {
        if (TextureSources.SizeProblem(ImageFileCache.ReadHeader(sourcePath)) is { Length: > 0 } size)
        {
            content = null!;
            error   = size;
            detail  = string.Empty;
            return false;
        }
        if (compression == TextureCompression.Auto && !TextureSources.IsTex(sourcePath))
            return AutoTexture(sourcePath, uses, label, out content, out error, out detail);

        bool ok = ConvertTexture(sourcePath, compression, label, out content, out error, out bool cached);
        detail = ok ? DescribeTexture(sourcePath, compression, cached) : string.Empty;
        return ok;
    }

    /// <summary>
    /// Auto: Penumbra encodes the image and the check Optimize textures uses decides whether the
    /// compressed texture is written, or the uncompressed one (see <see cref="AutoCompression"/>).
    /// Cached like any conversion, under how the texture is read as well. Without Penumbra, or when it
    /// can't convert the image, the texture is written uncompressed, which loses nothing.
    /// </summary>
    private bool AutoTexture(string sourcePath, IReadOnlyList<TextureUse> uses, string label, out Content content, out string error, out string detail)
    {
        var name = Path.GetFileName(sourcePath);
        _autoUnchecked = false;
        string Uncompressed(string why, out Content plain, out string failure)
        {
            if (!ConvertTexture(sourcePath, TextureCompression.None, label, out plain, out failure, out bool reused))
                return string.Empty;
            _autoUnchecked = true;
            return $"{name}, uncompressed (Auto: {why}){(reused ? " (reused from cache)" : string.Empty)}";
        }

        if (_req.CheckTexture is not { } convert)
        {
            detail = Uncompressed("Penumbra isn't available to check compression", out content, out error);
            return detail.Length > 0;
        }

        var key = TextureCache.KeyFor(sourcePath, TextureCompression.Auto, AutoCompression.KeyOf(uses));
        if (_textures.PathOf(key) is { } hit)
        {
            content = Content.FromFile(hit);
            error   = string.Empty;
            var head = ReadHead(hit);
            detail  = AutoCompression.Describe(name, AutoCompression.FormatOf(head), AutoCompression.KeptReason(head), " (reused from cache)");
            return true;
        }

        string? decoded = null;
        try
        {
            var input = sourcePath;
            if (TextureSources.NeedsDecoding(sourcePath))
            {
                decoded = TextureSources.DecodeToPng(sourcePath, out error);
                if (decoded == null)
                {
                    content = null!;
                    detail  = string.Empty;
                    return false;
                }
                input = decoded;
            }

            _job.Report(new WriteProgress(_done - 1, _total, $"{label} — compressing and checking"));
            var result = AutoCompression.Encode(input, uses, convert, _stop);
            content = Keep(key, result.Tex);
            error   = string.Empty;
            detail  = AutoCompression.Describe(name, result.Format, result.Kept, string.Empty);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            StudioServices.Log.Information("[Studio] Penumbra did not encode {0} for Auto ({1}); writing it uncompressed", sourcePath, ex.Message);
            detail = Uncompressed($"Penumbra couldn't encode it: {ex.Message}", out content, out error);
            return detail.Length > 0;
        }
        finally
        {
            if (decoded != null)
            {
                try { File.Delete(decoded); } catch (Exception) { /* harmless */ }
            }
        }
    }

    /// <summary>The first bytes of a .tex, enough for its header.</summary>
    private static byte[] ReadHead(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var head = new byte[TextureCost.HeaderSize];
            return stream.Read(head, 0, head.Length) == head.Length ? head : Array.Empty<byte>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<byte>();
        }
    }

    /// <summary>
    /// Converts one image, reusing an earlier conversion where the file and the settings are
    /// unchanged. Compressing is the slowest thing an update does — BC7 on a 4096×4096 image runs the
    /// better part of a minute across every core — so the progress line carries a percentage while it
    /// works, and the cache means only new or edited images pay for it again. The result is handed
    /// back as the cache's file, so a large texture is not held in memory until it is written.
    ///
    /// A .tex (or .atex) is already in the game's format and is taken as it is. A TGA is decoded to a
    /// PNG first, since neither converter reads TGA itself.
    /// </summary>
    private bool ConvertTexture(string sourcePath, TextureCompression compression, string label,
        out Content content, out string error, out bool cached, string? keyFrom = null)
    {
        cached = false;
        content = null!;
        if (keyFrom == null && TextureSources.IsTex(sourcePath))
        {
            if (!TexHeader.TryRead(sourcePath, out _))
            {
                error = "not a valid .tex file";
                return false;
            }
            if (Recompresses(sourcePath, compression))
                return RecompressTex(sourcePath, compression, label, out content, out error, out cached);
            content = Content.FromFile(sourcePath);
            error = string.Empty;
            return true;
        }

        bool native = _req.ConvertTexture != null && compression != TextureCompression.None;
        var key = ConversionKey(keyFrom ?? sourcePath, compression);
        if (_textures.PathOf(key) is { } hit)
        {
            content = Content.FromFile(hit);
            error   = string.Empty;
            cached  = true;
            return true;
        }

        string? decoded = null;
        try
        {
            var input = sourcePath;
            if (TextureSources.NeedsDecoding(sourcePath))
            {
                decoded = TextureSources.DecodeToPng(sourcePath, out error);
                if (decoded == null)
                    return false;
                input = decoded;
            }

            if (native)
            {
                _job.Report(new WriteProgress(_done - 1, _total, $"{label} — compressing"));
                var scratch = Path.Combine(Path.GetTempPath(), $"instant-edit-{Guid.NewGuid():N}.tex");
                try
                {
                    // Not cut short when a newer change comes along: the conversion is kept, and
                    // the next update most likely needs it too.
                    var failure = _req.ConvertTexture!(input, compression, scratch, _stop);
                    if (failure == null)
                    {
                        content = Keep(key, scratch);
                        error   = string.Empty;
                        return true;
                    }

                    // Not fatal: the encoder bundled here can do the same job, only slower.
                    StudioServices.Log.Information("[Studio] Penumbra did not convert {0} ({1}); compressing it here instead", sourcePath, failure);
                }
                finally
                {
                    try { File.Delete(scratch); } catch (Exception) { /* a temp file that outlives us is harmless */ }
                }
            }

            var progress = new Progress<float>(fraction =>
                _job.Report(new WriteProgress(_done - 1, _total, $"{label} — compressing {fraction:P0}")));

            if (!TextureConverter.Convert(input, compression, out var data, out error, compression == TextureCompression.None ? null : progress))
                return false;

            content = Keep(key, data);
            return true;
        }
        finally
        {
            if (decoded != null)
            {
                try { File.Delete(decoded); } catch (Exception) { /* harmless */ }
            }
        }
    }

    /// <summary>
    /// What a conversion is cached under. Penumbra and this plugin's own encoder do not produce the
    /// same bytes, so which one made an entry is part of what identifies it.
    /// </summary>
    private string ConversionKey(string source, TextureCompression compression)
    {
        bool native = _req.ConvertTexture != null && compression != TextureCompression.None;
        return TextureCache.KeyFor(source, compression, native ? "penumbra" : "managed");
    }

    /// <summary>
    /// A .tex written at another format than it has (a compression picked for the mod's own texture):
    /// decoded to an image and converted like one, cached under the .tex itself.
    /// </summary>
    private bool RecompressTex(string texPath, TextureCompression compression, string label, out Content content, out string error, out bool cached)
    {
        content = null!;
        cached  = false;
        if (_textures.PathOf(ConversionKey(texPath, compression)) is { } hit)
        {
            content = Content.FromFile(hit);
            error   = string.Empty;
            cached  = true;
            return true;
        }

        string? png = null;
        try
        {
            var bytes = File.ReadAllBytes(texPath);
            if (!TexHeader.TryRead(bytes, out var head))
            {
                error = "not a valid .tex file";
                return false;
            }
            var decoded = InstantEdit.Services.Previews.TextureDecoder.Decode(bytes, Math.Max(head.Width, head.Height));
            png = Path.Combine(Path.GetTempPath(), $"instant-edit-{Guid.NewGuid():N}.png");
            using (var image = SixLabors.ImageSharp.Image.LoadPixelData<SixLabors.ImageSharp.PixelFormats.Bgra32>(decoded.Bgra, decoded.Width, decoded.Height))
                SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, png);
            return ConvertTexture(png, compression, label, out content, out error, out cached, keyFrom: texPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = $"could not decode texture to change format ({ex.Message})";
            return false;
        }
        finally
        {
            if (png != null)
            {
                try { File.Delete(png); } catch (Exception) { /* harmless */ }
            }
        }
    }

    /// <summary>Puts a conversion into the cache, handing back its file there (or the bytes, with no cache to keep them in).</summary>
    private Content Keep(string key, byte[] data)
        => _textures.Store(key, data) is { } path ? Content.FromFile(path) : Content.Of(data);

    /// <summary>Moves a converted file into the cache, handing back its file there (or its bytes, when it cannot be moved).</summary>
    private Content Keep(string key, string file)
        => _textures.Adopt(key, file) is { } path ? Content.FromFile(path) : Content.Of(File.ReadAllBytes(file));

    /// <summary>The report line for a converted texture: where it came from, how it was written.</summary>
    private static string DescribeTexture(string sourcePath, TextureCompression compression, bool cached)
    {
        var sourceName = Path.GetFileName(sourcePath);
        if (TextureSources.IsTex(sourcePath) && !Recompresses(sourcePath, compression))
            return $"{sourceName}, copied unchanged";

        var format = compression switch
        {
            TextureCompression.Bc7 => ", BC7",
            TextureCompression.Bc3 => ", BC3",
            TextureCompression.Bc5 => ", BC5",
            _                      => string.Empty,
        };
        return $"{sourceName}{format}{(cached ? " (reused from cache)" : string.Empty)}";
    }

    /// <summary>A slot's placeholder: a generated square of one colour — see <see cref="DummyTextureLibrary"/>.</summary>
    private bool DummyTexture(TextureSlot tex, out Content content, out string error, out string detail)
    {
        var option = DummyTextureLibrary.Resolve(tex.Type, tex.DummyPreset);
        error = string.Empty;
        content = null!;

        var compression = TextureCompressionInfo.ForPlaceholder(tex.Compression);
        var dummyKey = TextureCache.KeyForGenerated(option, DummyTextureLibrary.Size, compression);
        var cached = _textures.Get(dummyKey);
        if (cached == null && TextureConverter.CreateDummy(option, compression, out cached, out error))
            _textures.Store(dummyKey, cached);

        detail = $"{option.Label.ToLowerInvariant()} {DummyTextureLibrary.Size}x{DummyTextureLibrary.Size} dummy";
        if (cached == null)
            return false;
        content = Content.Of(cached);
        return true;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Committing
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Writes what changed into the mod, then folds it into meta.json — read again first, since
    /// Penumbra (or this plugin's own window) may have changed it while the files were made — and
    /// saves the new ledger into the sidecar. Not cancellable: once the first file is written, the
    /// ledger has to say so.
    /// </summary>
    private void Commit()
    {
        _job.BeginCommit();
        _total = _done + _files.Count(p => p.State == PlanState.Write) + 1;
        using var adoption = _adoption = BeginAdoptionBackup();

        foreach (var plan in _files)
        {
            if (plan.State == PlanState.Write)
                Step($"Writing {plan.Label}");
            if (CommitFile(plan) is { } output)
                _output.Files.Add(output);
        }
        _output.Files.AddRange(_removals);

        Step("meta.json");
        MergeResult merge;
        lock (ModFiles.Gate)
        {
            // Renamed or deleted in Penumbra while the files were written: never write a meta.json
            // (and so a mod folder) back where the mod no longer is.
            EnsureModFolder();
            try
            {
                var meta = PenumbraModMeta.Load(_modPath);
                merge = ModMetaMerger.Apply(meta, _output, _previous);
                var edits = ModMetaMerger.ApplyMeta(meta, _req.Manipulations, _req.OwnedGroups, _previous, _req.Resolutions);
                merge.Ledger.Manipulations.AddRange(edits.Manipulations);
                merge.Ledger.Groups.AddRange(edits.Groups);
                merge.Retracted += edits.Retracted;
                _report.Conflicts.AddRange(edits.Conflicts);
                _report.Entries.AddRange(edits.Entries);
                if (meta.Revision > 0)
                {
                    adoption?.KeepMeta();
                    using var backup = edits.NeedsBackup ? BeginMetaBackup() : null;
                    meta.Save(_modPath, backupFirst: !_req.CreatedHere);
                    backup?.Commit();
                    _report.MetaWritten = true;
                }
            }
            catch (Exception) when (Directory.Exists(_modPath))
            {
                // The files are written, but meta.json wasn't changed: the ledger still has to say
                // what is on disk now, or the next update takes these files for someone else's.
                SaveUnmergedLedger();
                CommitAdoption(adoption);
                throw;
            }

            var ledger = merge.Ledger;
            if (StudioProjectStore.SameLedger(ledger, _previous))
                ledger = _previous;
            else
                StudioProjectStore.SaveLedger(_modPath, ledger, _req.Sidecar);
            _report.NewLedger = ledger;
            CommitAdoption(adoption);
        }

        _report.Deleted   = DeleteStale(merge.StaleFiles);
        _report.Retracted = merge.Retracted;
        _report.RetractedPaths.AddRange(merge.RetractedPaths);
    }

    /// <summary>
    /// The ledger after files were written but meta.json couldn't be merged: every file as it is on
    /// disk now, with the entries that were to be pointed at them marked as not pointed yet (the next
    /// update points them), and the last update's files no replacement asks for any more kept, so the
    /// next update still takes them back out. Under <see cref="ModFiles.Gate"/>.
    /// </summary>
    private void SaveUnmergedLedger()
    {
        try
        {
            var ledger = UnmergedLedger(_output, _previous);
            StudioProjectStore.SaveLedger(_modPath, ledger, _req.Sidecar);
            _report.NewLedger = ledger;
        }
        catch (Exception ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Could not record what was written into {0}", _req.ModFolderName);
        }
    }

    /// <summary>
    /// Keeps meta.json in the mod's backups before a metadata entry the mod had is first written over
    /// (none for a mod made here, or with no backup store). Throws when the backup can't be made, so
    /// meta.json is not written.
    /// </summary>
    private Backups.BackupOperation? BeginMetaBackup()
    {
        if (_req.CreatedHere || _req.Backups == null || _req.CacheRoot == null)
            return null;
        var cacheRoot = Backups.BackupFolder.TryResolve(_req.CacheRoot, out var problem) ?? throw new IOException(problem);
        var operation = _req.Backups.Begin(_modPath, Backups.ModBackupStore.IdOf(_modPath), "Metadata", cacheRoot);
        operation.KeepMeta();
        return operation;
    }

    /// <summary>
    /// Begins the backup of what the files made from outside the mod change (each file before it is
    /// written, and meta.json): those replacements are let go of once written, so this backup is how
    /// they are undone. None when no such file is written, or with no backup store; throws when it
    /// can't be made, so nothing is written.
    /// </summary>
    private Backups.BackupOperation? BeginAdoptionBackup()
    {
        var recipes = _files.Where(p => p.State == PlanState.Write && p.Adopts != null).Select(p => p.Adopts!).Distinct().ToList();
        if (recipes.Count == 0 || _req.Backups == null || _req.CacheRoot == null)
            return null;
        var cacheRoot = Backups.BackupFolder.TryResolve(_req.CacheRoot, out var problem) ?? throw new IOException(problem);
        var label = recipes.Count == 1
            ? $"{(recipes[0].IsNew ? "Added" : "Replaced")} {Path.GetFileName(recipes[0].GamePath)}"
            : $"Changed {recipes.Count} files";
        return _req.Backups.Begin(_modPath, Backups.ModBackupStore.IdOf(_modPath), label, cacheRoot);
    }

    /// <summary>Records the backup of the files made from outside the mod, once they are written. A journal that can't be saved leaves the update as it is.</summary>
    private void CommitAdoption(Backups.BackupOperation? adoption)
    {
        try
        {
            if (_adoptedWritten)
                adoption?.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StudioServices.Log.Warning(ex, "[Studio] Could not record the backup of {0}", _req.ModFolderName);
        }
    }

    internal static WriteLedger UnmergedLedger(WriteOutput output, WriteLedger previous)
    {
        var ledger = new WriteLedger
        {
            UpdatedAt     = DateTime.UtcNow,
            Manipulations = previous.Manipulations.Select(m => m.Clone()).ToList(),   // meta.json wasn't changed
            Groups        = previous.Groups.Select(g => g.Clone()).ToList(),
        };
        var produced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in output.Files)
        {
            var entry = file.Ledger.Clone();
            if (file.PointEntry)
                entry.EntryNotPointed = true;
            ledger.Files.Add(entry);
            produced.Add(WriteConflict.KeyFor(file.Option, file.GamePath));
        }
        foreach (var old in previous.Files)
            if (!produced.Contains(WriteConflict.KeyFor(OptionRef.Parse(old.Option), old.GamePath)))
                ledger.Files.Add(old.Clone());
        return ledger;
    }

    /// <summary>
    /// Writes one planned file, or decides not to: what the ledger records for it afterwards, and
    /// whether its entry in meta.json is pointed at it. Null when the mod has nothing of it.
    /// </summary>
    private OutputFile? CommitFile(Planned plan)
    {
        var previous = plan.Previous;
        switch (plan.State)
        {
            case PlanState.KeepPrevious:
            {
                // Written before, but meta.json couldn't be pointed at it then: it is now, though it
                // could not be made again (a file of the user's own let go of since, say).
                var kept = previous!.Clone();
                bool point = kept.EntryNotPointed;
                kept.EntryNotPointed = false;
                return Output(plan, kept, pointEntry: point);
            }

            case PlanState.Unchanged:
            {
                _report.Unchanged++;
                var entry = previous!.Clone();
                entry.Intent   = plan.Intent;
                entry.Material = plan.Material?.ToLedger() ?? entry.Material;
                // Written last time, but meta.json couldn't be pointed at it then: it is now.
                bool point = entry.EntryNotPointed;
                entry.EntryNotPointed = false;
                return Output(plan, entry, pointEntry: point);
            }
        }

        var full = Disk(plan.RelPath);
        var content = plan.Content!;
        var key = WriteConflict.KeyFor(plan.Option, plan.GamePath);
        try
        {
            var onDisk = HashIfExists(full);
            if (onDisk is { Length: 0 })
            {
                Entry(plan, WriteOutcome.Failed, $"could not be read to compare (is it open elsewhere?), skipped{(previous != null ? " — keeping the existing file" : string.Empty)}");
                return previous != null ? Output(plan, previous.Clone(), pointEntry: false) : null;
            }

            bool alreadyThere = onDisk != null && SameHash(onDisk, content.Sha256);

            // Moved off a file other entries share: one changed elsewhere since is a conflict, as it is in place.
            if (plan.Moved && HashIfExists(Disk(previous!.RelPath)) is { } theirs && ChangedElsewhere(previous, theirs))
            {
                bool chosen = _req.Resolutions.TryGetValue(key, out var choice);
                if (!chosen || choice != ConflictChoice.UseMine)
                    return KeepChanged(plan, previous, full, theirs, key, chosen);
            }

            if (onDisk != null && !alreadyThere && previous == null)
            {
                // Placed where nothing was, and something appeared there meanwhile: placed anew next time
                // (a file of the user's own is let go of all the same, and has to be picked again).
                Entry(plan, WriteOutcome.Failed, plan.Adopts != null
                    ? $"a file appeared at {plan.RelPath} during the update, so this file was not written"
                    : $"a file appeared at {plan.RelPath} during the update — it will be written next time");
                return null;
            }

            if (onDisk != null && !alreadyThere && ChangedElsewhere(previous!, onDisk))
            {
                bool chosen = _req.Resolutions.TryGetValue(key, out var choice);
                if (!chosen || choice != ConflictChoice.UseMine)
                    return KeepChanged(plan, previous!, full, onDisk, key, chosen);
            }

            EnsureModFolder();
            KeepForUndo(plan);
            if (WriteAtomically(full, content, onDisk))
                _report.FilesWritten++;
            _adoptedWritten |= plan.Adopts != null;
            var written = Written(plan, content.Sha256, full);
            written.OriginalRelPath = previous?.OriginalRelPath;
            Entry(plan, WriteOutcome.Ok, plan.Detail);
            return Output(plan, written, pointEntry: true);
        }
        catch (Exception ex)
        {
            TryDelete(full + ".instant-edit-tmp");
            Entry(plan, WriteOutcome.Failed, $"could not be written ({ex.Message}){(previous != null ? " — keeping the existing file" : string.Empty)}");
            return previous != null ? Output(plan, previous.Clone(), pointEntry: false) : null;
        }
    }

    /// <summary>
    /// A file this plugin wrote was changed elsewhere since, and the replacement here now asks for
    /// something else in it. A material made here gets the texture changes made here carried over
    /// onto the changed copy. Anything else stays as it was changed until the user picks a side —
    /// unless they already said to keep it, which makes the replacement here leave it alone until it
    /// changes again.
    /// </summary>
    private OutputFile? KeepChanged(Planned plan, LedgerFile previous, string full, string onDisk, string key, bool keepTheirs)
    {
        if (keepTheirs)
        {
            var kept = previous.Clone();
            kept.Intent          = plan.Intent;
            kept.EditedElsewhere = true;
            kept.Material        = plan.Material?.ToLedger() ?? kept.Material;
            Entry(plan, WriteOutcome.Skipped, "kept the external change, as you chose");
            return Output(plan, kept, pointEntry: false);
        }

        string reason;
        if (plan.Material != null && !plan.Moved)   // a shared file is never merged into
        {
            if (TryMerge(plan, full, previous, out var merged, out reason))
            {
                var content = Content.Of(merged);
                EnsureModFolder();
                KeepForUndo(plan);
                if (WriteAtomically(full, content, onDisk))
                    _report.FilesWritten++;
                _adoptedWritten |= plan.Adopts != null;
                var entry = Written(plan, content.Sha256, full);
                entry.EditedElsewhere = true;
                entry.OriginalRelPath = previous.OriginalRelPath;
                Entry(plan, WriteOutcome.Merged, reason);
                return Output(plan, entry, pointEntry: true);
            }
        }
        else
        {
            reason = "changed elsewhere, so your edit wasn't written";
        }

        _report.Conflicts.Add(new WriteConflict(key, plan.GamePath, plan.Option, plan.Moved ? previous.RelPath : plan.RelPath, plan.Label, plan.Source, reason));
        Entry(plan, WriteOutcome.Kept, reason);
        var held = previous.Clone();
        held.EditedElsewhere = true;
        return Output(plan, held, pointEntry: false);
    }

    /// <summary>
    /// Carries the material changes made here over onto a copy changed elsewhere: only the textures
    /// whose path changed here since the material was last written, so a texture repointed in
    /// Penumbra stays repointed, and everything else of the changed copy — its colour table,
    /// constants, shader keys — stays as it is. A change of shader cannot be carried over.
    /// </summary>
    private static bool TryMerge(Planned plan, string full, LedgerFile previous, out byte[] merged, out string note)
    {
        var recipe = plan.Material!;
        merged = Array.Empty<byte>();

        MtrlInfo theirs;
        try
        {
            theirs = MtrlReader.Read(File.ReadAllBytes(full));
        }
        catch (Exception ex)
        {
            note = $"changed elsewhere and could not be read ({ex.Message}), so your change was not written";
            return false;
        }

        var before = previous.Material;
        var shaderBefore = before?.Shader ?? theirs.ShaderPackageName;
        if (!string.Equals(recipe.Shader, shaderBefore, StringComparison.OrdinalIgnoreCase))
        {
            note = $"changed elsewhere, so the shader change ({recipe.Shader}) could not be applied";
            return false;
        }

        var changes = new Dictionary<TextureType, string>();
        foreach (var (type, path) in recipe.Textures)
            if (before == null || !before.Textures.TryGetValue(type.ToString(), out var was) || !PathNormalizer.SameGamePath(was, path))
                changes[type] = path;

        var dropped = before?.Textures.Keys.Where(k => !recipe.Textures.Keys.Any(t => t.ToString() == k)).ToList() ?? new List<string>();
        var droppedNote = dropped.Count > 0 ? $"; its {string.Join(", ", dropped)} texture was kept" : string.Empty;

        if (changes.Count == 0)
        {
            merged = File.ReadAllBytes(full);
            note = $"changed elsewhere — kept unchanged{droppedNote}";
            return true;
        }

        if (!MaterialPatcher.TryBuildPatchedMaterial(theirs, changes, isPreset: false, out merged, out _, out var error))
        {
            note = $"changed elsewhere, so your texture changes could not be applied ({error})";
            return false;
        }

        note = $"changed elsewhere — kept, with {string.Join(", ", changes.Keys)} updated{droppedNote}";
        return true;
    }

    /// <summary>
    /// Whether this plugin's file was changed since it wrote it. A file written by a version that
    /// kept no hash is taken as this plugin's own.
    /// </summary>
    private static bool ChangedElsewhere(LedgerFile previous, string onDisk)
    {
        if (previous.EditedElsewhere)
            return true;
        if (previous.Sha256.Length == 0)
            return false;
        return !SameHash(previous.Sha256, onDisk);
    }

    /// <summary>Keeps what is at a file's place before it is written, when it is made from a file outside the mod (see <see cref="BeginAdoptionBackup"/>).</summary>
    private void KeepForUndo(Planned plan)
    {
        if (plan.Adopts != null)
            _adoption?.Keep(plan.RelPath);
    }

    /// <summary>Stops writing when the mod folder is gone (renamed or deleted in Penumbra meanwhile), rather than creating it again.</summary>
    private void EnsureModFolder()
    {
        if (!Directory.Exists(_modPath))
            throw new DirectoryNotFoundException("the mod folder is missing (renamed or deleted in Penumbra?)");
    }

    /// <summary>What the ledger records for a file written now.</summary>
    private static LedgerFile Written(Planned plan, string sha, string full)
    {
        var info = new FileInfo(full);
        return new LedgerFile
        {
            GamePath     = plan.GamePath,
            RelPath      = plan.RelPath,
            Option       = plan.Option.Serialize(),
            Sha256       = sha,
            Intent       = plan.Intent,
            Length       = info.Exists ? info.Length : -1,
            WrittenTicks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0,
            Material     = plan.Material?.ToLedger(),
        };
    }

    private static OutputFile Output(Planned plan, LedgerFile ledger, bool pointEntry) => new()
    {
        GamePath   = plan.GamePath,
        RelPath    = ledger.RelPath,
        Option     = plan.Option,
        Ledger     = ledger,
        PointEntry = pointEntry,
    };

    private void Entry(Planned plan, WriteOutcome outcome, string? detail)
        => _report.Add(outcome, plan.Label, plan.GamePath, detail, plan.Source);

    /// <summary>
    /// Writes a file through a temporary one moved into place, so neither the game nor Penumbra ever
    /// reads it half-written. Returns false when the file already held exactly these bytes.
    /// </summary>
    private static bool WriteAtomically(string path, Content content, string? onDiskSha)
    {
        if (onDiskSha != null && SameHash(onDiskSha, content.Sha256))
            return false;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".instant-edit-tmp";
        if (content.Bytes != null)
        {
            File.WriteAllBytes(tmp, content.Bytes);
        }
        else
        {
            File.Copy(content.File!, tmp, overwrite: true);
            File.SetLastWriteTimeUtc(tmp, DateTime.UtcNow);   // a copy keeps its source's timestamp; this file is new
        }

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5)
            {
                Thread.Sleep(40 * (attempt + 1));   // the game or Penumbra is reading it right now
            }
        }
    }

    private static string? HashIfExists(string path)
    {
        try
        {
            return File.Exists(path) ? HashFile(path) : null;
        }
        catch (Exception)
        {
            return string.Empty;   // unreadable: matches nothing, so it is never taken for this plugin's own
        }
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool SameHash(string a, string b) => a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
            // Left behind; harmless, and ignored by everything that lists the mod.
        }
    }

    /// <summary>
    /// Deletes files an earlier update wrote that nothing uses now — only while they are still
    /// exactly as written. One changed elsewhere stays.
    /// </summary>
    private int DeleteStale(IEnumerable<LedgerFile> stale)
    {
        int deleted = 0;
        foreach (var file in stale)
        {
            if (!PathNormalizer.IsSafeRel(file.RelPath) || file.Sha256.Length == 0 || file.EditedElsewhere)
                continue;
            var full = Disk(file.RelPath);
            if (!File.Exists(full) || HashIfExists(full) is not { } sha || !SameHash(sha, file.Sha256))
                continue;
            try
            {
                File.Delete(full);
                deleted++;
                PruneEmptyFolders(Path.GetDirectoryName(full));
            }
            catch (Exception ex)
            {
                StudioServices.Log.Debug(ex, "[Studio] Could not delete unused {0}", full);
            }
        }
        return deleted;
    }

    private void PruneEmptyFolders(string? folder)
    {
        var root = Path.GetFullPath(_modPath).TrimEnd(Path.DirectorySeparatorChar);
        while (folder != null)
        {
            var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
            if (full.Length <= root.Length || !full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return;
            if (Directory.EnumerateFileSystemEntries(full).Any())
                return;
            Directory.Delete(full);
            folder = Path.GetDirectoryName(full);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Progress
    // ─────────────────────────────────────────────────────────────────────────

    private void Step(string current)
    {
        _job.Report(new WriteProgress(_done, _total, current));
        _done++;
    }

    /// <summary>Stops here if the update was cancelled; nothing has been written yet.</summary>
    private void Checkpoint() => _cancel.ThrowIfCancellationRequested();
}
