using System.Runtime.CompilerServices;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using GameAction = Lumina.Excel.Sheets.Action;

namespace InstantEdit.Services.Animations;

/// <summary>Names for Other, indexed by ActionTimeline row, including the part of the action each row plays.</summary>
internal sealed class OtherAnimationNames
{
    // The loader and copy picker read the same sheets on worker threads. Scan the actions once per client.
    private static readonly ConditionalWeakTable<IDataManager, Lazy<OtherAnimationNames>> Cache = new();
    private readonly Dictionary<ushort, (string? Name, bool Player)> names = [];

    public static OtherAnimationNames Read(IDataManager data, AnimationLibrary.EmoteRow[] emotes) =>
        Cache.GetValue(data, manager => new(() => Build(manager.GetExcelSheet<GameAction>(), manager.GetExcelSheet<CraftAction>(),
            manager.GetExcelSheet<EventAction>(), manager.GetExcelSheet<Perform>(), emotes))).Value;

    public string? Find(ushort id) => names.GetValueOrDefault(id).Name;

    // NPCs reuse player animations. A single player action takes precedence (Fast Blade on 310).
    // Conflicting labels at the same priority stay ambiguous even when one of them occurs again.
    internal void Add(uint id, string name, string? phase = null, bool player = false)
    {
        if (id is 0 or > ushort.MaxValue || string.IsNullOrWhiteSpace(name))
            return;
        var key = (ushort)id;
        var found = names.TryGetValue(key, out var current);
        if (found && (current.Player && !player || current.Player == player && current.Name == null))
            return;
        var label = phase == null ? name.Trim() : $"{name.Trim()} ({phase})";
        if (found && current.Player == player && current.Name != label)
            names[key] = (null, player);
        else
            names[key] = (label, player);
    }

    internal static OtherAnimationNames Build(IEnumerable<GameAction> actions, IEnumerable<CraftAction> crafts,
        IEnumerable<EventAction> events, IEnumerable<Perform> instruments, IEnumerable<AnimationLibrary.EmoteRow> emotes)
    {
        var result = new OtherAnimationNames();
        foreach (var action in actions)
        {
            var name = action.Name.ExtractText();
            result.Add(action.AnimationEnd.RowId, name, player: action.IsPlayerAction);
            result.Add(action.ActionTimelineHit.RowId, name, "hit");
            if (action.AnimationStart is { RowId: > 0, IsValid: true } cast)
                result.Add(cast.Value.Name.RowId, name, "cast");
        }
        foreach (var action in crafts)
        {
            var name = action.Name.ExtractText();
            result.Add(action.AnimationStart.RowId, name, "start");
            result.Add(action.AnimationEnd.RowId, name, "end");
        }
        foreach (var action in events)
        {
            var name = action.Name.ExtractText();
            result.Add(action.StartAnimation.RowId, name, "start");
            result.Add(action.LoopAnimation.RowId, name, "loop");
            result.Add(action.EndAnimation.RowId, name, "end");
        }
        foreach (var row in instruments)
        {
            var name = row.Instrument.ExtractText();
            result.Add(row.AnimationStart.RowId, name, "start");
            result.Add(row.AnimationIdle.RowId, name, "idle");
            result.Add(row.AnimationPlay01.RowId, name, "play 1");
            result.Add(row.AnimationPlay02.RowId, name, "play 2");
            result.Add(row.AnimationEnd.RowId, name, "end");
        }
        foreach (var emote in emotes)
            for (var i = 0; i < emote.Timelines.Length; i++)
                result.Add(emote.Timelines[i], emote.Name, i == 1 ? "start" : null);
        return result;
    }
}
