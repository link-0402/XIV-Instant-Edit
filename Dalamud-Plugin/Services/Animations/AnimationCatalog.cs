using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace InstantEdit.Services.Animations;

/// <summary>Emote relationships come from sheets. Path layouts follow VFXEditor's emote selector.</summary>
internal sealed class AnimationCatalog
{
    internal sealed record Timeline(ushort Id, string Key, string Name, byte LoadType, bool Loop,
        ImmutableArray<ushort> Family, ImmutableArray<ushort> Startups)
    {
        /// <summary>
        /// An expression emote's timeline (/smile plays facial/pose/smile): it plays a face on the face
        /// skeleton, from the library its TMB names or the face's resident set.
        /// </summary>
        public bool IsExpression => IsExpressionKey(LoadType, Key);
    }

    private const string FacialPrefix = "facial/pose/";

    internal static bool IsExpressionKey(byte loadType, string key) => loadType == 0 && key.StartsWith(FacialPrefix, StringComparison.Ordinal);
    private readonly Dictionary<ushort, Timeline> timelines = [];
    // Every other timeline the game has, for the ones the loader plays (see FindAny); none in tests.
    private readonly IReadOnlyDictionary<ushort, Timeline> others = new Dictionary<ushort, Timeline>();
    private readonly Lazy<PapLoadTable?> papTable;
    /// <summary>The game's PAP load table, or null when it can't be read: then every race loads its own paths.</summary>
    public PapLoadTable? PapTable => papTable.Value;
    private static readonly ImmutableHashSet<ushort> ExplicitIdleIds =
        [3, 3124, 3126, 3182, 3184, 7405, 7407, 642, 643, 653, 654, 3136, 3138, 3171,
            3132, 3134, 8002, 8004, 585, 3140, 3142, 7367, 8063, 8066, 8068];
    /// <summary>
    /// The normal movement rows (outside battle stance). They share two PAPs: move_a holds the
    /// forward walk and run, the back walk, sprint and the jump; move_b the side steps and the turns.
    /// Each row's TMB names the one clip it plays.
    /// </summary>
    private static readonly ImmutableDictionary<ushort, string> MovementNames = new Dictionary<ushort, string>
    {
        [7] = "Turn Left", [8] = "Turn Right",
        [13] = "Walk", [14] = "Walk Left", [15] = "Walk Right", [16] = "Walk Back",
        [22] = "Run", [23] = "Run Left", [24] = "Run Right",
        [25] = "Run Start", [26] = "Run Start Back Right", [27] = "Run Start Back Left",
        [30] = "Sprint", [31] = "Jump Start", [32] = "Jump Falling", [33] = "Jump Landing",
    }.ToImmutableDictionary();
    private static readonly ImmutableHashSet<string> MovementKeys =
    [
        "normal/turn_loop_l", "normal/turn_loop_r", "normal/walk", "normal/walk_l", "normal/walk_r", "normal/walk_b",
        "normal/run", "normal/run_l", "normal/run_r", "normal/run_start", "normal/run_start_br", "normal/run_start_bl",
        "normal/sprint", "normal/jump_start", "normal/jump_falling", "normal/jump_landing",
    ];

    internal static bool IsExplicitIdle(ushort id) => ExplicitIdleIds.Contains(id);
    /// <summary>The normal movement rows by name, each playing one clip of the shared movement PAPs.</summary>
    internal static IReadOnlyDictionary<ushort, string> Movement => MovementNames;
    internal static bool IsMovement(ushort id) => MovementNames.ContainsKey(id);
    /// <summary>A movement row's name (Run, Jump Start), or null for any other timeline.</summary>
    internal static string? MovementName(ushort id) => MovementNames.GetValueOrDefault(id);
    /// <summary>A timeline that plays one clip of the shared movement PAPs.</summary>
    internal static bool IsMovement(Timeline timeline) => MovementKeys.Contains(timeline.Key);

    public AnimationCatalog(IDataManager data)
    {
        papTable = new(() =>
        {
            try { return data.GetFile(PapLoadTable.GamePath)?.Data is { } bytes ? new PapLoadTable(bytes) : null; }
            catch (InvalidDataException) { return null; }
        });
        var sheet = data.GetExcelSheet<ActionTimeline>();
        var groups = new Dictionary<ushort, HashSet<ushort>>();
        var names = new Dictionary<ushort, string>();
        // A loop's startup is its emote's intro row (its second timeline), not the emote mode's StartEmote: that names the
        // generic chair, ground or bed start for every numbered pose (s_pose01_loop gets event_base_chair_start, not
        // s_pose01_start). Counted in game 2026-11-29. The base sits need the intro row: /sit plays emote/sit after
        // event_base/event_base_chair_start, which no sibling *_start file finds (read in game 2026-11-30).
        var startups = EmoteStartups(data.GetExcelSheet<Emote>().Select(emote => emote.ActionTimeline.Select(t => t.IsValid ? t.RowId : 0).ToArray()),
            id => sheet.TryGetRow(id, out var row) && row.Pause);
        foreach (var emote in data.GetExcelSheet<Emote>())
        {
            var family = emote.ActionTimeline.Where(t => t.RowId is > 0 and <= ushort.MaxValue && t.IsValid)
                .Select(t => (ushort)t.RowId).ToHashSet();
            if (emote.EmoteMode.RowId > 0 && emote.EmoteMode.IsValid && emote.EmoteMode.Value.EndEmote is { RowId: > 0, IsValid: true } end)
                family.UnionWith(end.Value.ActionTimeline.Where(t => t.RowId is > 0 and <= ushort.MaxValue && t.IsValid).Select(t => (ushort)t.RowId));
            foreach (var id in family)
            {
                if (!groups.TryGetValue(id, out var group)) groups[id] = group = [];
                group.UnionWith(family);
                names.TryAdd(id, emote.Name.ExtractText());
            }
        }
        // Explicit player timeline IDs shared with LivePose's timeline identification.
        // Movement rows are opt-in here so unrelated combat/system rows remain excluded.
        // Sitting can report either the transition/start row or the loop row:
        // chair sit 642 -> 643, ground sit 653 -> 654.
        foreach (var id in ExplicitIdleIds) { groups.TryAdd(id, [id]); names.TryAdd(id, "Idle"); }
        // Walking, running, sprinting, jumping and turning each report their own row.
        foreach (var (id, name) in MovementNames) { groups.TryAdd(id, [id]); names.TryAdd(id, name); }
        // Lumina's Pause column is the loop bit; its IsLoop is set on nearly every row (read in game 2026-11-29).
        foreach (var (id, family) in groups)
            if (sheet.TryGetRow(id, out var row) && !row.Key.IsEmpty)
                timelines[id] = new Timeline(id, row.Key.ExtractText(), names[id], row.LoadType, row.Pause,
                    family.Order().ToImmutableArray(), startups.GetValueOrDefault(id, []));
        var others = new Dictionary<ushort, Timeline>();
        foreach (var row in sheet)
            if (row.RowId is > 0 and <= ushort.MaxValue && !timelines.ContainsKey((ushort)row.RowId) && !row.Key.IsEmpty)
            {
                var key = row.Key.ExtractText();
                others[(ushort)row.RowId] = new Timeline((ushort)row.RowId, key, AnimationLibrary.TimelineName(key), row.LoadType, row.Pause,
                    [(ushort)row.RowId], []);
            }
        this.others = others;
    }
    public Timeline? Find(ushort id) => timelines.GetValueOrDefault(id);

    /// <summary>
    /// Each looping emote timeline's startup: the one-shot intro row its emotes list second (Emote.ActionTimeline[1]).
    /// A loop whose emotes name different intros gets none, so its sibling *_start file is used instead.
    /// </summary>
    internal static Dictionary<ushort, ImmutableArray<ushort>> EmoteStartups(IEnumerable<uint[]> emoteTimelines, Func<uint, bool> loops)
    {
        var found = new Dictionary<ushort, HashSet<ushort>>();
        foreach (var ids in emoteTimelines)
            if (ids is [var loop and > 0 and <= ushort.MaxValue, var start and > 0 and <= ushort.MaxValue, ..] && loop != start &&
                loops(loop) && !loops(start))
            {
                if (!found.TryGetValue((ushort)loop, out var set)) found[(ushort)loop] = set = [];
                set.Add((ushort)start);
            }
        return found.Where(pair => pair.Value.Count == 1).ToDictionary(pair => pair.Key, pair => pair.Value.ToImmutableArray());
    }

    /// <summary>
    /// <see cref="Find"/>, or any other timeline the game has, on its own: the loader's Other rows, which the
    /// listener hears only when the loader plays them, not whenever a character does.
    /// </summary>
    public Timeline? FindAny(ushort id) => timelines.GetValueOrDefault(id) ?? others.GetValueOrDefault(id);

    // Built on first use, published whole (an array reference); two threads building it at once build the same list.
    private (string Key, string Name)[]? expressions;

    /// <summary>
    /// Every expression timeline the game has (facial/pose/x), each key once with its name: an emote's that plays it when there is one,
    /// else the one its key gives.
    /// </summary>
    public IReadOnlyList<(string Key, string Name)> Expressions => expressions ??= timelines.Values.OrderBy(timeline => timeline.Id)
        .Concat(others.Values.OrderBy(timeline => timeline.Id)).Where(timeline => timeline.IsExpression)
        .DistinctBy(timeline => timeline.Key, StringComparer.Ordinal).Select(timeline => (timeline.Key, timeline.Name)).ToArray();

    // Built on first use; two threads building it at once build the same index.
    private Dictionary<string, Timeline>? byKey;

    /// <summary>The timeline the game has with <paramref name="key"/>, the lowest row of those sharing it; null when none has it.</summary>
    public Timeline? FindKey(string key) => (byKey ??=timelines.Values.Concat(others.Values).GroupBy(timeline => timeline.Key, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.MinBy(timeline => timeline.Id)!, StringComparer.Ordinal)).GetValueOrDefault(key);

    // Built on first use; two threads building it at once build the same index.
    private Dictionary<string, Timeline>? startKeys;

    /// <summary>
    /// The timeline that plays <paramref name="startupPap"/>, a sibling startup (<see cref="SiblingStartupPath"/>) no emote
    /// names, by the key its path ends with (emote/pose05_start for .../emote/pose05_start.pap). Null when no
    /// one-shot timeline, or one whose key ends in "_start", has that key.
    /// </summary>
    public Timeline? FindStartup(string startupPap)
    {
        const string pap = ".pap";
        var keys = startKeys ??= timelines.Values.Concat(others.Values)
            .Where(timeline => !timeline.Loop || timeline.Key.EndsWith("_start", StringComparison.Ordinal))
            .GroupBy(timeline => timeline.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.MinBy(timeline => timeline.Id)!, StringComparer.Ordinal);
        if (!startupPap.EndsWith(pap, StringComparison.Ordinal))
            return null;
        var parts = startupPap[..^pap.Length].Split('/');
        for (var take = 1; take <= Math.Min(3, parts.Length); take++)
            if (keys.TryGetValue(string.Join('/', parts[^take..]), out var found))
                return found;
        return null;
    }
    private static ImmutableArray<string> PapKeys(Timeline timeline) => timeline.Key switch
    {
        "normal/idle" => ["resident/idle"],
        _ when IsMovement(timeline) => ["resident/move_a", "resident/move_b"],
        _ => [timeline.Key],
    };

    public static bool Matches(Timeline timeline, string pap, string clip) =>
        PapKeys(timeline).Any(key => pap.EndsWith("/" + key + ".pap", StringComparison.Ordinal)) ||
        clip == timeline.Key || clip == timeline.Key.Split('/').Last() ||
        timeline.IsExpression && pap.EndsWith("/nonresident/" + timeline.Key[FacialPrefix.Length..] + ".pap", StringComparison.Ordinal);

    /// <summary>
    /// The PAPs that may hold what <paramref name="timeline"/> plays, for the player whose loaded
    /// paths are <paramref name="known"/>. An expression's face comes from the library its TMB names
    /// (<paramref name="facePacks"/>, such as "smile"), or from the face's resident set when it
    /// names none: Straight Face, Shut Eyes, Endure, Ouch and Concentrate play cfxf_ motions
    /// every face always has loaded.
    /// </summary>
    public static ImmutableArray<string> CandidatePapPaths(Timeline timeline, IEnumerable<string> known, PapLoadTable? table = null,
        IEnumerable<string>? facePacks = null)
    {
        var paths = known.Where(AnimationDependencies.SafeGamePath).Distinct(StringComparer.Ordinal).ToArray();
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        if (!AnimationDependencies.SafeGamePath(timeline.Key)) return [];
        // Penumbra's resource tree exposes skeletons and material PAPs, but does
        // not enumerate the character's skeletal animation packs. Resolve the
        // active ActionTimeline against the player's base/face skeleton variants.
        foreach (var path in paths)
        {
            if (path.EndsWith(".pap", StringComparison.Ordinal) && Matches(timeline, path, "")) candidates.Add(path);
            var parts = path.Split('/');
            if (parts.Length != 7 || parts[0] != "chara" || parts[1] != "human" || parts[3] != "skeleton" ||
                !path.EndsWith(".sklb", StringComparison.Ordinal)) continue;
            // A race without its own copy plays the one the game's load table names. Body timelines of both
            // load types read bt_common: "(on the ground)" emotes play emote/add_*.pap with load type 0.
            if (timeline.LoadType is 0 or 2 && !timeline.IsExpression && parts[4] == "base")
                foreach (var key in PapKeys(timeline))
                    candidates.Add(Loaded($"chara/human/{parts[2]}/animation/a0001/bt_common/{key}.pap", table));
            else if (timeline.IsExpression && parts[4] == "face")
            {
                // The face's animation folder is its skeleton's: faces sharing a skeleton share it too.
                var face = $"chara/human/{parts[2]}/animation/{parts[5]}";
                candidates.Add($"{face}/nonresident/{timeline.Key[FacialPrefix.Length..]}.pap");
                candidates.Add($"{face}/resident/face.pap");
                foreach (var pack in facePacks ?? [])
                    if (FacePackPath(face, pack) is { } library)
                        candidates.Add(library);
            }
        }
        return candidates.Order(StringComparer.Ordinal).ToImmutableArray();
    }

    /// <summary>A face library's PAP in a face's animation folder, or null for a name that is no safe path.</summary>
    private static string? FacePackPath(string faceFolder, string pack)
    {
        var path = $"{faceFolder}/nonresident/{pack}.pap";
        return pack.Length > 0 && AnimationDependencies.SafeGamePath(path) ? path : null;
    }

    internal AnimationCatalog(IEnumerable<Timeline> entries, PapLoadTable? table = null)
    {
        papTable = new(() => table);
        foreach (var timeline in entries) timelines.Add(timeline.Id, timeline);
    }

    private static string Loaded(string path, PapLoadTable? table) => table?.Resolve(path) ?? path;

    /// <summary>The one base skeleton path among loaded paths, the character's own; null for none or several.</summary>
    internal static string? BaseSkeleton(IEnumerable<string> paths)
    {
        var bases = paths.Where(path => path.Split('/') is { Length: 7 } p && p[0] == "chara" && p[1] == "human" &&
            p[3] == "skeleton" && p[4] == "base" && p[6].EndsWith(".sklb", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToArray();
        return bases.Length == 1 ? bases[0] : null;
    }

    /// <summary>The race of the one base skeleton among loaded paths, the race that requests body PAPs.</summary>
    private static string? BaseRace(IEnumerable<string> paths) => BaseSkeleton(paths)?.Split('/')[2];

    public static string? PapPath(Timeline timeline, string selectedPap, IEnumerable<string> known, PapLoadTable? table = null)
    {
        if (!AnimationDependencies.SafeGamePath(timeline.Key)) return null;
        var paths = known.Where(AnimationDependencies.SafeGamePath).Distinct(StringComparer.Ordinal).ToArray();
        var parts = selectedPap.Split('/');
        if (parts.Length < 8 || parts[0] != "chara" || parts[1] != "human" || parts[3] != "animation") return null;
        if (timeline.IsExpression)
        {
            var face = paths.Select(p => p.Split('/')).Where(p => p.Length == 7 && p[0] == "chara" && p[1] == "human" &&
                p[2] == parts[2] && p[3] == "skeleton" && p[4] == "face" && p[6].EndsWith(".sklb", StringComparison.Ordinal))
                .Select(p => p[5]).Distinct().ToArray();
            if (face.Length == 0) face = paths.Select(p => p.Split('/')).Where(p => p.Length > 6 && p[0] == "chara" && p[1] == "human" &&
                p[2] == parts[2] && p[3] == "animation" && p[4].StartsWith('f')).Select(p => p[4]).Distinct().ToArray();
            return face.Length == 1 ? $"chara/human/{parts[2]}/animation/{face[0]}/nonresident/{timeline.Key[FacialPrefix.Length..]}.pap" : null;
        }
        if (AnimationDependencies.SafeGamePath(selectedPap) &&
            PapKeys(timeline).Any(key => selectedPap.EndsWith("/" + key + ".pap", StringComparison.Ordinal)))
            return selectedPap;
        // The selected clip may be another race's copy. The player's race requests the
        // family member, and the load table can send it to a third race.
        var race = BaseRace(paths) ?? parts[2];
        var requested = timeline.LoadType > 2 || timeline.LoadType == 1 && parts[5] == "bt_common" ? null :
            Loaded($"chara/human/{race}/animation/a0001/{(timeline.LoadType == 1 ? parts[5] : "bt_common")}/{PapKeys(timeline)[0]}.pap", table);
        var existing = paths.Where(p => (p == requested || p.StartsWith($"chara/human/{race}/animation/", StringComparison.Ordinal)) &&
            PapKeys(timeline).Any(key => p.EndsWith("/" + key + ".pap", StringComparison.Ordinal))).ToArray();
        if (existing.Length > 0) return existing.Length == 1 ? existing[0] : null;
        return requested;
    }

    /// <summary>
    /// Player idle PAPs commonly pair <c>*_loop.pap</c> with a sibling startup. The player's race
    /// requests it, so a loop borrowed from another race can still start from the player's own copy.
    /// </summary>
    public static string? SiblingStartupPath(string loopPath, IEnumerable<string>? known = null, PapLoadTable? table = null)
    {
        const string loop = "_loop.pap";
        if (!AnimationDependencies.SafeGamePath(loopPath) || !loopPath.EndsWith(loop, StringComparison.OrdinalIgnoreCase)) return null;
        var parts = (loopPath[..^loop.Length] + "_start.pap").Split('/');
        if (parts.Length > 4 && parts[0] == "chara" && parts[1] == "human" && parts[3] == "animation" &&
            known != null && BaseRace(known.Where(AnimationDependencies.SafeGamePath)) is { } race)
            parts[2] = race;
        return Loaded(string.Join('/', parts), table);
    }
}
