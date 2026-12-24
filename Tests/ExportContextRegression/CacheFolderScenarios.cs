using InstantEdit.Services;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Services.Materials;
using InstantEdit.Services.PenumbraMods;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Which folders the cache may use: temp folders and Penumbra's mod folder are refused, and the
/// suggested folder is the parent of Penumbra's mod folder, else local app data.
/// </summary>
internal static class CacheFolderScenarios
{
    public static void Run(string testRoot)
    {
        var temps = new[] { Path.GetTempPath() };
        var drive = Path.GetPathRoot(Path.GetTempPath())!;
        var library = Path.Combine(drive, "ModLibrary");
        var local = Path.Combine(drive, "LocalData");
        Require(CacheFolderRules.IsTemporary(Path.Combine(Path.GetTempPath(), "Somewhere"), temps)
                && CacheFolderRules.IsTemporary("", temps)
                && !CacheFolderRules.IsTemporary(Path.Combine(drive, "Games"), temps), "cache folder rules: temp folders are recognised");
        Require(CacheFolderRules.Problem("  ", temps, null) is not null
                && CacheFolderRules.Problem(Path.GetTempPath(), temps, null) is not null
                && CacheFolderRules.Problem(library, temps, library) is not null
                && CacheFolderRules.Problem(Path.Combine(library, "Sub"), temps, library) is not null
                && CacheFolderRules.Problem(drive, temps, library) is null
                && CacheFolderRules.Problem(drive + "bad\0path", temps, null) is not null, "cache folder rules: problems");
        Require(CacheFolderRules.SuggestedBase(library, local, temps) == drive
                && CacheFolderRules.SuggestedBase(Path.Combine(drive, "Mods", "Library"), local, temps) == Path.Combine(drive, "Mods")
                && CacheFolderRules.SuggestedBase(null, local, temps) == local
                && CacheFolderRules.SuggestedBase(drive, local, temps) == local
                && CacheFolderRules.SuggestedBase(Path.Combine(Path.GetTempPath(), "P"), local, temps) == local, "cache folder rules: suggestion");
        CheckCacheMove(testRoot);
        CheckStartup(testRoot);
        CheckChoice(testRoot);
    }

    /// <summary> What the cache folder window and first-time setup start with, and what choosing a folder sets. </summary>
    private static void CheckChoice(string testRoot)
    {
        var root = Path.Combine(testRoot, "cache-choice");
        Directory.CreateDirectory(root);
        var temps = new[] { Path.GetTempPath() };
        var drive = Path.GetPathRoot(Path.GetTempPath())!;
        var library = Path.Combine(drive, "ModLibrary");
        var local = Path.Combine(drive, "LocalData");
        var tempLocal = Path.Combine(Path.GetTempPath(), "LocalData");
        Require(CacheFolderRules.Prefill(library, local, temps) == drive
                && CacheFolderRules.Prefill(null, local, temps) == local
                && CacheFolderRules.Prefill(null, tempLocal, temps) == ""
                && CacheFolderRules.Prefill(Path.Combine(Path.GetTempPath(), "P"), tempLocal, temps) == "",
            "cache folder choice: the field starts with the suggestion, or empty when even that is refused");
        var games = Path.Combine(drive, "Games");
        Require(CacheFolderRules.SetupPrefill(games, "", library, local, temps) == games
                && CacheFolderRules.SetupPrefill(Path.GetTempPath(), "", library, local, temps) == drive
                && CacheFolderRules.SetupPrefill("", "", library, local, temps) == drive
                && CacheFolderRules.SetupPrefill(Path.GetTempPath(), "", null, tempLocal, temps) == "",
            "cache folder choice: setup keeps a folder outside temp, else starts with the suggestion");
        var waiting = Path.Combine(drive, "Waiting");
        Require(CacheFolderRules.SetupPrefill(Path.GetTempPath(), waiting, library, local, temps) == waiting
                && CacheFolderRules.SetupPrefill(games, waiting, library, local, temps) == waiting,
            "cache folder choice: running setup again keeps a waiting move's folder");
        Require(CacheFolderRules.WindowPrefill(games, "", changedSinceStart: true, library, local, temps) == games
                && CacheFolderRules.WindowPrefill(games, "", changedSinceStart: false, library, local, temps) == drive
                && CacheFolderRules.WindowPrefill(games, waiting, changedSinceStart: true, library, local, temps) == waiting
                && CacheFolderRules.WindowPrefill(Path.GetTempPath(), "", changedSinceStart: false, library, local, temps) == drive,
            "cache folder choice: the window starts with a waiting move, else the folder setup just started using, else the suggestion");

        // Penumbra's folder: no answer, a failed read or none at all is not known yet, read again after the interval.
        var answers = new Queue<Func<Task<string?>>>([
            () => Task.FromResult<string?>(null),
            () => Task.FromException<string?>(new InvalidOperationException("not ready")),
            () => throw new InvalidOperationException("not ready"),
            () => Task.FromResult<string?>(library),
        ]);
        var reads = 0;
        var poll = new ModDirectoryPoll(() => { reads++; return answers.Dequeue()(); });
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var early = poll.Poll(start) || poll.Poll(start.AddSeconds(1)) || poll.Known;
        var afterFault = poll.Poll(start + ModDirectoryPoll.Interval) || poll.Known;
        var afterThrow = poll.Poll(start + ModDirectoryPoll.Interval * 2) || poll.Known;
        var readsBeforeAnswer = reads;
        var answered = poll.Poll(start + ModDirectoryPoll.Interval * 3) && poll.Known && poll.Directory == library;
        var stays = !poll.Poll(start + ModDirectoryPoll.Interval * 9) && reads == 4;
        poll.Restart();
        Require(!early && !afterFault && !afterThrow && readsBeforeAnswer == 3 && answered && stays && !poll.Known,
            "cache folder choice: Penumbra's folder stays unknown until a read answers, read again every interval");

        // A cache start-up just opened holds only the marker and empty folders: nothing to move.
        var fresh = Path.Combine(root, "fresh");
        TextureFiles.EnsureCacheRoot(fresh);
        var used = Path.Combine(root, "used");
        var usedRoot = TextureFiles.EnsureCacheRoot(used);
        File.WriteAllText(Path.Combine(usedRoot, "backups", "model.bak"), "backup");
        var marked = Path.Combine(root, "marked");
        File.WriteAllText(Path.Combine(TextureFiles.EnsureCacheRoot(marked), "TextureSessions.json"), "[]");
        Require(!CacheFolderRules.HoldsFiles(fresh) && !CacheFolderRules.HoldsFiles(Path.Combine(root, "missing"))
                && CacheFolderRules.HoldsFiles(used) && CacheFolderRules.HoldsFiles(marked),
            "cache folder choice: a cache with only its marker and empty folders holds nothing; any other file counts");

        var chosen = Path.Combine(root, "chosen");
        string[] previous = [Path.Combine(root, "older")];
        var same = CacheFolderRules.Choose(used, used.ToUpperInvariant() + Path.DirectorySeparatorChar, false, previous, useAtOnce: true);
        Require(same.CacheDirectory == used && same.Pending == "" && !same.Confirmed && same.Previous.SequenceEqual(previous),
            "cache folder choice: the current folder moves nothing and drops a waiting move");
        var later = CacheFolderRules.Choose(used, chosen, true, previous, useAtOnce: false);
        Require(later.CacheDirectory == used && later.Pending == chosen && later.Confirmed && later.Previous.SequenceEqual(previous),
            "cache folder choice: a cache that holds files moves when Instant Edit next starts");
        var now = CacheFolderRules.Choose(fresh, chosen, false, previous, useAtOnce: true);
        Require(now.CacheDirectory == chosen && now.Pending == "" && now.Confirmed && now.Previous.SequenceEqual([previous[0], fresh]),
            "cache folder choice: a fresh install uses the folder at once and remembers the old one for the next sweep");

        // A cache that doesn't open is left by choosing another folder: the move must get through without it.
        var config = Path.Combine(root, "config");
        Directory.CreateDirectory(config);
        var noTemps = new[] { Path.Combine(drive, "No Temp Here " + Guid.NewGuid().ToString("N")) };
        var gone = Path.Combine(root, "gone");
        var foreign = Path.Combine(root, "foreign");
        Directory.CreateDirectory(TextureFiles.CacheRootFor(foreign));
        File.WriteAllText(Path.Combine(TextureFiles.CacheRootFor(foreign), "someone else's.txt"), "kept");
        foreach (var (current, name) in new[] { (gone, "missing"), (foreign, "foreign") })
        {
            var target = Path.Combine(root, "out-of-" + name);
            var moved = CacheStartup.MovePending(current, target, true, [], config, noTemps, TextureFiles.EnsureCacheRoot, Directory.Exists,
                (from, to, pathFiles) => CacheMove.Run(from, to, config, pathFiles));
            Require(moved.CacheDirectory == target && moved.Pending == "" && moved.Confirmed,
                $"cache folder choice: a move out of a {name} cache that doesn't open still lands");
        }

        // A cache whose folder is reached through a link can't be named: the move still lands, the old cache stays where it is.
        var linkTarget = Path.Combine(root, "link-target");
        var linkedBackup = Path.Combine(linkTarget, TextureFiles.CacheFolder, "backups", "kept.bak");
        Directory.CreateDirectory(Path.GetDirectoryName(linkedBackup)!);
        File.WriteAllText(linkedBackup, "kept");
        var linkedBase = Path.Combine(root, "linked");
        if (Junction(linkedBase, linkTarget))
        {
            var outOfLinked = Path.Combine(root, "out-of-linked");
            var froms = new List<string>();
            var leftLinked = CacheStartup.MovePending(linkedBase, outOfLinked, true, [], config, noTemps, TextureFiles.EnsureCacheRoot, Directory.Exists,
                (from, to, pathFiles) => { froms.Add(from); return CacheMove.Run(from, to, config, pathFiles); });
            Require(leftLinked is { Pending: "", Confirmed: true, Previous: [] } && leftLinked.CacheDirectory == outOfLinked
                    && froms.SequenceEqual([TextureFiles.CacheRootFor(outOfLinked)]) && File.ReadAllText(linkedBackup) == "kept"
                    && leftLinked.Report.Contains(linkedBase),
                "cache folder choice: a move out of a linked cache lands, moves the config folder's backups only and says the old cache stayed");
            var stuckLinked = CacheStartup.MovePending(linkedBase, outOfLinked, true, [], config, noTemps, TextureFiles.EnsureCacheRoot, Directory.Exists,
                (_, _, _) => throw new IOException("disk full"));
            Require(stuckLinked.CacheDirectory == linkedBase && stuckLinked.Pending == outOfLinked,
                "cache folder choice: a move out of a linked cache whose config half fails waits for the next start");
            Directory.Delete(linkedBase);
        }
        else
            Console.WriteLine("[SKIP] cache folder choice: junctions can't be made here");

        // A backup list that couldn't be read is set aside in the cache under a stamped name, which the cache owns.
        var owned = Path.Combine(root, "owned");
        Directory.CreateDirectory(owned);
        bool Owned(string name) { var path = Path.Combine(owned, name); File.WriteAllText(path, ""); return TextureFiles.IsOwnedRootEntry(path); }
        Require(Owned("ModBackups.json.unreadable-20261119T120000") && Owned("CompressedTextures.json.unreadable-20261119T120000")
                && !Owned("ModBackups.json.unreadable-x") && !Owned("TextureSessions.json.unreadable-20261119T120000")
                && !Owned("CompressedTextures.json.unreadable-20261119T120000.txt"),
            "cache folder choice: set-aside backup lists belong to the cache");
        Require(Owned("History.json") && Owned("History.json.tmp") && Owned("History.json.unreadable-20261121T120000")
                && Owned($"History.json.{Guid.NewGuid():N}.tmp") && !Owned("History.json.x.tmp"),
            "cache folder choice: the save history log, its temporary copies and a set-aside copy belong to the cache");
        var kept = Path.Combine(owned, "history-kept");
        Directory.CreateDirectory(kept);
        Require(TextureFiles.IsOwnedRootEntry(kept), "cache folder choice: the save history's kept copies belong to the cache");

        // The previews' folders stay in the cache once made: a cache whose marker a temp cleaner removed still opens with them.
        var unmarked = Path.Combine(root, "unmarked");
        foreach (var preview in PreviewFolders)
            Directory.CreateDirectory(Path.Combine(TextureFiles.CacheRootFor(unmarked), preview));
        try
        {
            TextureFiles.EnsureCacheRoot(unmarked);
            Require(true, "cache folder choice: every preview's folder belongs to the cache");
        }
        catch (IOException e) { Fail($"cache folder choice: every preview's folder belongs to the cache ({e.Message})"); }
        CheckMarker(root);
        CheckInsideCurrentCache(root);
    }

    /// <summary> A new cache inside a folder the current one keeps files in is refused, as the move would leave that folder's files; other places in it work. </summary>
    private static void CheckInsideCurrentCache(string root)
    {
        var noTemps = new[] { Path.Combine(Path.GetPathRoot(root)!, "No Temp Here " + Guid.NewGuid().ToString("N")) };
        var current = Path.Combine(root, "inside");
        var cache = TextureFiles.EnsureCacheRoot(current);
        var backup = Path.Combine(cache, "backups", "model.bak");
        File.WriteAllText(backup, "backup");
        string? Problem(string folder) => CacheFolderRules.Problem(folder, noTemps, null, current);
        Require(Problem(Path.Combine(cache, "backups")) is not null && Problem(Path.Combine(cache, "BACKUPS", "Deeper") + Path.DirectorySeparatorChar) is not null
                && Problem(Path.Combine(cache, "painter")) is not null,
            "cache folder choice: a folder inside one of the current cache's own folders is refused, made already or not");
        Require(Problem(cache) is null && Problem(current) is null && Problem(root) is null && Problem(Path.Combine(cache, "Mine")) is null
                && Problem(Path.Combine(current, "backups")) is null && Problem(cache + " 2") is null
                && CacheFolderRules.Problem(Path.Combine(cache, "backups"), noTemps, null) is null,
            "cache folder choice: the current cache itself, its parents and other folders are not");

        var config = Path.Combine(root, "inside-config");
        Directory.CreateDirectory(config);
        CacheStartup.PendingOutcome Move(string pending) => CacheStartup.MovePending(current, pending, true, [], config, noTemps, TextureFiles.EnsureCacheRoot,
            Directory.Exists, (from, to, pathFiles) => CacheMove.Run(from, to, config, pathFiles));
        var refused = Move(Path.Combine(cache, "backups"));
        Require(refused.CacheDirectory == current && refused.Pending == "" && refused.Report.Length > 0 && File.Exists(backup),
            "cache folder choice: a move already waiting for such a folder is dropped and the cache stays");
        var moved = Move(cache);
        Require(moved.CacheDirectory == cache && moved.Report.Length == 0 && !File.Exists(backup)
                && File.ReadAllText(Path.Combine(TextureFiles.CacheRootFor(cache), "backups", "model.bak")) == "backup",
            "cache folder choice: a move into the current cache folder itself takes the backups along");
    }

    /// <summary> An ownership marker left empty or cut off by a crash counts as a missing one; one that reads as something else is still refused. </summary>
    private static void CheckMarker(string root)
    {
        var folder = Path.Combine(root, "marker");
        var cache = TextureFiles.EnsureCacheRoot(folder);
        var marker = Path.Combine(cache, TextureFiles.CacheMarker);
        var good = File.ReadAllText(marker);
        var backup = Path.Combine(cache, "backups", "model.bak");
        File.WriteAllText(backup, "backup");
        string? Open()
        {
            try { return TextureFiles.EnsureCacheRoot(folder) == cache ? null : "another folder"; }
            catch (Exception e) { return e.GetType().Name; }
        }
        foreach (var (damage, name) in new[] { ("", "empty"), (good[..(good.Length / 2)], "cut-off"), (new string('\0', good.Length), "zeroed") })
        {
            File.WriteAllText(marker, damage);
            var problem = Open();
            Require(problem is null && File.ReadAllText(marker) == good && File.ReadAllText(backup) == "backup"
                    && Directory.EnumerateFiles(cache).SequenceEqual([marker]),
                $"cache folder choice: a cache whose marker is {name} opens again and gets a whole one ({problem})");
        }
        File.WriteAllText(marker, "{\"schema\":\"something.else\",\"version\":1}");
        Require(Open() == nameof(IOException), "cache folder choice: a whole marker of something else is still refused");
        File.WriteAllText(marker, "");
        File.WriteAllText(Path.Combine(cache, "notes.txt"), "user file");
        Require(Open() == nameof(IOException) && File.ReadAllText(marker).Length == 0,
            "cache folder choice: a damaged marker doesn't claim a folder that holds anything else");
    }

    private static readonly string[] PreviewFolders =
    [
        AnimationPreviewRules.CacheFolder, FilePreviewKind.Physics.CacheFolder, FilePreviewKind.HeadTracking.CacheFolder, MaterialPreviewService.CacheFolder,
        ItemEffectService.CacheFolder,
    ];

    /// <summary> Start-up: the pending move's outcomes, the sweep, where the stores open, and the stores that refuse writes while the cache is unavailable. </summary>
    private static void CheckStartup(string testRoot)
    {
        var root = Path.Combine(testRoot, "cache-startup");
        var config = Path.Combine(root, "config");
        Directory.CreateDirectory(config);
        var drive = Path.GetPathRoot(Path.GetTempPath())!;
        // The test folders sit in temp; these runs are given a temp list without it, so only the checks that want a temp folder see one.
        var noTemps = new[] { Path.Combine(drive, "No Temp Here " + Guid.NewGuid().ToString("N")) };
        var temps = new[] { Path.GetTempPath() };
        CheckUnavailableStore(root);
        CheckTempForms(root);

        // Where the stores open.
        var cacheRoot = Path.Combine(root, "cache");
        Require(CacheStartup.Choose(false, null) == CacheStartup.Roots.Today && CacheStartup.Choose(false, cacheRoot) == CacheStartup.Roots.Today
                && CacheStartup.Choose(true, cacheRoot) == CacheStartup.Roots.Cache && CacheStartup.Choose(true, null) == CacheStartup.Roots.Unavailable,
            "cache startup: stores keep today's roots until the folder is confirmed, then use the cache, or refuse when it failed");
        Require(CacheStartup.BackupRoot(CacheStartup.Roots.Today, cacheRoot, config) == cacheRoot
                && CacheStartup.BackupRoot(CacheStartup.Roots.Today, null, config) == config
                && CacheStartup.BackupRoot(CacheStartup.Roots.Cache, cacheRoot, config) == cacheRoot
                && CacheStartup.BackupRoot(CacheStartup.Roots.Unavailable, null, config) is null,
            "cache startup: model backups open in the cache (the config folder while an unconfirmed cache fails), and refuse when a confirmed one fails");
        Require(CacheStartup.RecoveryRoot(CacheStartup.Roots.Today, cacheRoot, config) == config
                && CacheStartup.RecoveryRoot(CacheStartup.Roots.Today, null, config) == config
                && CacheStartup.RecoveryRoot(CacheStartup.Roots.Cache, cacheRoot, config) == cacheRoot
                && CacheStartup.RecoveryRoot(CacheStartup.Roots.Unavailable, null, config) is null,
            "cache startup: records and backup lists stay in the config folder until confirmed, then open in the cache, or are refused");
        Require(CacheStartup.ImportsLegacy(false) && !CacheStartup.ImportsLegacy(true),
            "cache startup: older versions' animation records come back to the config folder only until the folder is confirmed");
        Reject(() => CacheStartup.RequireRecovery(true), "cache startup: a save or undo is refused while its backups' folder is unavailable");
        CacheStartup.RequireRecovery(false);
        Require(true, "cache startup: and goes ahead otherwise");

        // When the sweep runs.
        var games = Path.Combine(drive, "Games");
        Require(CacheStartup.ShouldSweep(false, false, true, games, cacheRoot, temps, null)
                && CacheStartup.ShouldSweep(false, true, false, games, cacheRoot, temps, null)
                && !CacheStartup.ShouldSweep(true, true, true, games, cacheRoot, temps, null)
                && !CacheStartup.ShouldSweep(false, false, false, games, cacheRoot, temps, null)
                && !CacheStartup.ShouldSweep(false, true, true, Path.GetTempPath(), cacheRoot, temps, null)
                && !CacheStartup.ShouldSweep(false, true, true, games, null, temps, null),
            "cache startup: the sweep runs into a cache outside temp that opened, once confirmed or set up, and never right after a move");
        // A cache inside Penumbra's mod folder isn't swept or confirmed, and says why; while that folder can't be read, start-up goes on.
        var library = Path.Combine(drive, "ModLibrary");
        var inLibrary = Path.Combine(library, "Cache");
        var inLibraryRoot = TextureFiles.CacheRootFor(inLibrary);
        Require(!CacheStartup.ShouldSweep(false, true, true, inLibrary, inLibraryRoot, temps, library)
                && CacheStartup.SweepBlock(inLibraryRoot, library) is not null
                && CacheStartup.ShouldSweep(false, true, true, inLibrary, inLibraryRoot, temps, null)
                && CacheStartup.SweepBlock(inLibraryRoot, null) is null && CacheStartup.SweepBlock(inLibraryRoot, "") is null
                && CacheStartup.ShouldSweep(false, true, true, games, cacheRoot, temps, library)
                && CacheStartup.SweepBlock(TextureFiles.CacheRootFor(games), library) is null && CacheStartup.SweepBlock(null, library) is null,
            "cache startup: no sweep into a cache inside Penumbra's mod folder when that folder is known, and the report says why");

        // The waiting move.
        var current = Path.Combine(root, "current");
        var pending = Path.Combine(root, "pending");
        string[] none = [];
        var refusedMove = CacheStartup.MovePending(current, pending, false, ["older"], config, noTemps,
            _ => throw new IOException("The cache folder must be empty or already used by Instant Edit."), Directory.Exists,
            (_, _, _) => throw new InvalidOperationException("not reached"));
        Require(refusedMove is { CacheDirectory: var refusedDirectory, Pending: "", Confirmed: false, Previous: ["older"] }
                && refusedDirectory == current && refusedMove.Report.Length > 0,
            "cache startup: a refused target clears the pending folder and leaves the rest as it was");
        var ran = false;
        var tempMove = CacheStartup.MovePending(current, pending, false, none, config, temps,
            _ => throw new InvalidOperationException("not reached"), Directory.Exists, (_, _, _) => { ran = true; return new CacheMoveResult(0, []); });
        Require(!ran && tempMove is { Pending: "", Confirmed: false, Report.Length: > 0 } && tempMove.CacheDirectory == current,
            "cache startup: a pending temp folder is refused before anything opens or moves");
        var failedMove = CacheStartup.MovePending(current, pending, false, none, config, noTemps, TextureFiles.EnsureCacheRoot, Directory.Exists,
            (_, _, _) => throw new IOException("disk full"));
        Require(failedMove.CacheDirectory == current && failedMove.Pending == pending && !failedMove.Confirmed && failedMove.Report.Contains("disk full"),
            "cache startup: a move that fails later keeps the pending folder for the next start");
        IReadOnlyList<string>? files = null;
        var moved = CacheStartup.MovePending(current, pending, false, none, config, noTemps, TextureFiles.EnsureCacheRoot, Directory.Exists,
            (from, to, pathFiles) => { files = pathFiles; return new CacheMoveResult(3, ["backups/a.bak: in use"], 1); });
        var newRoot = TextureFiles.CacheRootFor(pending);
        Require(moved is { Pending: "", Confirmed: true, Previous: [var remembered] } && remembered == current && moved.CacheDirectory == pending
                && moved.Report.Contains("backups/a.bak: in use")
                && files is { Count: 7 } && files.Contains(Path.Combine(newRoot, "TextureSessions.json")) && files.Contains(Path.Combine(config, "PainterJobs.json"))
                && files.Contains(Path.Combine(newRoot, "History.json")) && files.Contains(Path.Combine(config, "History.json")),
            "cache startup: a finished move confirms the new folder, remembers the old one, rewrites the saved paths and lists the files it left");
        var clean = CacheStartup.MovePending(current, pending, false, none, config, noTemps, TextureFiles.EnsureCacheRoot, Directory.Exists,
            (_, _, _) => new CacheMoveResult(0, []));
        Require(clean.Report.Length == 0, "cache startup: a move that left nothing behind has nothing to say");

        CheckSweep(root, config, noTemps);

        var readOnly = new InstantEdit.Services.TextureCompression.TextureBackupStore(config, readOnly: true);
        readOnly.Load();
        Reject(() => readOnly.MarkRestored([Path.Combine(root, "a.tex")]), "cache startup: a read-only compression list refuses changes");
        readOnly.MarkRestored([]);
        Require(readOnly.ReadOnly && readOnly.ClearRestored([Path.Combine(root, "a.tex")]) == 0,
            "cache startup: a read-only compression list says so, and asking it to change nothing is not refused");
        Require(!readOnly.IsRestored(Path.Combine(root, "a.tex")) && !File.Exists(Path.Combine(config, "CompressedTextures.json"))
                && readOnly.Expire(root, DateTimeOffset.UtcNow) == (0, 0),
            "cache startup: and keeps nothing, writes nothing and expires nothing");
        var studio = new InstantEdit.Studio.Services.Backups.ModBackupStore(config, readOnly: true);
        studio.Load();
        Reject(() => studio.Begin(Path.Combine(root, "Ring Mod"), Guid.Empty, "Applied 1 fix", root), "cache startup: a read-only mod backup list refuses new operations");
        studio.Expire(DateTime.UtcNow, root);
        Require(!File.Exists(Path.Combine(config, "ModBackups.json")), "cache startup: and writes nothing");
    }

    /// <summary> A store with no folder refuses every write and reads nothing, from the working folder or anywhere else. </summary>
    private static void CheckUnavailableStore(string root)
    {
        const string Mod = "Ring Mod", Model = "chara/equipment/e0001/model/c0101e0001_rir.mdl";
        var unavailable = ModelBackupStore.Unavailable("x");
        var source = Path.Combine(root, "model.mdl");
        File.WriteAllText(source, "model");
        var working = Path.Combine(root, "working");
        Directory.CreateDirectory(working);
        var before = Environment.CurrentDirectory;
        string? Message(Action action)
        {
            try { action(); return null; }
            catch (IOException e) { return e.Message; }
        }
        ManagedBackupTarget described;
        string? created, resolved, cleared;
        int listed;
        try
        {
            // A store whose folder were "" would resolve against the working folder: put one there that would be found.
            Environment.CurrentDirectory = working;
            described = unavailable.Describe(Mod, Model);
            var planted = Path.Combine(working, "Backups", described.Id, "c0101e0001_rir.mdl.20261101T000000.000000Z.bak");
            Directory.CreateDirectory(Path.GetDirectoryName(planted)!);
            File.WriteAllText(planted, "planted");
            created = Message(() => unavailable.Create(source, Mod, Model));
            resolved = Message(() => unavailable.Resolve(described.Id, Path.GetFileName(planted)));
            cleared = Message(() => unavailable.Clear(described.Id));
            listed = unavailable.List(Mod, Model).Count;
            unavailable.Cleanup(DateTimeOffset.UtcNow.AddYears(10));
            Require(File.Exists(planted) && Directory.EnumerateFileSystemEntries(working, "*", SearchOption.AllDirectories).Count() == 3,
                "cache startup: an unavailable backup store reads, deletes and writes nothing in the working folder");
        }
        finally { Environment.CurrentDirectory = before; }
        Require(created == "x" && resolved == "x" && cleared == "x" && listed == 0 && described.Id.Length == 64 && described.Directory.Length == 0,
            "cache startup: an unavailable backup store refuses backups, restores and clearing, lists none and still describes targets");
    }

    /// <summary> A temp folder named in its short (8.3) form, or the default temp folder under another TEMP, is still temp. </summary>
    private static void CheckTempForms(string root)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Require(CacheFolderRules.TempRoots().Contains(Path.Combine(local, "Temp"), StringComparer.OrdinalIgnoreCase)
                && CacheFolderRules.IsTemporary(Path.Combine(local, "Temp", "Somewhere"), CacheFolderRules.TempRoots()),
            "cache folder rules: local app data's Temp is a temp folder, whatever TEMP says");
        var longFolder = Path.Combine(root, "A Long Temp Folder Name");
        Directory.CreateDirectory(longFolder);
        var buffer = new System.Text.StringBuilder(1024);
        var length = GetShortPathName(longFolder, buffer, (uint)buffer.Capacity);
        var shortFolder = length > 0 && length < buffer.Capacity ? buffer.ToString() : longFolder;
        if (string.Equals(shortFolder, longFolder, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("[INFO] cache folder rules: this volume makes no short names; the short-form checks are skipped.");
            return;
        }
        Console.WriteLine($"[INFO] cache folder rules: short form {shortFolder}");
        Require(CacheFolderRules.IsTemporary(Path.Combine(longFolder, "Base"), [shortFolder])
                && CacheFolderRules.IsTemporary(Path.Combine(shortFolder, "Base"), [longFolder])
                && !CacheFolderRules.IsTemporary(Path.Combine(root, "Elsewhere"), [shortFolder]),
            "cache folder rules: a temp folder's short and long forms name the same folder");
        Require(string.Equals(CacheFolderRules.LongPath(Path.Combine(shortFolder, "Not Made Yet")), Path.Combine(longFolder, "Not Made Yet"), StringComparison.OrdinalIgnoreCase),
            "cache folder rules: the long form of a path whose end doesn't exist yet spells out the part that does");
    }

    /// <summary>
    /// The sweep: the config folder, and what earlier moves left in the old caches, while a file a later run may move stays
    /// there. A file that stays for good is reported once, under its folder, and doesn't keep the folder remembered.
    /// </summary>
    private static void CheckSweep(string root, string config, string[] noTemps)
    {
        var previous = Path.Combine(root, "previous");
        var oldRoot = TextureFiles.EnsureCacheRoot(previous);
        var cacheRoot = TextureFiles.EnsureCacheRoot(Path.Combine(root, "swept"));
        var session = Guid.NewGuid().ToString("N");
        void Put(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
        CacheMoveResult Run(string from, string to, IReadOnlyList<string> pathFiles) => CacheMove.Run(from, to, config, pathFiles);
        var oldImage = Path.Combine(oldRoot, "texture-edits", session, "x.tga");
        Put(oldImage, "old working image");
        Put(Path.Combine(cacheRoot, "texture-edits", session, "x.tga"), "new working image");
        var moving = Path.Combine(oldRoot, "texture-edits", session, "y.tga");
        Put(moving, "moves");

        var first = CacheStartup.Sweep(cacheRoot, false, [previous], config, Directory.Exists, Run);
        Require(first is { Confirmed: true, Previous: [] } && File.Exists(oldImage) && !File.Exists(moving)
                && File.Exists(Path.Combine(cacheRoot, "texture-edits", session, "y.tga"))
                && first.Report.Contains(oldRoot) && first.Report.Contains(Path.Combine("texture-edits", session, "x.tga")),
            "cache startup: a file the old cache keeps for good is reported once under its folder, and the folder is forgotten");

        var held = Path.Combine(oldRoot, "texture-edits", session, "held.tga");
        Put(held, "held");
        CacheStartup.SweepOutcome heldSweep;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
            heldSweep = CacheStartup.Sweep(cacheRoot, true, [previous], config, Directory.Exists, Run);
        Require(heldSweep.Previous is [var kept] && kept == previous && File.Exists(held) && heldSweep.Report.Contains(Path.Combine("texture-edits", session, "held.tga")),
            "cache startup: a file held open in the old cache keeps the folder remembered");
        var released = CacheStartup.Sweep(cacheRoot, true, heldSweep.Previous, config, Directory.Exists, Run);
        Require(released.Previous is [] && !File.Exists(held) && File.ReadAllText(Path.Combine(cacheRoot, "texture-edits", session, "held.tga")) == "held",
            "cache startup: once it is free, the next sweep takes it and forgets the folder");

        string? from = null;
        var gone = CacheStartup.Sweep(cacheRoot, true, [Path.Combine(root, "never made")], config, Directory.Exists,
            (source, _, _) => { from = source; return new CacheMoveResult(0, []); });
        Require(gone.Previous is [] && from == cacheRoot,
            "cache startup: an old cache that is gone from a drive that is there is forgotten, and the sweep takes only the config folder");

        // An old cache on a drive that isn't plugged in stays remembered, through a sweep and a move, until the drive is back.
        var unplugged = Path.Combine(root, "unplugged");
        var unpluggedRoot = TextureFiles.CacheRootFor(unplugged);
        var unpluggedVolume = Path.GetPathRoot(unpluggedRoot)!;
        bool DriveOut(string path) => !string.Equals(path, unpluggedRoot, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(path, unpluggedVolume, StringComparison.OrdinalIgnoreCase) && Directory.Exists(path);
        string? absentFrom = null;
        var absent = CacheStartup.Sweep(cacheRoot, true, [unplugged], config, DriveOut,
            (source, _, _) => { absentFrom = source; return new CacheMoveResult(0, []); });
        Require(absent.Previous is [var waiting] && waiting == unplugged && absentFrom == cacheRoot && absent.Report.Length == 0,
            "cache startup: an old cache on a drive that isn't there stays remembered, and the sweep takes only the config folder");
        var absentMove = CacheStartup.MovePending(Path.Combine(root, "swept"), Path.Combine(root, "swept-elsewhere"), true, [unplugged], config, noTemps,
            TextureFiles.EnsureCacheRoot, DriveOut, (_, _, _) => new CacheMoveResult(0, []));
        Require(absentMove.Previous is [var movedAway, var stillWaiting] && movedAway == Path.Combine(root, "swept") && stillWaiting == unplugged,
            "cache startup: a move while that drive is out keeps remembering it");
        Put(Path.Combine(TextureFiles.EnsureCacheRoot(unplugged), "texture-edits", session, "back.tga"), "back");
        var pluggedIn = CacheStartup.Sweep(cacheRoot, true, absent.Previous, config, Directory.Exists, Run);
        Require(pluggedIn.Previous is [] && File.ReadAllText(Path.Combine(cacheRoot, "texture-edits", session, "back.tga")) == "back",
            "cache startup: once the drive is back, the next sweep takes its backups and forgets it");
        var configKept = CacheStartup.Sweep(cacheRoot, true, [previous], config, Directory.Exists,
            (_, _, _) => new CacheMoveResult(0, ["Backups/a.bak: a different file is already at the target"], 0, 1, 0));
        Require(configKept.Previous is [] && configKept.Report.Contains(config) && configKept.Report.Contains("Backups/a.bak"),
            "cache startup: what the config folder keeps is reported, and doesn't hold on to the old cache");
        var failed = CacheStartup.Sweep(cacheRoot, false, [previous], config, Directory.Exists, (_, _, _) => throw new IOException("disk full"));
        Require(failed is { Confirmed: false, Previous: [var unchanged] } && unchanged == previous
                && failed.Report.Contains(oldRoot) && failed.Report.Contains("disk full"),
            "cache startup: a sweep that fails changes nothing and says why");
        File.Delete(oldImage);
        // Two compression lists both hold live entries: the old one stays, remembered and reported on every start.
        var oldList = Path.Combine(oldRoot, "CompressedTextures.json");
        var listedBackup = Path.Combine("texture-backups", new string('C', 64) + ".tex");
        Put(oldList, $"{{\"Version\":1,\"Compressed\":[{{\"Backup\":{System.Text.Json.JsonSerializer.Serialize(Path.Combine(oldRoot, listedBackup))}}}]}}");
        Put(Path.Combine(cacheRoot, "CompressedTextures.json"), "{\"Version\":1,\"Compressed\":[],\"Kept\":[]}");
        var listed = CacheStartup.Sweep(cacheRoot, true, [previous], config, Directory.Exists, Run);
        var again = CacheStartup.Sweep(cacheRoot, true, listed.Previous, config, Directory.Exists, Run);
        Require(listed.Previous is [var listKept] && listKept == previous && again.Previous is [_] && File.Exists(oldList)
                && listed.Report.Contains(oldRoot) && listed.Report.Contains("CompressedTextures.json") && again.Report == listed.Report,
            "cache startup: a second backup list in the old cache keeps it remembered and is reported on every start");
        var keptList = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(oldList))!;
        Require((string?)keptList["Compressed"]![0]!["Backup"] == Path.Combine(cacheRoot, listedBackup),
            "cache startup: the kept second list names its backups where they now sit");
        File.Delete(oldList);

        // One old cache whose run fails stays remembered; the others and the move go on.
        var second = Path.Combine(root, "previous-two");
        var secondRoot = TextureFiles.EnsureCacheRoot(second);
        CacheMoveResult FailFirst(string from, string to, IReadOnlyList<string> pathFiles)
            => string.Equals(from, oldRoot, StringComparison.OrdinalIgnoreCase) ? throw new IOException("disk full") : Run(from, to, pathFiles);
        var oneFailed = CacheStartup.Sweep(cacheRoot, false, [previous, second], config, Directory.Exists, FailFirst);
        Require(oneFailed is { Confirmed: true, Previous: [var stillThere] } && stillThere == previous
                && oneFailed.Report.Contains(oldRoot),
            "cache startup: an old cache whose sweep fails stays remembered without stopping the other or the confirmation");
        var movedOn = CacheStartup.MovePending(Path.Combine(root, "swept"), Path.Combine(root, "swept-next"), true, [previous], config, noTemps,
            TextureFiles.EnsureCacheRoot, Directory.Exists, (from, to, pathFiles) => string.Equals(from, oldRoot, StringComparison.OrdinalIgnoreCase)
                ? throw new IOException("disk full") : new CacheMoveResult(0, []));
        Require(movedOn is { Pending: "", Confirmed: true, Previous: [var movedFrom, var failedOld] } && movedFrom == Path.Combine(root, "swept") && failedOld == previous
                && movedOn.Report.Contains(oldRoot),
            "cache startup: an old cache that fails after the main move is remembered, and the move still finishes");

        // What the config folder keeps is named under it.
        var configTarget = new string('d', 64);
        var configBackup = Path.Combine(config, "Backups", configTarget, "d.mdl.20261105T000000.000000Z.bak");
        Put(configBackup, "config copy");
        Put(Path.Combine(cacheRoot, "backups", configTarget, "d.mdl.20261105T000000.000000Z.bak"), "cache copy");
        var named = CacheStartup.Sweep(cacheRoot, true, [], config, Directory.Exists, Run);
        Require(named.Report.Contains(config) && named.Report.Contains(Path.Combine("Backups", configTarget, "d.mdl.20261105T000000.000000Z.bak")),
            "cache startup: what the config folder keeps is named under the config folder");
        File.Delete(configBackup);

        // A read-only original whose copy is checked at the target, or whose target holds the same bytes, still goes.
        var roFrom = TextureFiles.EnsureCacheRoot(Path.Combine(root, "read-only-old"));
        var roTo = TextureFiles.EnsureCacheRoot(Path.Combine(root, "read-only-new"));
        var job = Guid.NewGuid().ToString("N");
        var roSame = Path.Combine(roFrom, "painter", job, "same.png");
        var roCopied = Path.Combine(roFrom, "painter", job, "copied.png");
        Put(roSame, "same");
        Put(Path.Combine(roTo, "painter", job, "same.png"), "same");
        Put(roCopied, "copied");
        File.SetAttributes(roSame, FileAttributes.ReadOnly);
        File.SetAttributes(roCopied, FileAttributes.ReadOnly);
        var readOnlyMove = CacheMove.Run(roFrom, roTo, Path.Combine(root, "read-only-config"), [], alwaysCopy: true);
        Require(!File.Exists(roSame) && !File.Exists(roCopied) && readOnlyMove is { Moved: 2, Kept.Count: 0 }
                && File.ReadAllText(Path.Combine(roTo, "painter", job, "copied.png")) == "copied",
            "cache move: a read-only original is deleted once its copy is checked, or its target holds the same bytes");

        CheckSecondMove(root, config, noTemps, Run);
    }

    /// <summary> A to B with A keeping a held file, then B to C before A was emptied: A's file still reaches C, and both are forgotten once empty. </summary>
    private static void CheckSecondMove(string root, string config, string[] noTemps, Func<string, string, IReadOnlyList<string>, CacheMoveResult> run)
    {
        var a = Path.Combine(root, "move-a");
        var b = Path.Combine(root, "move-b");
        var c = Path.Combine(root, "move-c");
        var aRoot = TextureFiles.EnsureCacheRoot(a);
        var session = Guid.NewGuid().ToString("N");
        var held = Path.Combine(aRoot, "texture-edits", session, "held.tga");
        Directory.CreateDirectory(Path.GetDirectoryName(held)!);
        File.WriteAllText(held, "held");
        File.WriteAllText(Path.Combine(aRoot, "texture-edits", session, "free.tga"), "free");
        CacheStartup.PendingOutcome toB;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
            toB = CacheStartup.MovePending(a, b, false, [], config, noTemps, TextureFiles.EnsureCacheRoot, Directory.Exists, run);
        var bRoot = TextureFiles.CacheRootFor(b);
        Require(toB is { CacheDirectory: var atB, Confirmed: true, Previous: [var rememberedA] } && atB == b && rememberedA == a && File.Exists(held)
                && File.Exists(Path.Combine(bRoot, "texture-edits", session, "free.tga")) && toB.Report.Contains(aRoot),
            "cache startup: a move whose old cache holds a file open remembers that folder and names it");

        var toC = CacheStartup.MovePending(b, c, true, toB.Previous, config, noTemps, TextureFiles.EnsureCacheRoot, Directory.Exists, run);
        var cRoot = TextureFiles.CacheRootFor(c);
        Require(toC is { CacheDirectory: var atC, Previous: [var rememberedB] } && atC == c && rememberedB == b && !File.Exists(held)
                && File.ReadAllText(Path.Combine(cRoot, "texture-edits", session, "held.tga")) == "held"
                && File.ReadAllText(Path.Combine(cRoot, "texture-edits", session, "free.tga")) == "free",
            "cache startup: a second move takes the first old cache's file too, and forgets that folder once it is empty");
        var start = CacheStartup.Sweep(cRoot, true, toC.Previous, config, Directory.Exists, run);
        Require(start.Previous is [] && start.Report.Length == 0, "cache startup: the next start forgets the second old folder too");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string longPath, System.Text.StringBuilder shortPath, uint bufferLength);

    private static void CheckCacheMove(string testRoot)
    {
        var root = Path.Combine(testRoot, "cache-move");
        var from = TextureFiles.EnsureCacheRoot(Path.Combine(root, "old"));
        var to = TextureFiles.EnsureCacheRoot(Path.Combine(root, "new"));
        var config = Path.Combine(root, "config");
        var target = new string('a', 64);
        var job = Guid.NewGuid().ToString("N");
        var session = Guid.NewGuid().ToString("N");
        void Put(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }

        var oldBackup = Path.Combine(from, "backups", target, "a.mdl.20261101T000000.000000Z.bak");
        var configBackup = Path.Combine(config, "Backups", target, "b.pap.20261102T000000.000000Z.bak");
        var newBackup = Path.Combine(to, "backups", target, "c.mdl.20261103T000000.000000Z.bak");
        Put(oldBackup, "a");
        Put(configBackup, "b");
        Put(newBackup, "c");
        Put(Path.Combine(from, "texture-edits", session, "x.tga"), "old working image");
        Put(Path.Combine(to, "texture-edits", session, "x.tga"), "new working image");
        Put(Path.Combine(from, "texture-edits", session, "same.tga"), "same");
        Put(Path.Combine(to, "texture-edits", session, "same.tga"), "same");
        Put(Path.Combine(from, "notes.txt"), "user file");
        Put(Path.Combine(from, "imports", job, "model.mdl"), "model");
        foreach (var preview in PreviewFolders)
            Put(Path.Combine(from, preview, session, "preview.bin"), "preview");
        Put(Path.Combine(from, "package-imports", "Some Package", "mesh.dae"), "mesh");
        Put(Path.Combine(from, "package-imports", "Some Package", "blender-exports.json"),
            "{\"models\":[{\"file\":\"Blender/mesh.fbx\",\"sources\":[" + System.Text.Json.JsonSerializer.Serialize(Path.Combine(from, "package-imports", "Some Package", "mesh.dae").Replace('\\', '/')) + "]}]}");
        Put(Path.Combine(config, "AnimationEdits", job, "journal.json"), "{}");
        Put(Path.Combine(config, "AnimationEdits", "timeline-autosave.json"), "{}");
        Put(Path.Combine(config, "ModBackups.json"), "{\"Version\":1,\"Entries\":[]}");
        var sibling = from + " Old\\kept.bak";
        string Json(string value) => System.Text.Json.JsonSerializer.Serialize(value);
        Put(Path.Combine(config, "TextureSessions.json"),
            $"[{{\"CacheRoot\":{Json(from)},\"LastBackup\":{Json(from + "\\backups\\x.bak")},\"Versions\":[{{\"Backup\":{Json(from + "\\backups\\y.bak")}}}],\"ModRoot\":{Json(sibling)},\"ProjectPath\":{Json(from.Replace('\\', '/') + "/painter/x.spp")},\"Upper\":{Json(from.ToUpperInvariant() + "\\backups\\z.bak")},\"Width\":512,\"Paused\":true,\"Gone\":null}}]");
        Put(Path.Combine(config, "CompressedTextures.json"),
            $"{{\"Version\":1,\"Compressed\":[{{\"Backup\":{Json(Path.Combine(from, "texture-backups", new string('B', 64) + ".tex"))}}}]}}");
        IReadOnlyList<string> pathFiles = [Path.Combine(config, "TextureSessions.json"), Path.Combine(to, "CompressedTextures.json")];

        var result = CacheMove.Run(from, to, config, pathFiles);
        var history = Path.Combine(to, "backups", target);
        Require(File.Exists(Path.Combine(history, Path.GetFileName(oldBackup))) && File.Exists(Path.Combine(history, Path.GetFileName(configBackup)))
                && File.ReadAllText(newBackup) == "c" && !File.Exists(oldBackup) && !File.Exists(configBackup),
            "cache move: old cache and config backups merge into the new backups folder");
        Require(File.Exists(Path.Combine(from, "notes.txt")) && File.Exists(Path.Combine(from, "imports", job, "model.mdl")),
            "cache move: entries the cache doesn't own and scratch folders stay behind");
        Require(PreviewFolders.All(preview => File.Exists(Path.Combine(from, preview, session, "preview.bin")) && !Directory.Exists(Path.Combine(to, preview))),
            "cache move: the previews' folders stay behind");
        Require(File.ReadAllText(Path.Combine(to, "package-imports", "Some Package", "mesh.dae")) == "mesh"
                && !Directory.Exists(Path.Combine(from, "package-imports", "Some Package")),
            "cache move: the Mod Browser's extractions move with the cache");
        var oldImports = Path.Combine(from, "package-imports");
        var newImports = Path.Combine(to, "package-imports");
        var elsewhere = Path.Combine(root, "elsewhere", "Loose Files");
        Require((string?)System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(newImports, "Some Package", "blender-exports.json")))!["models"]![0]!["sources"]![0]
                == to + "/package-imports/Some Package/mesh.dae",
            "cache move: Blender's list of what it saved names its sources in the new cache");
        var saved = new InstantEdit.Studio.StudioSettings
        {
            ModAuthor = "Someone",
            LastSimsOutputDir = oldImports,
            StashOpenedFolders = [elsewhere, Path.Combine(oldImports, "Some Package")],
            StashMergedFolders = [[Path.Combine(oldImports, "Some Package"), elsewhere]],
        };
        saved.ModelsByItem[7] = [new InstantEdit.Studio.Models.RaceModelEntry { SourcePath = Path.Combine(oldImports, "Some Package", "mesh.dae") }];
        saved.MaterialsByItem[7] = [new InstantEdit.Studio.Models.MaterialSetup { Name = "Skin" }, new InstantEdit.Studio.Models.MaterialSetup()];
        saved.ModelMaterialSlotsByItem[7] = [new InstantEdit.Studio.Models.ModelMaterialSlot()];
        saved.MetaByItem[7] = new InstantEdit.Studio.Models.ItemMeta();
        saved.AnimationsByItem[7] = new InstantEdit.Studio.Models.AnimationSetup();
        saved.PackGroups.Add(new InstantEdit.Studio.Models.PackGroup());
        saved.ModpackItems.Add(7);
        saved.ModId = Guid.NewGuid();
        string Moved(string path) => CacheMove.RebasePath(path, oldImports, newImports);
        var studio = saved.WithPathsMoved(Moved);
        // Everything else comes through as it was: the settings as saved, with only the moved paths different.
        var asDalamudSaves = Newtonsoft.Json.JsonSerializer.Create(new Newtonsoft.Json.JsonSerializerSettings
        {
            TypeNameHandling = Newtonsoft.Json.TypeNameHandling.Objects, TypeNameAssemblyFormatHandling = Newtonsoft.Json.TypeNameAssemblyFormatHandling.Simple,
        });
        var expected = Newtonsoft.Json.Linq.JObject.FromObject(saved, asDalamudSaves);
        foreach (var value in expected.Descendants().OfType<Newtonsoft.Json.Linq.JValue>().Where(v => v.Type == Newtonsoft.Json.Linq.JTokenType.String).ToList())
            value.Value = Moved((string)value!);
        Require(studio is not null && Newtonsoft.Json.Linq.JToken.DeepEquals(expected, Newtonsoft.Json.Linq.JObject.FromObject(studio, asDalamudSaves)),
            "cache move: the settings read back hold everything they held, set-ups and groups too");
        Require(studio is not null && studio.LastSimsOutputDir == newImports && studio.ModAuthor == "Someone"
                && studio.StashOpenedFolders.SequenceEqual([elsewhere, Path.Combine(newImports, "Some Package")])
                && studio.StashMergedFolders is [var mergedGroup] && mergedGroup.SequenceEqual([Path.Combine(newImports, "Some Package"), elsewhere])
                && studio.ModelsByItem[7] is [var movedModel] && movedModel.SourcePath == Path.Combine(newImports, "Some Package", "mesh.dae")
                && studio.WithPathsMoved(Moved) is null,
            "cache move: saved import folders and a draft's files in the old cache point into the new one, others stay, and a second pass changes nothing");
        Require(CacheMove.RebasePath(Path.Combine(from, "painter"), oldImports, newImports) == Path.Combine(from, "painter")
                && InstantEdit.Studio.Services.Stash.PackageImportPaths.SavedOutput(newImports + "\\", to) == string.Empty
                && InstantEdit.Studio.Services.Stash.PackageImportPaths.SavedOutput(elsewhere, to) == elsewhere,
            "cache move: only package-imports is rebased, and the default output folder is saved as none so it follows the cache");
        Require(File.Exists(Path.Combine(config, "AnimationEdits", "timeline-autosave.json"))
                && File.Exists(Path.Combine(to, "AnimationEdits", job, "journal.json"))
                && !Directory.Exists(Path.Combine(config, "AnimationEdits", job)),
            "cache move: animation records move, Timeline autosaves stay");
        Require(File.Exists(Path.Combine(to, "ModBackups.json")) && !File.Exists(Path.Combine(config, "ModBackups.json"))
                && File.Exists(Path.Combine(to, "CompressedTextures.json")),
            "cache move: backup journals move into the new cache");
        var catalog = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(config, "TextureSessions.json")))![0]!;
        var compressed = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(to, "CompressedTextures.json")))!;
        Require((string?)catalog["CacheRoot"] == to
                && (string?)catalog["LastBackup"] == to + "\\backups\\x.bak"
                && (string?)catalog["Versions"]![0]!["Backup"] == to + "\\backups\\y.bak"
                && (string?)catalog["ModRoot"] == sibling
                && (string?)catalog["ProjectPath"] == to + "/painter/x.spp"
                && (string?)catalog["Upper"] == to + "\\backups\\z.bak"
                && (int?)catalog["Width"] == 512 && (bool?)catalog["Paused"] == true
                && catalog.AsObject().ContainsKey("Gone") && catalog["Gone"] is null
                && (string?)compressed["Compressed"]![0]!["Backup"] == Path.Combine(to, "texture-backups", new string('B', 64) + ".tex"),
            "cache move: saved paths point into the new cache, a sibling folder's are left alone");
        var conflict = Path.Combine("texture-edits", session, "x.tga");
        Require(result.Kept.Count == 1 && result.Kept[0].StartsWith(conflict + ": ", StringComparison.Ordinal)
                && File.ReadAllText(Path.Combine(from, conflict)) == "old working image"
                && File.ReadAllText(Path.Combine(to, conflict)) == "new working image"
                && !File.Exists(Path.Combine(from, "texture-edits", session, "same.tga")) && File.Exists(Path.Combine(to, "texture-edits", session, "same.tga")),
            "cache move: a different file at the target is kept in both places, the same file is not copied twice");
        Require(result.Moved == 8, $"cache move: every moved file and every copy already there is counted ({result.Moved})");

        string Snapshot() => string.Join("\n", Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => $"{path}|{File.GetLastWriteTimeUtc(path).Ticks}|{File.ReadAllText(path)}"));
        var before = Snapshot();
        var again = CacheMove.Run(from, to, config, pathFiles);
        Require(again.Moved == 0 && again.Kept.Count == 1 && Snapshot() == before, "cache move: a second run changes nothing");

        // A file another program holds open is kept where it is; the rest still moves. Links stay and are listed.
        var lockedFrom = TextureFiles.EnsureCacheRoot(Path.Combine(root, "locked-old"));
        var lockedTo = TextureFiles.EnsureCacheRoot(Path.Combine(root, "locked-new"));
        var held = Path.Combine(lockedFrom, "painter", job, "held.png");
        Put(held, "held");
        Put(Path.Combine(lockedFrom, "painter", job, "free.png"), "free");
        var outside = Path.Combine(root, "outside");
        Put(Path.Combine(outside, "keep.txt"), "keep");
        var linked = Path.Combine(lockedFrom, "painter", job, "linked");
        var topLinked = Path.Combine(lockedFrom, "face-libraries");
        var canLink = Junction(linked, outside) && Junction(topLinked, outside);
        CacheMoveResult locked;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
            locked = CacheMove.Run(lockedFrom, lockedTo, Path.Combine(root, "locked-config"), []);
        var heldName = Path.Combine("painter", job, "held.png");
        var heldLine = locked.Kept.FirstOrDefault(line => line.StartsWith(heldName + ": ", StringComparison.Ordinal));
        Require(locked.Moved == 1 && locked.Kept.Count == (canLink ? 3 : 1) && heldLine is { } line && line.Length > heldName.Length + 2 && File.Exists(held)
                && File.Exists(Path.Combine(lockedTo, "painter", job, "free.png")) && !File.Exists(Path.Combine(lockedTo, heldName)),
            "cache move: a file held open is kept with its error, the rest moves");
        if (canLink)
        {
            Require(File.ReadAllText(Path.Combine(outside, "keep.txt")) == "keep" && (File.GetAttributes(linked) & FileAttributes.ReparsePoint) != 0
                    && !Directory.Exists(Path.Combine(lockedTo, "painter", job, "linked")) && !Directory.Exists(Path.Combine(lockedTo, "face-libraries"))
                    && locked.Kept.Any(line => line.StartsWith(Path.Combine("painter", job, "linked") + ": ", StringComparison.Ordinal))
                    && locked.Kept.Any(line => line.StartsWith("face-libraries: ", StringComparison.Ordinal)),
                "cache move: links inside the cache and at its top are left alone, not followed, and listed");

            // The new folder reached through a junction to the old one is the same folder: nothing is deleted.
            var aliasBase = Path.Combine(root, "alias");
            var real = TextureFiles.EnsureCacheRoot(aliasBase);
            var only = Path.Combine(real, "backups", target, "only.mdl.20261104T000000.000000Z.bak");
            Put(only, "only copy");
            var aliasLink = Path.Combine(root, "alias-link");
            if (Junction(aliasLink, aliasBase))
            {
                var alias = CacheMove.Run(real, Path.Combine(aliasLink, TextureFiles.CacheFolder), Path.Combine(root, "alias-config"), []);
                var onlyName = Path.Combine("backups", target, Path.GetFileName(only));
                Require(File.Exists(only) && File.ReadAllText(only) == "only copy" && alias.Moved == 0
                        && alias.Kept.Count == 1 && alias.Kept[0].StartsWith(onlyName + ": ", StringComparison.Ordinal),
                    $"cache move: a new folder that is the old one under another name loses nothing and says so ({alias.Moved} moved)");
            }
            // The suite's recursive cleanup can't remove a junction mklink made: the links go first, their targets stay.
            foreach (var link in new[] { linked, topLinked, aliasLink })
                if (Directory.Exists(link))
                    Directory.Delete(link);
        }
        else
            Console.WriteLine("[SKIP] cache move: junctions can't be made here");

        CheckCacheMoveUnits(root, target);
        CheckCacheMoveCopies(root);
        CheckHistoryMove(root);
        CheckProjectMove(root);
    }

    /// <summary> A saved texture's layers move with their project files or not at all: a clean-up would take files no project names for unused. </summary>
    private static void CheckProjectMove(string root)
    {
        var from = TextureFiles.EnsureCacheRoot(Path.Combine(root, "projects-old"));
        var to = TextureFiles.EnsureCacheRoot(Path.Combine(root, "projects-new"));
        var config = Path.Combine(root, "projects-config");
        void Put(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
        var (heldFolder, freeFolder) = (Path.Combine("texture-projects", new string('A', 32)), Path.Combine("texture-projects", new string('B', 32)));
        string[] names = [new string('1', 64) + ".json", new string('2', 64) + ".json", new string('3', 64) + ".tex", new string('4', 64) + ".tiles"];
        foreach (var folder in new[] { heldFolder, freeFolder })
            foreach (var name in names.Append("state.json"))
                Put(Path.Combine(from, folder, name), folder + name);
        // The clean-up of the new cache already looked at this texture.
        Put(Path.Combine(to, freeFolder, "state.json"), "newer");

        CacheMoveResult result;
        using (new FileStream(Path.Combine(from, heldFolder, names[1]), FileMode.Open, FileAccess.Read, FileShare.None))
            result = CacheMove.Run(from, to, config, []);
        Require(names.All(name => File.Exists(Path.Combine(from, heldFolder, name)) && !File.Exists(Path.Combine(to, heldFolder, name)))
                && result.KeptFromOldCache > 0 && names.All(name => result.Kept.Any(line => line.StartsWith(Path.Combine(heldFolder, name) + ": ", StringComparison.Ordinal))),
            "cache move: a texture's layers whose project file is held open stay together for a later start, and are listed");
        Require(names.All(name => File.ReadAllText(Path.Combine(to, freeFolder, name)) == freeFolder + name) && !Directory.Exists(Path.Combine(from, freeFolder))
                && File.ReadAllText(Path.Combine(to, freeFolder, "state.json")) == "newer",
            "cache move: another texture's layers move, without what the old cache's clean-up noted");

        result = CacheMove.Run(from, to, config, []);
        Require(result.Kept.Count == 0 && names.All(name => File.ReadAllText(Path.Combine(to, heldFolder, name)) == heldFolder + name)
                && !File.Exists(Path.Combine(to, heldFolder, "state.json")) && !Directory.Exists(Path.Combine(from, "texture-projects")),
            "cache move: the later start moves them");
    }

    /// <summary> The save history log and its kept copies move like the backup lists; a second log at the target isn't merged. </summary>
    private static void CheckHistoryMove(string root)
    {
        var from = TextureFiles.EnsureCacheRoot(Path.Combine(root, "history-old"));
        var to = TextureFiles.EnsureCacheRoot(Path.Combine(root, "history-new"));
        var config = Path.Combine(root, "history-config");
        var id = Guid.NewGuid().ToString("N");
        void Put(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
        Put(Path.Combine(config, "History.json"), "{\"Version\":1,\"Entries\":[]}");
        Put(Path.Combine(config, "history-kept", id, "a.mtrl"), "kept");
        var moved = CacheMove.Run(from, to, config, CacheStartup.PathFiles(config, to));
        Require(moved.Kept.Count == 0 && moved.Moved == 2 && File.ReadAllText(Path.Combine(to, "History.json")) == "{\"Version\":1,\"Entries\":[]}"
                && File.ReadAllText(Path.Combine(to, "history-kept", id, "a.mtrl")) == "kept"
                && !File.Exists(Path.Combine(config, "History.json")) && !Directory.Exists(Path.Combine(config, "history-kept")),
            $"cache move: the config folder's save history and its kept copies move into the new cache ({moved.Moved} moved)");

        Put(Path.Combine(config, "History.json"), "{\"Version\":1,\"Entries\":[{}]}");
        var second = CacheMove.Run(from, to, config, []);
        Require(second.Moved == 0 && second.Kept is [var secondList] && secondList.StartsWith("History.json: ", StringComparison.Ordinal)
                && File.ReadAllText(Path.Combine(config, "History.json")) == "{\"Version\":1,\"Entries\":[{}]}"
                && File.ReadAllText(Path.Combine(to, "History.json")) == "{\"Version\":1,\"Entries\":[]}",
            "cache move: a second save history at the target is kept and reported, not merged");

        // A history entry's backup path under the old cache points into the new one after a move.
        File.Delete(Path.Combine(config, "History.json"));
        File.Delete(Path.Combine(to, "History.json"));
        var backup = Path.Combine(from, "texture-backups", new string('C', 64) + ".tex");
        Put(backup, "original");
        Put(Path.Combine(from, "History.json"),
            $"{{\"Version\":1,\"Entries\":[{{\"Files\":[{{\"BackupPath\":{System.Text.Json.JsonSerializer.Serialize(backup)}}}]}}]}}");
        var rebased = CacheStartup.Sweep(to, true, [Path.GetDirectoryName(from)!], config, Directory.Exists,
            (old, target, pathFiles) => CacheMove.Run(old, target, config, pathFiles));
        var entry = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(to, "History.json")))!["Entries"]![0]!;
        Require((string?)entry["Files"]![0]!["BackupPath"] == Path.Combine(to, "texture-backups", new string('C', 64) + ".tex")
                && File.Exists(Path.Combine(to, "texture-backups", new string('C', 64) + ".tex")),
            $"cache move: a save history entry's backup path points into the new cache ({rebased.Report})");
    }

    /// <summary> A backup and its side files, and an animation record's folder, move together or stay together. </summary>
    private static void CheckCacheMoveUnits(string root, string target)
    {
        var from = TextureFiles.EnsureCacheRoot(Path.Combine(root, "units-old"));
        var to = TextureFiles.EnsureCacheRoot(Path.Combine(root, "units-new"));
        var config = Path.Combine(root, "units-config");
        void Put(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
        string Bak(string stem) => stem + ".mdl.20261105T000000.000000Z.bak";

        // An old backup whose EST state clashes at the target: the .bak stays with it.
        var clash = Path.Combine(from, "backups", target, Bak("d"));
        Put(clash, "d");
        Put(clash + ".est.json", "est old");
        Put(Path.Combine(to, "backups", target, Bak("d") + ".est.json"), "est new");
        // A config backup with its race state: both move.
        var together = Path.Combine(config, "Backups", target, Bak("e"));
        Put(together, "e");
        Put(together + ".race.json", "race");
        // A config backup held open: its hair skeleton state doesn't go without it.
        var stuck = Path.Combine(config, "Backups", target, Bak("f"));
        Put(stuck, "f");
        Put(stuck + ".hairskel.json", "hairskel");
        // The same record in the config folder and in the old cache: the config one is live.
        var record = Guid.NewGuid().ToString("N");
        Put(Path.Combine(config, "AnimationEdits", record, "journal.json"), "live");
        Put(Path.Combine(from, "AnimationEdits", record, "journal.json"), "stale");
        Put(Path.Combine(from, "AnimationEdits", "timeline-autosave.json"), "old autosave");
        // A record whose journal clashes at the target stays whole.
        var whole = Guid.NewGuid().ToString("N");
        Put(Path.Combine(config, "AnimationEdits", whole, "journal.json"), "mine");
        Put(Path.Combine(config, "AnimationEdits", whole, "staged.pap"), "pap");
        Put(Path.Combine(to, "AnimationEdits", whole, "journal.json"), "other");
        // A run cut off after a side file's copy landed: the next one finishes the unit.
        var resumed = Path.Combine(config, "Backups", target, Bak("g"));
        Put(resumed, "g");
        Put(resumed + ".est.json", "est g");
        Put(Path.Combine(to, "backups", target, Bak("g") + ".est.json"), "est g");
        // Record folders that are links lead elsewhere: they stay, and so do the files they lead to.
        var elsewhere = Path.Combine(root, "units-elsewhere");
        Put(Path.Combine(elsewhere, "journal.json"), "elsewhere");
        var configLink = Path.Combine(config, "AnimationEdits", Guid.NewGuid().ToString("N"));
        var oldLink = Path.Combine(from, "AnimationEdits", Guid.NewGuid().ToString("N"));
        var linked = Junction(configLink, elsewhere) && Junction(oldLink, elsewhere);

        CacheMoveResult result;
        using (new FileStream(stuck, FileMode.Open, FileAccess.Read, FileShare.None))
            result = CacheMove.Run(from, to, config, []);
        var toHistory = Path.Combine(to, "backups", target);
        bool Has(string relative) => result.Kept.Any(line => line.StartsWith(relative + ": ", StringComparison.Ordinal));
        Require(File.Exists(clash) && File.ReadAllText(clash + ".est.json") == "est old" && !File.Exists(Path.Combine(toHistory, Bak("d")))
                && File.ReadAllText(Path.Combine(toHistory, Bak("d") + ".est.json")) == "est new"
                && Has(Path.Combine("backups", target, Bak("d") + ".est.json")) && Has(Path.Combine("backups", target, Bak("d"))),
            "cache move: a backup whose side file clashes stays with it, and both are listed");
        Require(File.ReadAllText(Path.Combine(toHistory, Bak("e"))) == "e" && File.ReadAllText(Path.Combine(toHistory, Bak("e") + ".race.json")) == "race"
                && !File.Exists(together) && !File.Exists(together + ".race.json"),
            "cache move: a backup and its side file move together");
        Require(File.Exists(stuck) && File.ReadAllText(stuck + ".hairskel.json") == "hairskel"
                && !File.Exists(Path.Combine(toHistory, Bak("f"))) && !File.Exists(Path.Combine(toHistory, Bak("f") + ".hairskel.json"))
                && Has(Path.Combine("Backups", target, Bak("f"))) && Has(Path.Combine("Backups", target, Bak("f") + ".hairskel.json")),
            "cache move: a side file copied before its held backup is dropped again, its original never left, and both are listed");
        Require(File.ReadAllText(Path.Combine(toHistory, Bak("g"))) == "g" && File.ReadAllText(Path.Combine(toHistory, Bak("g") + ".est.json")) == "est g"
                && !File.Exists(resumed) && !File.Exists(resumed + ".est.json"),
            "cache move: a unit whose side file already landed is finished");
        if (linked)
        {
            Require(File.ReadAllText(Path.Combine(elsewhere, "journal.json")) == "elsewhere"
                    && (File.GetAttributes(configLink) & FileAttributes.ReparsePoint) != 0 && (File.GetAttributes(oldLink) & FileAttributes.ReparsePoint) != 0
                    && !Directory.Exists(Path.Combine(to, "AnimationEdits", Path.GetFileName(configLink)))
                    && !Directory.Exists(Path.Combine(to, "AnimationEdits", Path.GetFileName(oldLink)))
                    && Has(Path.Combine("AnimationEdits", Path.GetFileName(configLink))) && Has(Path.Combine("AnimationEdits", Path.GetFileName(oldLink))),
                "cache move: record folders that are links stay, are listed, and their targets keep their files");
            Directory.Delete(configLink);
            Directory.Delete(oldLink);
        }
        else
            Console.WriteLine("[SKIP] cache move: junctions can't be made here");
        Require(File.ReadAllText(Path.Combine(to, "AnimationEdits", record, "journal.json")) == "live"
                && File.ReadAllText(Path.Combine(from, "AnimationEdits", record, "journal.json")) == "stale"
                && Has(Path.Combine("AnimationEdits", record))
                && File.Exists(Path.Combine(from, "AnimationEdits", "timeline-autosave.json"))
                && !File.Exists(Path.Combine(to, "AnimationEdits", "timeline-autosave.json")),
            "cache move: the config folder's record wins over an old cache's copy, and old autosaves don't move");
        Require(File.ReadAllText(Path.Combine(config, "AnimationEdits", whole, "staged.pap")) == "pap"
                && File.ReadAllText(Path.Combine(config, "AnimationEdits", whole, "journal.json")) == "mine"
                && !File.Exists(Path.Combine(to, "AnimationEdits", whole, "staged.pap"))
                && File.ReadAllText(Path.Combine(to, "AnimationEdits", whole, "journal.json")) == "other"
                && Has(Path.Combine("AnimationEdits", whole, "journal.json")) && Has(Path.Combine("AnimationEdits", whole, "staged.pap")),
            "cache move: a record whose journal clashes stays whole");
        Require(result.Moved == 5 && result.Kept.Count == (linked ? 9 : 7), $"cache move: units are counted and listed ({result.Moved} moved, {result.Kept.Count} kept)");
    }

    /// <summary> Across volumes a file is copied under a temporary name, checked, then renamed; leftovers of a cut-off copy go. </summary>
    private static void CheckCacheMoveCopies(string root)
    {
        var from = TextureFiles.EnsureCacheRoot(Path.Combine(root, "copy-old"));
        var to = TextureFiles.EnsureCacheRoot(Path.Combine(root, "copy-new"));
        var job = Guid.NewGuid().ToString("N");
        void Put(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
        var copied = Path.Combine(from, "painter", job, "a.png");
        Put(copied, "a");
        var stamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(copied, stamp);
        var stuck = Path.Combine(from, "painter", job, "b.png");
        Put(stuck, "b");
        var leftover = Path.Combine(to, "painter", job, $".cache-move.{Guid.NewGuid():N}.tmp");
        Put(leftover, "cut off");
        var topLeftover = Path.Combine(to, $".cache-move.{Guid.NewGuid():N}.tmp");
        Put(topLeftover, "cut off");

        CacheMoveResult result;
        // Readable but not deletable: the copy is made, the original stays.
        using (new FileStream(stuck, FileMode.Open, FileAccess.Read, FileShare.Read))
            result = CacheMove.Run(from, to, Path.Combine(root, "copy-config"), [], alwaysCopy: true);
        var target = Path.Combine(to, "painter", job, "a.png");
        var stuckName = Path.Combine("painter", job, "b.png");
        Require(File.ReadAllText(target) == "a" && File.GetLastWriteTimeUtc(target) == stamp && !File.Exists(copied),
            "cache move: a copied file is checked, renamed and keeps its time, and the original goes");
        Require(File.ReadAllText(Path.Combine(to, "painter", job, "b.png")) == "b" && File.Exists(stuck) && result.Moved == 1
                && result.Kept.Count == 1 && result.Kept[0].StartsWith(stuckName + ": ", StringComparison.Ordinal),
            "cache move: a copy whose original can't be deleted is listed, not counted");
        Require(!File.Exists(leftover) && !File.Exists(topLeftover)
                && !Directory.EnumerateFiles(to, ".cache-move.*", SearchOption.AllDirectories).Any(),
            "cache move: copies a cut-off move left behind are removed, and none are left");
        var again = CacheMove.Run(from, to, Path.Combine(root, "copy-config"), [], alwaysCopy: true);
        Require(again.Moved == 1 && again.Kept.Count == 0 && !File.Exists(stuck),
            "cache move: the next run drops the original whose copy is already there");
    }

    internal static bool Junction(string link, string target)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            process.WaitForExit();
            return Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
