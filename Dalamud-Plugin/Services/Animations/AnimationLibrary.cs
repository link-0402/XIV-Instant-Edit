using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace InstantEdit.Services.Animations;

/// <summary>The lists the Timeline window's loader shows.</summary>
internal enum AnimationLibraryGroup : byte { Emotes, Dances, Idles, GroundSits, ChairSits, Lying, Movement, Expressions, Other }

/// <summary>
/// One animation the loader can play on the GPose actor: an ActionTimeline row with a name people
/// know it by. <paramref name="Face"/> plays it on the face, as an expression; <paramref name="Loop"/> when it loops.
/// </summary>
/// <param name="Detail">What it is in the game: the emote's command, or the timeline's key.</param>
/// <param name="StartOf">For a start, the timeline it plays before, listed right after it; else 0.</param>
internal sealed record AnimationLibraryItem(AnimationLibraryGroup Group, ushort Timeline, string Name, string Detail, string Key,
    bool Face = false, bool Loop = false, ushort StartOf = 0);

/// <summary>
/// Everything the loader offers from the game sheets: emotes with their sitting
/// and upper-body versions and the one the game plays without a target (/dote alone), the dances and cheers, the standing idles and the ground, chair and bed poses numbered as
/// /changepose cycles them (each with the start that plays before it), every movement track, the expressions, and every other timeline by its
/// name or key. The poses come from the hidden emotes /changepose plays, so a new pose appears by itself.
/// </summary>
internal static class AnimationLibrary
{
    /// <summary>
    /// An ActionTimeline row: its key, how it loads and whether it loops. Lumina's Pause column is the loop bit: set on idles, movement,
    /// poses, sits and dances, clear on starts and one-shot emotes. Its IsLoop is set on nearly every row (read in game 2026-11-29).
    /// </summary>
    internal sealed record TimelineRow(ushort Id, string Key, byte LoadType, bool Loops = false);

    /// <summary>
    /// An Emote row: its name, command, category name and its seven timelines (0 for none): the
    /// emote, its start, and its versions on the ground, in a chair, for the upper body and lying down.
    /// </summary>
    internal sealed record EmoteRow(uint Id, string Name, string Command, string Category, ImmutableArray<ushort> Timelines);

    // The base pose each family cycles from, and the numbered poses /changepose adds to it.
    private static readonly (AnimationLibraryGroup Group, string Name, string Poses, string Base, Regex Pose)[] Families =
    [
        (AnimationLibraryGroup.Idles, "Idle", "Idle pose", "normal/idle", new Regex(@"^emote/pose(\d+)_loop$", RegexOptions.CultureInvariant)),
        (AnimationLibraryGroup.GroundSits, "Ground sit", "Ground sit pose", "emote/jmn", new Regex(@"^emote/j_pose(\d+)_loop$", RegexOptions.CultureInvariant)),
        (AnimationLibraryGroup.ChairSits, "Chair sit", "Chair sit pose", "emote/sit", new Regex(@"^emote/s_pose(\d+)_loop$", RegexOptions.CultureInvariant)),
        (AnimationLibraryGroup.Lying, "Lying in bed", "Lying pose", "emote/bed_liedown_loop", new Regex(@"^emote/l_pose(\d+)_loop$", RegexOptions.CultureInvariant)),
    ];

    // Other timelines whose keys say little, by the name people know them by. Teleport and Return play the
    // common cast start and loop, then their own finish (Action 5 and 6).
    private static readonly Dictionary<string, string> KnownNames = new(StringComparer.Ordinal)
    {
        ["normal/magic_cmn_start"] = "Teleport / Return cast start",
        ["normal/magic_cmn_loop"] = "Teleport / Return cast loop",
        ["normal/telepo"] = "Teleport",
        ["normal/telepo_sp1"] = "Teleport (wedding ring)",
        ["normal/dejon"] = "Return",
        ["event/event_telepo_depop"] = "Teleport (cutscene)",
    };

    // The dances and cheers whose keys don't start with emote/dance: Little Ladies' Dance, the Cheer On, Wave, Jump,
    // Rhythm and Light emotes in every colour, and the emotes that move to a rhythm like them. By key, since the
    // sheet's names follow the client's language.
    private static readonly HashSet<string> DanceKeys = new(StringComparer.Ordinal)
    {
        "emote_sp/sp44",
        "emote_sp/sp10_loop", "emote_sp/sp11_loop", "emote_sp/sp12_loop", "emote_sp/sp47_loop", "emote_sp/sp48_loop", "emote_sp/sp49_loop",
        "emote_sp/sp73_loop", "emote_sp/sp74_loop", "emote_sp/sp78_loop", "emote_sp/sp79_loop", "emote_sp/sp80_loop",
        "emote_sp/sp86_loop", "emote_sp/sp87_loop", "emote_sp/sp88_loop", "emote_sp/sp89_loop",
        // Hum, Spirit, Songbird, Charmed, Wasshoi, Conduct; Uchiwasshoi, Twirl, Senor Sabotender (these three play once).
        "emote/loop_emot19_loop", "emote/loop_emot27_loop", "emote_sp/sp05_loop", "emote_sp/sp09_loop", "emote_sp/sp24_loop", "emote_sp/sp68_loop",
        "emote_sp/sp56", "emote/act_emot42", "emote/act_emot18",
    };

    /// <summary>Whether the emote whose own timeline is <paramref name="key"/> is a dance, a cheer or another emote that moves to a rhythm, listed under Dances.</summary>
    internal static bool IsDance(string key) => key.StartsWith("emote/dance", StringComparison.Ordinal) || DanceKeys.Contains(key);

    // An emote's timelines after its own: its start, then its versions in these places.
    private static readonly string?[] Versions = [null, "start", "on the ground", "in a chair", "upper body", "lying down", null];

    public static string GroupName(AnimationLibraryGroup group) => group switch
    {
        AnimationLibraryGroup.Emotes => "Emotes",
        AnimationLibraryGroup.Dances => "Dances",
        AnimationLibraryGroup.Idles => "Idles",
        AnimationLibraryGroup.GroundSits => "Ground sits",
        AnimationLibraryGroup.ChairSits => "Chair sits",
        AnimationLibraryGroup.Lying => "Lying",
        AnimationLibraryGroup.Movement => "Movement",
        AnimationLibraryGroup.Expressions => "Expressions",
        _ => "Other",
    };

    /// <summary>Reads the sheets. Slow enough to run off the framework thread.</summary>
    public static ImmutableArray<AnimationLibraryItem> Read(IDataManager data)
    {
        var timelines = data.GetExcelSheet<ActionTimeline>()
            .Where(row => row.RowId is > 0 and <= ushort.MaxValue)
            .Select(row => new TimelineRow((ushort)row.RowId, row.Key.ExtractText(), row.LoadType, row.Pause))
            .ToArray();
        var emotes = data.GetExcelSheet<Emote>().Select(row => new EmoteRow(row.RowId, row.Name.ExtractText(),
            row.TextCommand.IsValid ? row.TextCommand.Value.Command.ExtractText() : string.Empty,
            row.EmoteCategory.IsValid ? row.EmoteCategory.Value.Name.ExtractText() : string.Empty,
            [.. row.ActionTimeline.Select(t => t.RowId is > 0 and <= ushort.MaxValue ? (ushort)t.RowId : (ushort)0)])).ToArray();
        return Build(timelines, emotes, Empty(data, timelines, emotes), OtherAnimationNames.Read(data, emotes));
    }

    /// <summary>
    /// The emotes' versions whose timeline file holds nothing: the game goes straight to the loop, so playing
    /// one shows nothing to open. Most starts without a motion file of their own are such (Bomb Dance's).
    /// </summary>
    private static HashSet<ushort> Empty(IDataManager data, IEnumerable<TimelineRow> timelines, IEnumerable<EmoteRow> emotes)
    {
        var keys = new Dictionary<ushort, string>();
        foreach (var row in timelines)
            if (row.Key.Length > 0)
                keys.TryAdd(row.Id, row.Key);
        var empty = new HashSet<ushort>();
        foreach (var id in emotes.SelectMany(e => e.Timelines.Skip(1)).Where(id => id > 0).Distinct())
        {
            if (!keys.TryGetValue(id, out var key) || !AnimationDependencies.SafeGamePath($"chara/action/{key}.tmb"))
                continue;
            try
            {
                if (data.GetFile($"chara/action/{key}.tmb")?.Data is { } bytes && Timeline.TmbFile.Parse(bytes).Entries.IsEmpty)
                    empty.Add(id);
            }
            catch (InvalidDataException)
            {
                // A timeline this can't read stays listed.
            }
        }
        return empty;
    }

    /// <summary>
    /// The loader's items in group order, from the sheets' rows. The <paramref name="empty"/> timelines
    /// play nothing and are left out.
    /// </summary>
    public static ImmutableArray<AnimationLibraryItem> Build(IEnumerable<TimelineRow> timelineRows, IEnumerable<EmoteRow> emoteRows,
        IReadOnlySet<ushort>? empty = null, OtherAnimationNames? otherNames = null)
    {
        var timelines = new Dictionary<ushort, TimelineRow>();
        foreach (var row in timelineRows)
            if (row.Key.Length > 0)
                timelines.TryAdd(row.Id, row);
        var emotes = emoteRows.ToArray();
        var items = new List<AnimationLibraryItem>();
        var listed = new HashSet<ushort>();

        void Add(AnimationLibraryGroup group, ushort id, string name, string detail, bool face = false, ushort startOf = 0)
        {
            if (!timelines.TryGetValue(id, out var row))
                return;
            items.Add(new AnimationLibraryItem(group, id, name, detail, row.Key, face, row.Loops, startOf));
            listed.Add(id);
        }

        // The emotes the game plays without a target (/dote alone plays its own file), which have no command: by the key they stand in for.
        var noTarget = emotes.Where(e => e.Command.Length == 0 && e.Timelines.Length > 0 && timelines.TryGetValue(e.Timelines[0], out var row) &&
                row.Key.EndsWith(NoTargetPairs.Suffix, StringComparison.Ordinal))
            .ToLookup(e => NoTargetPairs.PairKey(timelines[e.Timelines[0]].Key), StringComparer.Ordinal);
        var commands = emotes.Where(e => e.Name.Length > 0 && e.Command.Length > 0 && e.Timelines.Length > 0).ToArray();
        var commandKeys = commands.Where(e => timelines.ContainsKey(e.Timelines[0])).Select(e => timelines[e.Timelines[0]].Key).ToHashSet(StringComparer.Ordinal);

        // A no-target emote right after the emote it stands in for, named and grouped as that one; one without it by its own name.
        void AddNoTarget(EmoteRow emote, string name, string detail)
        {
            var id = emote.Timelines[0];
            if (!listed.Contains(id))
                Add(IsDance(NoTargetPairs.PairKey(timelines[id].Key)) ? AnimationLibraryGroup.Dances : AnimationLibraryGroup.Emotes, id,
                    NoTargetPairs.NoTargetName(name), detail);
        }

        // Emotes and expressions, by name.
        foreach (var emote in commands.Concat(noTarget.Where(group => !commandKeys.Contains(group.Key)).SelectMany(group => group).Where(e => e.Name.Length > 0))
                     .OrderBy(e => e.Command.Length > 0 ? e.Name : NoTargetPairs.NoTargetName(e.Name), StringComparer.OrdinalIgnoreCase))
        {
            if (emote.Command.Length == 0)
            {
                AddNoTarget(emote, emote.Name, timelines[emote.Timelines[0]].Key);
                continue;
            }
            var main = emote.Timelines[0];
            if (!timelines.TryGetValue(main, out var mainRow))
                continue;
            if (AnimationCatalog.IsExpressionKey(mainRow.LoadType, mainRow.Key))
            {
                Add(AnimationLibraryGroup.Expressions, main, emote.Name, emote.Command, true);
                continue;
            }
            var group = IsDance(mainRow.Key) ? AnimationLibraryGroup.Dances : AnimationLibraryGroup.Emotes;
            Add(group, main, emote.Name, emote.Command);
            var seen = new HashSet<ushort> { main };
            for (var i = 1; i < Math.Min(emote.Timelines.Length, Versions.Length); i++)
                if (Versions[i] is { } version && emote.Timelines[i] is var id and > 0 && empty?.Contains(id) != true && seen.Add(id))
                    Add(group, id, $"{emote.Name} ({version})", emote.Command, startOf: i == 1 ? main : (ushort)0);
            foreach (var alone in noTarget[mainRow.Key])
                AddNoTarget(alone, emote.Name, emote.Command);
        }

        // A pose and the start its emote plays before it, each a row of its own.
        void AddPose(AnimationLibraryGroup group, ushort id, string name, EmoteRow? emote)
        {
            Add(group, id, name, timelines[id].Key);
            if (emote is { Timelines: [_, var start, ..] } && start > 0 && start != id && empty?.Contains(start) != true &&
                timelines.TryGetValue(start, out var startRow))
                Add(group, start, $"{name} start", startRow.Key, startOf: id);
        }

        // The idles and the sitting and lying poses, as /changepose numbers them, each with its start.
        foreach (var (group, name, poseName, baseKey, pose) in Families)
        {
            var baseEmote = emotes.FirstOrDefault(e => e.Timelines.Length > 0 && timelines.TryGetValue(e.Timelines[0], out var row) && row.Key == baseKey);
            var first = group == AnimationLibraryGroup.Idles
                ? timelines.Values.Where(row => row.Key == baseKey).Select(row => row.Id).DefaultIfEmpty().Min()
                : baseEmote?.Timelines[0] ?? 0;
            if (first > 0)
                AddPose(group, first, name, baseEmote);
            var poses = new SortedDictionary<int, EmoteRow>();
            foreach (var emote in emotes)
                if (emote.Timelines.FirstOrDefault() is var id and > 0 && timelines.TryGetValue(id, out var row) &&
                    pose.Match(row.Key) is { Success: true } match && int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var number))
                    poses.TryAdd(number, emote);
            foreach (var (number, emote) in poses)
                AddPose(group, emote.Timelines[0], $"{poseName} {number}", emote);
        }

        // Walking, running, sprinting, jumping and turning, each its own track.
        foreach (var (id, name) in AnimationCatalog.Movement.OrderBy(pair => pair.Key))
            Add(AnimationLibraryGroup.Movement, id, name, timelines.TryGetValue(id, out var row) ? row.Key : string.Empty);

        // Keep the explicit names (Teleport, Return), then list named actions together and the rest by key.
        var others = timelines.Values.Where(row => !listed.Contains(row.Id) && empty?.Contains(row.Id) != true)
            .Select(row => (Row: row, Name: KnownNames.GetValueOrDefault(row.Key) ?? otherNames?.Find(row.Id)));
        foreach (var (row, name) in others.OrderBy(item => item.Name == null).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(item => item.Row.Key, StringComparer.Ordinal).ThenBy(item => item.Row.Id))
            items.Add(new AnimationLibraryItem(AnimationLibraryGroup.Other, row.Id, name ?? KeyName(row.Key),
                $"#{row.Id.ToString(CultureInfo.InvariantCulture)} · {row.Key}", row.Key,
                AnimationCatalog.IsExpressionKey(row.LoadType, row.Key), row.Loops));
        return [.. items.OrderBy(item => item.Group)];
    }

    /// <summary>An other timeline's name: the one people know it by ("normal/telepo" as "Teleport"), or <see cref="KeyName"/>.</summary>
    internal static string TimelineName(string key) => KnownNames.GetValueOrDefault(key) ?? KeyName(key);

    /// <summary>A timeline key as a name: its last part with spaces, "event_base/event_base_chair_talk" as "Chair talk".</summary>
    internal static string KeyName(string key)
    {
        var slash = key.LastIndexOf('/');
        var name = slash >= 0 ? key[(slash + 1)..] : key;
        var folder = slash > 0 ? key[..slash] : string.Empty;
        var lastFolder = folder[(folder.LastIndexOf('/') + 1)..];
        if (lastFolder.Length > 0 && name.StartsWith(lastFolder + "_", StringComparison.Ordinal) && name.Length > lastFolder.Length + 1)
            name = name[(lastFolder.Length + 1)..];
        name = name.Replace('_', ' ').Trim();
        return name.Length == 0 ? key : char.ToUpperInvariant(name[0]) + name[1..];
    }

    /// <summary>Whether <paramref name="item"/> matches every word of <paramref name="search"/> in its name or detail.</summary>
    public static bool Matches(AnimationLibraryItem item, string search)
    {
        foreach (var word in search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!item.Name.Contains(word, StringComparison.OrdinalIgnoreCase) && !item.Detail.Contains(word, StringComparison.OrdinalIgnoreCase) &&
                !item.Key.Contains(word, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    /// <summary>
    /// Whether the clip at <paramref name="gamePath"/> is a numbered idle, ground, chair or bed pose
    /// (emote/pose03_loop and the like). The game runs such a pose's timeline to its last entry's end and holds it
    /// there while the motion loops on its own (seen in game 2026-10-29: Idle pose 3's timeline stayed at frame 70);
    /// its faces still play again each time that much time passes (seen 2026-11-04), so they keep step with the motion
    /// only when that end is the motion's length.
    /// </summary>
    public static bool IsPoseLoop(string gamePath)
    {
        const string folder = "/bt_common/";
        var at = gamePath.LastIndexOf(folder, StringComparison.OrdinalIgnoreCase);
        if (at < 0 || !gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase))
            return false;
        var key = gamePath[(at + folder.Length)..^4].ToLowerInvariant();
        return Families.Any(family => family.Pose.IsMatch(key));
    }
}
