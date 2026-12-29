using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Models.Project;

/// <summary>
/// One Penumbra mod opened in Edit mode: its folder, its meta.json, and this plugin's sidecar beside
/// it (empty when it has none). The render thread owns it; an update of the mod works on copies,
/// writes meta.json and the sidecar's ledger itself, and hands its result back.
///
/// meta.json can change underneath it — the user edits the mod in Penumbra while it is open here,
/// or an update writes it — so the file is watched, its timestamp is checked before every write and
/// on a slow tick, and a changed file is read again. Descriptive fields edited here and not yet
/// written are re-applied on top, so neither side's edit is lost.
/// </summary>
internal sealed class ModProject
{
    private (DateTime Stamp, long Length) _metaStamp;

    /// <summary>Top-level meta.json fields edited here since meta.json was last written.</summary>
    private readonly Dictionary<string, JToken?> _pendingFields = new(StringComparer.Ordinal);

    private ModProject(string folderPath, PenumbraModMeta meta, StudioProject sidecar)
    {
        FolderPath = folderPath;
        Meta       = meta;
        Sidecar    = sidecar;
        _metaStamp = MetaStamp();
    }

    public string FolderPath { get; private set; }
    public string FolderName => Path.GetFileName(FolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    public PenumbraModMeta Meta    { get; private set; }
    public StudioProject      Sidecar { get; }

    public bool CreatedHere => Sidecar.CreatedHere;

    /// <summary>Bumped whenever the meta or the sidecar changes, so views know to refresh.</summary>
    public int Revision { get; private set; }

    public bool MetaDirty    { get; private set; }
    public bool SidecarDirty { get; private set; }

    /// <summary>Set when the ledger in <see cref="Sidecar"/> was set here and must be written too (normally an update writes it).</summary>
    private bool _ledgerDirty;

    /// <summary>Set when meta.json was written since the last <see cref="TakeMetaWritten"/>, so Penumbra can be asked to reload the mod.</summary>
    private bool _metaWritten;

    /// <summary>Set when something that shows only once redrawn changed (<see cref="OweRedraw"/>).</summary>
    private bool _redrawOwed;

    /// <summary>Whether an option applies to the player now, null when not known (see <see cref="ActiveSettings.IsOn"/>). Set by the editor that has the mod open.</summary>
    public Func<OptionRef, bool?>? IsOn { get; set; }

    /// <summary>
    /// Keeps meta.json as it is on disk in the mod's backups, for the change the save history will name so; null when it can't (the change
    /// goes through all the same). Set by the session that has the mod open.
    /// </summary>
    public Func<string, BackupOperation?>? Backup { get; set; }

    /// <summary>The change several edits are part of (see <see cref="OneChange"/>), while it is made.</summary>
    private Change? _change;

    /// <summary>Why the sidecar could not be read, if it could not (a fresh one is used instead, and nothing is overwritten until the user edits).</summary>
    public string? SidecarError { get; private set; }

    // ─────────────────────────────────────────────────────────────────────────
    // Opening and creating
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Opens a mod folder. Throws when its meta.json cannot be read.</summary>
    public static ModProject Load(string folder)
    {
        var meta = PenumbraModMeta.Load(folder);
        StudioProject? sidecar = null;
        string? error = null;
        try
        {
            sidecar = StudioProjectStore.Load(folder);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        var project = new ModProject(folder, meta, sidecar ?? new StudioProject()) { SidecarError = error, SidecarOnDisk = sidecar != null };
        project.ReleasedPorts = sidecar is { ReleasedPorts: true };
        var oldId = sidecar?.LocalId;
        bool letGo = false;
        if (sidecar != null)
        {
            var result = SourceLinks.LetGoOfLocalFiles(sidecar, folder);
            project.NotCopied = result.NotCopied;
            letGo = result.Changed | sidecar.PruneAdoptedCopies(meta);
        }
        if ((project.ReleasedPorts || letGo) && project.WriteBack() && oldId is { } id)
            OldLocalSources.Forget(id);
        return project;
    }

    /// <summary>Whether opening it let go of port set-ups an older version kept in its sidecar (see <see cref="StudioProject.ReleasePortSetUps"/>).</summary>
    public bool ReleasedPorts { get; private set; }

    /// <summary>The files of the user's own a closed window never got to copy into the mod: let go of as it opened, to be picked again.</summary>
    public IReadOnlyList<string> NotCopied { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// Writes the sidecar again without what opening it let go of (port set-ups, files from outside the
    /// mod), before anything else reads it — or removes it, when nothing of the user's own is left in
    /// it, so the mod is a plain Penumbra mod again. False when it could not be written.
    /// </summary>
    private bool WriteBack()
    {
        try
        {
            if (Sidecar.IsEmpty)
            {
                StudioProjectStore.Delete(FolderPath);
                SidecarOnDisk = false;
            }
            else
            {
                StudioProjectStore.Save(FolderPath, Sidecar);
            }
            return true;
        }
        catch (Exception ex)
        {
            // Written again with the next change.
            Warn(ex, "[Studio] Could not rewrite the sidecar of {0}", FolderPath);
            MarkLedgerDirty();
            return false;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Editing
    // ─────────────────────────────────────────────────────────────────────────

    public void MarkSidecarDirty()
    {
        SidecarDirty = true;
        Revision++;
    }

    /// <summary>The ledger was changed here (port set-ups let go of), not by an update: write it with the next flush.</summary>
    public void MarkLedgerDirty()
    {
        _ledgerDirty = true;
        MarkSidecarDirty();
    }

    /// <summary>Removes the sidecar once nothing of the user's own is left in it, so the mod is a plain Penumbra mod again.</summary>
    public void DeleteSidecarIfEmpty()
    {
        if (!Sidecar.IsEmpty || !SidecarOnDisk)
            return;
        try
        {
            StudioProjectStore.Delete(FolderPath);
            SidecarOnDisk = false;
            SidecarDirty  = false;
        }
        catch (Exception ex)
        {
            // An empty sidecar changes nothing in the mod; it goes another time.
            Warn(ex, "[Studio] Could not remove the sidecar of {0}", FolderPath);
        }
    }

    /// <summary>Logs through Dalamud, in a method of its own: opening a mod is reached offline, where Dalamud's types can't load.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Warn(Exception ex, string message, string folder) => StudioServices.Log.Warning(ex, message, folder);

    /// <summary>Takes the ledger an update just wrote into the sidecar on disk.</summary>
    public void AdoptLedger(WriteLedger ledger)
    {
        Sidecar.Ledger = ledger;
        _ledgerDirty = false;
        Revision++;
    }

    /// <summary>
    /// Records a change to the remembered view state only: saved, but nothing in the mod changes for it.
    /// Looking at a mod never creates a sidecar in it — view state is only saved into one that exists,
    /// or along with the first real change.
    /// </summary>
    public void MarkUiStateDirty()
    {
        if (SidecarOnDisk)
            SidecarDirty = true;
    }

    /// <summary>Whether this mod folder has a sidecar file yet.</summary>
    public bool SidecarOnDisk { get; private set; }

    /// <summary>Edits top-level meta.json fields through <paramref name="edit"/>, remembering them so they survive a reload from disk.</summary>
    public void EditMeta(Action<PenumbraModMeta> edit, params string[] keys)
    {
        int before = Meta.Revision;
        edit(Meta);
        if (Meta.Revision == before)
            return;
        foreach (var key in keys)
            _pendingFields[key] = Meta.GetTopLevel(key);
        MetaDirty = true;
        Revision++;
    }

    /// <summary>
    /// Changes the structure of meta.json (an option's files, its groups) and writes it at once: read
    /// fresh from disk first, so an edit made in Penumbra meanwhile is not lost, then saved, so a later
    /// re-read cannot drop this edit (unlike descriptive fields, structure is not replayed).
    ///
    /// The edit is made on a copy that only becomes <see cref="Meta"/> once it is written: when
    /// meta.json cannot be written (locked by Penumbra or a scanner, read-only, a full disk), changed
    /// on disk and can't be read, or the edit throws, this throws and the open mod is left exactly as it was.
    /// </summary>
    /// <param name="edit">Changes the copy.</param>
    /// <param name="label">What the save history calls the change, kept there so it can be undone; null for one its caller keeps itself.</param>
    /// <param name="moved">After the edit, the options it gave another address (old to new): undoing it moves their set-ups back.</param>
    /// <param name="looksSame">The edit only points at other copies of the same files (a clean-up), so the character needs no redraw.</param>
    public void EditStructure(Action<PenumbraModMeta> edit, string? label = null, Func<IReadOnlyDictionary<OptionRef, OptionRef>>? moved = null,
        bool looksSame = false)
    {
        var change = _change ?? (label == null ? null : new Change(label));
        lock (ModFiles.Gate)
        {
            RequireCurrent();
            var edited = Meta.Clone();
            int before = edited.Revision;
            edit(edited);
            if (edited.Revision == before)
                return;
            bool redraw = !looksSame && ShowsOnRedraw(Meta, edited);
            if (label != null)
                change?.Keep(Backup);
            edited.Save(FolderPath, backupFirst: !CreatedHere);
            Meta = edited;
            _redrawOwed |= redraw;
            _pendingFields.Clear();
            MetaDirty    = false;
            _metaWritten = true;
            _metaStamp   = MetaStamp();
            Revision++;
            if (label != null)
                change?.Wrote(moved?.Invoke());
        }
        if (change != null && change != _change)
            Record(change);
    }

    /// <summary>Whether an edit changed something that shows only once redrawn (<see cref="PenumbraModMeta.ShownOnRedraw"/>), in an option not known to be off.</summary>
    private bool ShowsOnRedraw(PenumbraModMeta before, PenumbraModMeta after)
    {
        bool Off(OptionRef option) => IsOn?.Invoke(option) == false;
        // Once an option came, went or moved, Penumbra may have others picked than were known.
        Func<OptionRef, bool>? skip = Off(OptionRef.Default) || before.FileCarriers().SequenceEqual(after.FileCarriers()) ? Off : null;
        return !before.ShownOnRedraw(skip).SequenceEqual(after.ShownOnRedraw(skip));
    }

    /// <summary>
    /// Makes every labelled <see cref="EditStructure"/> until the result is disposed one change of the save history, called
    /// <paramref name="label"/>. Inside another one it adds to that.
    /// </summary>
    public IDisposable OneChange(string label)
    {
        if (_change != null)
            return new ChangeEnd(null);
        var change = _change = new Change(label);
        return new ChangeEnd(() =>
        {
            _change = null;
            Record(change);
        });
    }

    private void Record(Change change)
    {
        if (change.Record() is { } failure)
            Warn(failure, "[Studio] Could not record a change to {0} in the save history", FolderPath);
    }

    private sealed class ChangeEnd(Action? end) : IDisposable
    {
        private Action? _end = end;

        public void Dispose()
        {
            _end?.Invoke();
            _end = null;
        }
    }

    /// <summary>One change of meta.json for the save history: the file as it was before its first edit, and where its edits moved options.</summary>
    private sealed class Change(string label)
    {
        private BackupOperation? _backup;
        private bool _asked;
        private bool _written;
        private IReadOnlyDictionary<OptionRef, OptionRef> _moved = new Dictionary<OptionRef, OptionRef>();

        public void Keep(Func<string, BackupOperation?>? backup)
        {
            if (_asked)
                return;
            _asked  = true;
            _backup = backup?.Invoke(label);
        }

        public void Wrote(IReadOnlyDictionary<OptionRef, OptionRef>? moved)
        {
            _written = true;
            if (moved is { Count: > 0 })
                _moved = Services.Project.OptionMove.Then(_moved, moved);
        }

        public Exception? Record()
        {
            if (!_written || _backup == null)
            {
                _backup?.Dispose();
                return null;
            }
            _backup.OptionsMoved(_moved);
            return _backup.CommitDone();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Files the mod still needs
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Every file of the mod folder something still needs, as comparison keys: what meta.json points
    /// at (except the entry <paramref name="skipOption"/> / <paramref name="skipGamePath"/>, when
    /// given), and what the ledger says this plugin wrote or will point an entry back at once its
    /// replacement goes. With <paramref name="readDisk"/> the ledger on disk counts too (an update
    /// may have written a newer one). Nothing in it is ever deleted.
    /// </summary>
    public HashSet<string> RelKeysInUse(OptionRef? skipOption = null, string? skipGamePath = null, bool readDisk = false)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Meta.AllFiles())
        {
            if (file.IsAbsolute)
                continue;
            if (skipOption is { } option && file.Option == option && skipGamePath != null && PathNormalizer.SameGamePath(file.GamePath, skipGamePath))
                continue;
            keys.Add(PathNormalizer.RelKey(file.RelPath));
        }

        var ledgers = new List<WriteLedger> { Sidecar.Ledger };
        if (readDisk && StudioProjectStore.LoadLedger(FolderPath) is { } onDisk)
            ledgers.Add(onDisk);
        foreach (var file in ledgers.SelectMany(l => l.Files))
        {
            if (!string.IsNullOrWhiteSpace(file.RelPath))
                keys.Add(PathNormalizer.RelKey(file.RelPath));
            if (!string.IsNullOrWhiteSpace(file.OriginalRelPath))
                keys.Add(PathNormalizer.RelKey(file.OriginalRelPath));
        }
        return keys;
    }

    /// <summary>
    /// Deletes those of <paramref name="rels"/> (paths inside the mod folder) that nothing still needs
    /// (see <see cref="RelKeysInUse"/>). Returns how many were deleted; <paramref name="failed"/> hears
    /// of each one that could not be.
    /// </summary>
    public int DeleteUnused(IEnumerable<string> rels, Action<string, Exception>? failed = null)
    {
        var inUse = RelKeysInUse(readDisk: true);
        int deleted = 0;
        foreach (var rel in rels.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (PathNormalizer.IsAbsolute(rel) || !PathNormalizer.IsSafeRel(rel) || inUse.Contains(PathNormalizer.RelKey(rel)))
                continue;
            try
            {
                var full = PathNormalizer.ToDiskPath(FolderPath, rel);
                if (!File.Exists(full))
                    continue;
                File.Delete(full);
                deleted++;
            }
            catch (Exception ex)
            {
                failed?.Invoke(rel, ex);
            }
        }
        return deleted;
    }

    /// <summary>What <see cref="ForgetOptions"/> changed.</summary>
    public readonly record struct ForgetResult(int DroppedReplacements, int Deleted, string? SaveError);

    /// <summary>
    /// After options left meta.json (already written): what was set up here for them goes too — their
    /// replacements, metadata edits, added items and ledger entries — and whatever was addressed by position follows
    /// the options that moved up (see <see cref="OptionMove.Readdress"/>). The ledger is written at once (the next update reads it from disk);
    /// only then are <paramref name="deleteFiles"/>, the files they carried, deleted, and only those
    /// nothing else still needs. Nothing is deleted when the ledger could not be written.
    /// </summary>
    public ForgetResult ForgetOptions(IReadOnlyCollection<OptionRef> gone, IReadOnlyDictionary<OptionRef, OptionRef> moved,
        IReadOnlyCollection<string> deleteFiles, Action<string, Exception>? failed = null)
    {
        bool Gone(string serialized) => gone.Contains(OptionRef.Parse(serialized));

        // The removed options' entries go before the others move up: left behind, they would sit at
        // the address of the option that takes their place.
        int dropped = Sidecar.Replacements.RemoveAll(r => Gone(r.Option));
        int others = Sidecar.AddedItems.RemoveAll(i => Gone(i.Option)) + Sidecar.Manipulations.RemoveAll(m => Gone(m.Option))
                   + Sidecar.AdoptedCopies.RemoveAll(c => Gone(c.Option)) + Sidecar.ProvidedMaterials.RemoveAll(p => Gone(p.Option));
        bool changed = dropped + others > 0;
        bool ledger = Sidecar.Ledger.Files.RemoveAll(f => Gone(f.Option)) + Sidecar.Ledger.Manipulations.RemoveAll(m => Gone(m.Option)) > 0;
        ledger |= OptionMove.Readdress(Sidecar, moved);

        string? saveError = null;
        if (ledger)
        {
            MarkLedgerDirty();
            try
            {
                Flush();
            }
            catch (Exception ex)
            {
                saveError = ex.Message;   // kept dirty: written with the next flush
            }
        }
        else if (changed)
        {
            MarkSidecarDirty();
        }

        int deleted = saveError == null && deleteFiles.Count > 0 ? DeleteUnused(deleteFiles, failed) : 0;
        return new ForgetResult(dropped, deleted, saveError);
    }

    /// <summary>
    /// After options changed address in meta.json without leaving it (already written): what was set up
    /// here for them follows (see <see cref="OptionMove.Readdress"/>), written at once, since the next
    /// update reads the ledger from disk. Returns why it could not be saved (it is written with the next flush then), or null.
    /// </summary>
    public string? ReaddressOptions(IReadOnlyDictionary<OptionRef, OptionRef> moved)
    {
        if (!OptionMove.Readdress(Sidecar, moved))
            return null;
        MarkLedgerDirty();
        try
        {
            Flush();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Points the project at a folder Penumbra moved it to.</summary>
    public void Relocate(string newFolder)
    {
        SourceLinks.Rebase(Sidecar, FolderPath, newFolder);
        FolderPath = newFolder;
        _metaStamp = MetaStamp();
        Revision++;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Persistence
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Writes what changed: meta.json read fresh first, with the fields edited here put on top; the
    /// sidecar's set-ups, keeping the ledger the file on disk has (an update writes that itself).
    /// </summary>
    public void Flush()
    {
        // meta.json failing (read-only, locked) must not keep the set-ups from being saved: its error comes after.
        Exception? metaError = null;
        if (MetaDirty)
        {
            var change = new Change("Mod details");
            lock (ModFiles.Gate)
            {
                try
                {
                    RequireCurrent();
                    change.Keep(Backup);
                    Meta.Save(FolderPath, backupFirst: !CreatedHere);
                    _pendingFields.Clear();
                    MetaDirty    = false;
                    _metaWritten = true;
                    _metaStamp   = MetaStamp();
                    change.Wrote(null);
                }
                catch (Exception ex) { metaError = ex; }
            }
            Record(change);
        }

        if (SidecarDirty && MetaGone())
        {
            // The mod was deleted or is being replaced: writing the set-ups would make its folder again.
            metaError ??= new IOException("This mod no longer has a meta.json file.");
        }
        else if (SidecarDirty)
        {
            // A sidecar that could not be read is replaced whole once something is changed here.
            StudioProjectStore.SaveSetUps(FolderPath, Sidecar, withLedger: _ledgerDirty || SidecarError != null);
            SidecarDirty  = false;
            SidecarError  = null;
            SidecarOnDisk = true;
            _ledgerDirty  = false;
        }

        if (metaError != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(metaError);
    }

    /// <summary>True once after meta.json was written, so Penumbra can be told to reload the mod.</summary>
    public bool TakeMetaWritten()
    {
        bool written = _metaWritten;
        _metaWritten = false;
        return written;
    }

    /// <summary>The character has to be redrawn once Penumbra read the mod again (<see cref="Resources.ResourceKinds.NeedsRedraw"/>).</summary>
    public void OweRedraw() => _redrawOwed = true;

    /// <summary>True once after <see cref="OweRedraw"/>.</summary>
    public bool TakeRedraw()
    {
        bool owed = _redrawOwed;
        _redrawOwed = false;
        return owed;
    }

    /// <summary>
    /// Reads meta.json again if it changed on disk since this project last read or wrote it (or
    /// whatever its timestamp says, with <paramref name="force"/>), putting pending edits back on
    /// top. Returns whether it was re-read.
    /// </summary>
    public bool RefreshFromDisk(bool force = false) => ReadFromDisk(force) == Reread.Read;

    private enum Reread
    {
        Unchanged,
        Read,
        /// <summary>Changed on disk, but damaged, held by someone else or gone: what is open is older than the file.</summary>
        Unreadable,
    }

    /// <summary>Whether the meta.json this project read or wrote is no longer there.</summary>
    private bool MetaGone() => _metaStamp.Length >= 0 && MetaStamp().Item2 < 0;

    private Reread ReadFromDisk(bool force)
    {
        var stamp = MetaStamp();
        if (stamp == _metaStamp && !force)
            return Reread.Unchanged;
        // A meta.json that was there and is gone is no empty mod: the folder was deleted or is being replaced.
        if (MetaGone())
            return Reread.Unreadable;

        PenumbraModMeta fresh;
        try
        {
            fresh = PenumbraModMeta.Load(FolderPath);
        }
        catch (Exception)
        {
            return Reread.Unreadable;   // mid-write by someone else, or damaged: keep what is open and look again later
        }

        foreach (var (key, value) in _pendingFields)
            fresh.SetTopLevel(key, value);
        Meta = fresh;
        _metaStamp = stamp;
        Revision++;
        return Reread.Read;
    }

    /// <summary>
    /// Before meta.json is written: what is open must be the file as it is on disk now. Saving a copy
    /// read before the file changed would put the older document over the newer one.
    /// </summary>
    private void RequireCurrent()
    {
        if (ReadFromDisk(force: false) == Reread.Unreadable)
            throw new IOException("meta.json changed on disk and can't be read.");
    }

    private (DateTime, long) MetaStamp()
    {
        try
        {
            var info = new FileInfo(Path.Combine(FolderPath, PenumbraModMeta.FileName));
            return info.Exists ? (info.LastWriteTimeUtc, info.Length) : (default, -1);
        }
        catch (Exception)
        {
            return (default, -1);
        }
    }

    public bool FolderExists => Directory.Exists(FolderPath);
}
