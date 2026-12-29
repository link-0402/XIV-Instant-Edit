using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>
/// The temporary mod a preview registered. It is saved before Penumbra is called, so a crash or a
/// failed unload can still remove the mod and the files it points at on the next load.
/// </summary>
internal sealed record AnimationPreviewRecord
{
    public required string Tag { get; init; }
    public required Guid CollectionId { get; init; }
    public required int Priority { get; init; }
    /// <summary> The session folder: &lt;cache&gt;/animation-preview/&lt;session&gt;. </summary>
    public required string SessionFolder { get; init; }
    public required DateTime CreatedUtc { get; init; }
}

/// <summary> A registered preview revision: its folder and the file each game path resolves to. </summary>
internal sealed record AnimationPreviewRevision(
    int Revision,
    string Folder,
    ImmutableDictionary<string, string> Files,
    Guid CollectionId,
    string CollectionName,
    bool CollectionShared);

/// <summary>
/// Where preview files go and which leftovers may be deleted. Every revision gets its own folder,
/// because the game and Penumbra never re-read a file path they already loaded.
/// </summary>
internal static class AnimationPreviewRules
{
    /// <summary> The top-level cache folder. Keep in the cache's owned-entry lists (TextureFiles, cache.py). </summary>
    public const string CacheFolder = "animation-preview";
    public const int MaxFiles = 64;
    /// <summary>
    /// A prop from another mod brings its private body's model, materials and textures, each material in every material
    /// folder (256 per material, see PropCopies.Flatten): counted apart from <see cref="MaxFiles"/>.
    /// </summary>
    public const int MaxPropFiles = 2048;
    public const int MaxFileBytes = 256 * 1024 * 1024;
    public const long MaxTotalBytes = 512L * 1024 * 1024;
    public const int MaxRevision = 999_999;
    /// <summary> Session folders the record doesn't name are deleted once this old (the cache's stale age). </summary>
    public static readonly TimeSpan StaleSessionAge = TimeSpan.FromHours(24);
    // Penumbra refuses redirect targets of 2048 characters or more.
    private const int MaxFullPath = 2047;
    private static readonly string[] Extensions = [".pap", ".tmb", ".scd", ".avfx", ".atex"];
    // Only under a prop's private body (AnimationCommitService.PrivatePropBody), as the save allows them.
    private static readonly string[] PropExtensions = [".mdl", ".mtrl", ".tex"];
    private static readonly Regex SessionName = new("^[0-9a-f]{16}$", RegexOptions.CultureInvariant);
    private static readonly Regex RevisionPattern = new("^[1-9][0-9]{0,5}$", RegexOptions.CultureInvariant);

    /// <summary> A lowercase game path with forward slashes, or an <see cref="InvalidDataException"/>. </summary>
    public static string GamePath(string? gamePath)
    {
        var normalized = (gamePath ?? string.Empty).Replace('\\', '/').Trim().TrimStart('/').ToLowerInvariant();
        if (!IsSafeGamePath(normalized))
            throw new InvalidDataException($"Unsupported preview file path: {gamePath}.");
        return normalized;
    }

    /// <summary>
    /// Plain ASCII game paths of the file kinds an animation edit can replace, nothing that leaves the
    /// folder: models, materials and textures only as a prop's private copy. Spaces are allowed inside a name (mods add
    /// paths such as "emote/pose 1.pap"), but not at either end of one, nor a trailing dot, which Windows would drop from
    /// the file name.
    /// </summary>
    public static bool IsSafeGamePath(string gamePath)
        => gamePath.Length is > 0 and < 512 && !Path.IsPathRooted(gamePath) &&
           gamePath.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-' or '.' or ' ') &&
           gamePath.Split('/').All(segment => segment is not ("" or "." or "..") && segment[0] != ' ' && segment[^1] is not (' ' or '.')) &&
           (Extensions.Any(extension => gamePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) || IsPropFile(gamePath) ||
            GearPropSlots.OfFile(gamePath) != null);

    /// <summary>
    /// A model, material or texture of a prop's private copy (a weapon body in b9000..b9999), or of a bending prop's game prop
    /// slot body (<see cref="GearPropSlots.OfFile"/>).
    /// </summary>
    public static bool IsPropFile(string gamePath)
        => PropExtensions.Any(extension => gamePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) &&
           (AnimationCommitService.PrivatePropBody.IsMatch(gamePath) || GearPropSlots.OfFile(gamePath) != null);

    public static string NewSessionName() => Guid.NewGuid().ToString("N")[..16];

    public static bool IsSessionName(string name) => SessionName.IsMatch(name);

    public static string RevisionName(int revision)
        => revision is >= 1 and <= MaxRevision
            ? revision.ToString(CultureInfo.InvariantCulture)
            : throw new InvalidOperationException("The preview revision is out of range.");

    public static bool TryParseRevision(string name, out int revision)
    {
        revision = 0;
        return RevisionPattern.IsMatch(name) && int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out revision);
    }

    public static string PreviewRoot(string cacheRoot) => Path.Combine(Path.GetFullPath(cacheRoot), CacheFolder);

    public static string SessionFolder(string previewRoot, string session)
        => IsSessionName(session)
            ? Path.Combine(previewRoot, session)
            : throw new InvalidDataException("The preview session name is invalid.");

    public static string RevisionFolder(string sessionFolder, int revision) => Path.Combine(sessionFolder, RevisionName(revision));

    /// <summary> True for a session folder this feature made: a session name directly inside an animation-preview folder. </summary>
    public static bool IsSessionFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return false;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return IsSessionName(Path.GetFileName(full)) &&
               string.Equals(Path.GetFileName(Path.GetDirectoryName(full)), CacheFolder, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary> True for a file inside a preview session folder, such as one a preview redirects a game path to. </summary>
    public static bool IsPreviewFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return false;
        for (var folder = Path.GetDirectoryName(Path.GetFullPath(path)); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
            if (IsSessionFolder(folder))
                return true;
        return false;
    }

    /// <summary>
    /// The file each game path is written to inside <paramref name="revisionFolder"/>. Game paths
    /// are normalized; duplicates, unsafe paths and paths too long for Penumbra are refused.
    /// </summary>
    public static ImmutableDictionary<string, string> PlanFiles(string revisionFolder, IEnumerable<string> gamePaths)
    {
        var root = Path.GetFullPath(revisionFolder);
        var files = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var raw in gamePaths)
        {
            var gamePath = GamePath(raw);
            var file = Path.GetFullPath(Path.Combine(root, gamePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!PathRules.IsPathWithin(file, root) || PathRules.SamePhysicalPath(file, root))
                throw new InvalidDataException($"Preview file {raw} is outside the preview folder.");
            if (file.Length > MaxFullPath)
                throw new InvalidDataException("The preview folder path is too long. Choose a shorter cache folder in Settings.");
            if (!files.TryAdd(gamePath, file))
                throw new InvalidDataException($"Duplicate preview file: {gamePath}.");
        }
        var props = files.Keys.Count(IsPropFile);
        if (files.Count - props is 0 or > MaxFiles)
            throw new InvalidDataException($"A preview needs 1 to {MaxFiles} files.");
        if (props > MaxPropFiles)
            throw new InvalidDataException($"Preview props exceed the limit of {MaxPropFiles} files.");
        return files.ToImmutable();
    }

    /// <summary> True when one folder is inside the other, such as a cache folder inside Penumbra's mod folder. </summary>
    public static bool Overlaps(string first, string second)
        => PathRules.IsPathWithin(first, second) || PathRules.IsPathWithin(second, first);

    /// <summary> Revision folders of a session other than <paramref name="current"/>; other names are left alone. </summary>
    public static ImmutableArray<string> OlderRevisions(IEnumerable<string> names, int current)
        => names.Where(name => TryParseRevision(name, out var revision) && revision != current)
            .OrderBy(name => name, StringComparer.Ordinal).ToImmutableArray();

    /// <summary>
    /// Session folders other than <paramref name="keep"/> last changed before <paramref name="cutoffUtc"/>;
    /// other names are left alone. The age keeps a second game client's live preview in a shared cache.
    /// </summary>
    public static ImmutableArray<string> StaleSessions(IEnumerable<(string Name, DateTime LastWriteUtc)> sessions, string? keep, DateTime cutoffUtc)
        => sessions.Where(session => IsSessionName(session.Name) && session.LastWriteUtc < cutoffUtc &&
                                     !string.Equals(session.Name, keep, StringComparison.OrdinalIgnoreCase))
            .Select(session => session.Name).OrderBy(name => name, StringComparer.Ordinal).ToImmutableArray();

    /// <summary> A seek time inside the animation: NaN and negatives become 0, later times the duration. </summary>
    public static float ClampTime(float seconds, float duration)
    {
        if (!float.IsFinite(duration) || duration <= 0)
            return 0;
        return float.IsNaN(seconds) ? 0 : Math.Clamp(seconds, 0, duration);
    }

    /// <summary> A playback speed: NaN becomes 1, otherwise 0 (paused) to 4. </summary>
    public static float ClampSpeed(float speed) => float.IsNaN(speed) ? 1 : Math.Clamp(speed, 0, 4);

    /// <summary> How far from the actor, in metres, a clip's sound plays: on a bone, about 1 m up (measured 2026-11-19). </summary>
    public const float SoundReach = 3;

    /// <summary> How much longer a sound may have played than the clip, in seconds: the game starts a sound a few frames after its key. </summary>
    public const float SoundStartSlack = .25f;

    /// <summary>
    /// Whether a playing game sound is one the clip started, which a pause holds: positional, near the actor, begun since the
    /// play (wall-clock seconds), and not one of the zone's sounds (housing, environment and the Orchestrion bypass the volume rules).
    /// </summary>
    public static bool ClipSound(bool positional, bool bypassesVolume, float distance, float elapsed, double sincePlay)
        => positional && !bypassesVolume && distance <= SoundReach && elapsed <= sincePlay + SoundStartSlack;

    /// <summary>
    /// How long after a pause, in seconds, a sound the clip starts is still held. The game starts a sound a few frames after its
    /// key, and a clip played again and paused at once (a redraw, a look reload) starts its sounds after the pause: 67 ms after
    /// in game 2026-11-19, which played on while the clip stood still.
    /// </summary>
    public const float LateSoundWait = 1;

    /// <summary> Whether a clip paused <paramref name="sincePause"/> seconds ago still holds the sounds it starts now. </summary>
    public static bool HoldsLateSounds(bool paused, double sincePause) => paused && sincePause is >= 0 and <= LateSoundWait;

    /// <summary>
    /// How long, in seconds, a seek written before the game started the clip's control waits for it to run. A play binds the
    /// control a frame before the game starts it at 0 (speed 0 and weight 0 that frame, in game 2026-11-26), which undoes a
    /// seek written then.
    /// </summary>
    public const float StartSeekWait = 1;

    /// <summary>
    /// Whether a playing clip's controls, by speed in Havok's order (oldest first), are bound but not started by the game yet:
    /// the newest round still at speed 0. Not while paused (the pause holds them at 0) or without controls.
    /// </summary>
    public static bool Unstarted(bool paused, ReadOnlySpan<float> speeds) => !paused && !speeds.IsEmpty && speeds[^1] == 0;

    /// <summary>
    /// Whether a play's own control, at clip time <paramref name="time"/> once it runs, took the clip's time from before a redraw
    /// instead of starting at 0 <paramref name="played"/> seconds ago: for about 0.1 s after the character comes back the game hands
    /// that time to every control it makes for the clip (in game 2026-12-23).
    /// </summary>
    public static bool CarriedOver(float time, float played) => float.IsFinite(time) && time > played + .1f;

    /// <summary>
    /// Which of a clip's live controls, by weight in Havok's order (oldest first), a time read takes: the one with the most
    /// weight, a tie the first; with <paramref name="newest"/> the last, the round the latest play started (the round it
    /// blends in from keeps the most weight for about 0.17 s). -1 without controls.
    /// </summary>
    public static int PickControl(ReadOnlySpan<float> weights, bool newest)
    {
        if (newest || weights.IsEmpty)
            return weights.Length - 1;
        var best = 0;
        for (var i = 1; i < weights.Length; i++)
            if (weights[i] > weights[best])
                best = i;
        return best;
    }

    /// <summary>
    /// The ActionTimelineSequencer slot a timeline went to when it played, from the sequencer's timeline ids: 0 the base,
    /// 1 the upper body, 3 additive; -1 when no slot holds it. The game picks the slot from the clip, not the sheet's Slot
    /// column: emote/u_act_emot13 says 0 and goes to 1, emote/j_clap says 2 and goes to 0 (seen in game 2026-11-11).
    /// </summary>
    public static int SlotOf(ReadOnlySpan<ushort> slots, ushort timeline) => timeline == 0 ? -1 : slots.IndexOf(timeline);

    /// <summary>
    /// Why a body timeline can't play now: while the body skeleton can't be read (a redraw builds it again, and the game binds the
    /// clip as soon as it is back, unchecked), or when a file it loads moves bones past it (the game crashes sampling them).
    /// </summary>
    public static string? BodyPlayProblem(bool skeletonRead, bool tooBig) =>
        !skeletonRead ? AnimationEditService.NotDrawn : tooBig ? AnimationEditService.SkeletonTooSmall : null;

    /// <summary>
    /// What a playback does on a frame of its actor's redraw. A redraw keeps AnimLock and the held base timeline on the actor,
    /// and the game plays that timeline on the new body by itself about 7 frames after the body goes (seen in game 2026-11-19):
    /// on a smaller skeleton, unchecked, a clip past it crashes the game. So the hold comes off as the body goes, and the clip
    /// plays again through the checked play once the body is back.
    /// </summary>
    public static RedrawStep Redraw(bool bodyPlayed, bool released, bool bodyDrawn) =>
        released ? bodyDrawn ? RedrawStep.Resume : RedrawStep.Wait
        : bodyPlayed && !bodyDrawn ? RedrawStep.Release : RedrawStep.None;

    /// <summary>
    /// Updates a stop waits before it plays the actor's own base again (<see cref="OwedBase"/>). A stop is often followed by a play one or
    /// two updates later (Live turned on over the playing clip, a click in the animation list).
    /// </summary>
    public const int BaseWait = 5;

    /// <summary>
    /// What a stop's owed base play does this update. Played inside the stop, the base's control can come a frame after the control of the
    /// next clip's play: the game then blends to the base, and the clip is off the character for about 0.6 s, or for good while GPose's motion
    /// is paused (measured 2026-12-26). So the base waits <paramref name="waited"/> updates, which a new body play ends. It is dropped once
    /// the actor is gone or something else gave it another base (<paramref name="ours"/>), and plays at once when a redraw takes the body.
    /// </summary>
    public static OwedBaseStep OwedBase(int waited, bool ours, bool bodyDrawn) =>
        !ours ? OwedBaseStep.Drop : waited >= BaseWait || !bodyDrawn ? OwedBaseStep.Play : OwedBaseStep.Wait;

    /// <summary>
    /// The EmoteMode an ActionTimeline key sits or lies in: 1 on the ground, 2 in a chair, 3 in bed, else 0. These are
    /// the ground, chair and bed poses, their starts, and the emotes' versions there (emote/j_clap, emote/s_doze).
    /// </summary>
    public static byte SeatedMode(string? key) => key == null ? (byte)0
        : GroundKey.IsMatch(key) ? (byte)1
        : ChairKey.IsMatch(key) ? (byte)2
        : BedKey.IsMatch(key) ? (byte)3
        : (byte)0;

    private static readonly Regex GroundKey = new(@"^(emote/(jmn|j_.+)|event_base/event_base_ground_start)$", RegexOptions.CultureInvariant);
    private static readonly Regex ChairKey = new(@"^(emote/(sit|s_.+)|event_base/event_base_chair_start)$", RegexOptions.CultureInvariant);
    private static readonly Regex BedKey = new(@"^emote/(l_.+|bed_.+)$", RegexOptions.CultureInvariant);
}

/// <summary>What a stop's owed base play does this update (<see cref="AnimationPreviewRules.OwedBase"/>).</summary>
internal enum OwedBaseStep
{
    Wait,
    Play,
    Drop,
}

/// <summary>A playback's step on a frame of its actor's redraw (<see cref="AnimationPreviewRules.Redraw"/>).</summary>
internal enum RedrawStep
{
    /// <summary>Nothing to do: no redraw, or no body timeline held.</summary>
    None,
    /// <summary>The body went: put the actor's own base and mode back before the game plays the held timeline on the new body.</summary>
    Release,
    /// <summary>Released, and the body isn't back yet.</summary>
    Wait,
    /// <summary>The body is back: play the released timeline again, checked against the new skeleton.</summary>
    Resume,
}

/// <summary>
/// The animation preview's temporary mod, persisted in the plugin's config folder (mirrors
/// PreviewModStore): saved atomically, and an unreadable file is set aside instead of overwritten.
/// </summary>
internal sealed class AnimationPreviewStore
{
    public const string FileName = "AnimationPreview.json";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;
    private readonly object _lock = new();
    private AnimationPreviewRecord? _record;

    public AnimationPreviewStore(string configDirectory, string fileName = FileName)
        => _path = Path.Combine(configDirectory, fileName);

    public string LoadError { get; private set; } = string.Empty;

    public AnimationPreviewRecord? Record
    {
        get { lock (_lock) return _record; }
    }

    public void Load()
    {
        lock (_lock)
        {
            LoadError = string.Empty;
            try
            {
                _record = File.Exists(_path) ? Validate(JsonSerializer.Deserialize<AnimationPreviewRecord>(File.ReadAllText(_path), Json)) : null;
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
            {
                var aside = $"{_path}.unreadable-{DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)}";
                try { File.Move(_path, aside); }
                catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException) { aside = _path; }
                LoadError = $"Could not read the animation preview record ({e.Message}); it was kept as {Path.GetFileName(aside)}.";
                _record = null;
            }
        }
    }

    public void Save(AnimationPreviewRecord record)
    {
        lock (_lock)
        {
            Validate(record);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(record, Json));
            File.Move(temporary, _path, true);
            _record = record;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            if (File.Exists(_path))
                File.Delete(_path);
            _record = null;
        }
    }

    private static AnimationPreviewRecord Validate(AnimationPreviewRecord? record)
        => record is { Tag.Length: > 0, CollectionId: var id } && id != Guid.Empty && AnimationPreviewRules.IsSessionFolder(record.SessionFolder)
            ? record
            : throw new InvalidDataException("The animation preview record is incomplete.");
}
