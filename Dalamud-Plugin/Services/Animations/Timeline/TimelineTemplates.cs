using System.Buffers.Binary;
using System.Collections.Immutable;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// New timeline entries, with the values vanilla emote timelines use (measured on the game's
/// c0101/c0801 emote PAPs): a sound plays once with its 3D range (C063 loop 1, position 1);
/// an effect lasts 30 frames from the caster to the target and shows for everyone (C012
/// visibility 3); a face is held on its pose with time control (C010 flags 1, 0 to 1); lip
/// sync plays at its own pace (C010 flags 0, 0 to its length).
/// <para>
/// A prop follows the emote_sp pattern (sp54, sp50): the sync effect every animated emote prop
/// uses (C173), the model (C198, summon slot 0 unless the request names 1, see <see cref="FreeSummon"/>; a model from a mod carries its source), and with a weapon timeline the animation
/// (C031 on that summon, 5 frames after the spawn) behind a hide-then-fade on the summon
/// (C094 0 to 0 for 5 frames, then 0 to 1 over 7), so its first pose never shows. One that ends before the clip
/// does ends as vanilla's do (sp50, sp54): a fade-out over its last 5 frames, then hidden to the clip's end (C094 1 to
/// 0, then 0 to 0). One that lasts to the clip's end gets neither, so it still shows when the clip loops.
/// A prop on a gear prop slot always lasts the whole clip from frame 0, as vanilla loops hold theirs (sp65_loop, sp72_loop): one that
/// starts later or ends sooner is gone after the first pass (seen in game 2026-11-21). In a loop every build also drops its fades
/// (<see cref="GearPropRows.Whole"/>): vanilla loops have none, and in a loop they would hide it again on every pass.
/// </para>
/// </summary>
internal static class TimelineTemplates
{
    public const string SyncEffect = "vfx/common/eff/syncactiontimelineclip01t.avfx";
    public const int AnimationDelay = 5;
    public const int FadeOutFrames = 5;
    /// <summary>How long an added prop lasts when the Add gives no length, in frames.</summary>
    public const int PropLength = 60;
    /// <summary>The frame a prop added from the picker starts on; it lasts from there to the clip's end, so it never blinks at the loop.</summary>
    public const int PropStart = 0;
    private static readonly byte[] SummonFilter = [1, 0, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>
    /// The kinds an added ("n") event may have. A C014 (weapon position) is never offered by Add; prop placement
    /// adds one to pick a summoned weapon's attach state.
    /// </summary>
    public static bool CanCreate(string magic) =>
        magic is "C009" or "C010" or "C012" or "C063" or "C031" or "C094" or "C173" or "C198" or "C014";

    /// <summary>The events one Add makes, keyed "" until the editor gives them keys; a prop's share a Group.</summary>
    public static ImmutableArray<TimelineEvent> Create(TimelineAddRequest request)
    {
        if (request.Start is < 0 or > TimelineDocument.MaxFrames) throw new InvalidDataException($"Start frame {request.Start} is out of range.");
        if (request.Duration is < 0 or > TimelineDocument.MaxFrames) throw new InvalidDataException($"A length of {request.Duration} frames is out of range.");
        int Length(int fallback) => request.Duration > 0 ? request.Duration : fallback;
        switch (request.Kind)
        {
            case TimelineAddKind.Sound:
                RequirePath(request.Path, ".scd");
                return [Event("C063", request.Start, 0, request.Path, new() { ["Loop"] = 1, ["SoundIndex"] = 0, ["PositionFlags"] = 1, ["BindId"] = 0 })];
            case TimelineAddKind.Effect:
                RequirePath(request.Path, ".avfx");
                return [Event("C012", request.Start, Length(30), request.Path, EffectDefaults())];
            case TimelineAddKind.Expression:
                if (!IsMotion(request.Path) || !request.Path.StartsWith("cfx", StringComparison.Ordinal) || request.Path.StartsWith("cfxl_", StringComparison.Ordinal))
                    throw new InvalidDataException($"'{request.Path}' is not a facial expression.");
                if (request.Pack != null && !TmbFile.IsSafePackName(request.Pack)) throw new InvalidDataException($"'{request.Pack}' is not a valid face pack name.");
                return [Event("C010", request.Start, Length(30), request.Path, new() { [TmbEntrySchema.TimeControlField] = 1 }) with { Pack = request.Pack }];
            case TimelineAddKind.LipSync:
                if (!IsMotion(request.Path) || !request.Path.StartsWith("cfxl_", StringComparison.Ordinal))
                    throw new InvalidDataException($"'{request.Path}' is not a lip motion.");
                if (request.Pack != null && !TmbFile.IsSafePackName(request.Pack)) throw new InvalidDataException($"'{request.Pack}' is not a valid face pack name.");
                return [Event("C010", request.Start, Length(40), request.Path, new() { [TmbEntrySchema.TimeControlField] = 0 }) with { Pack = request.Pack }];
            case TimelineAddKind.Prop:
                var prop = request.Prop ?? throw new InvalidDataException("A prop needs a model.");
                if (prop.Model is 0 or > (ushort)short.MaxValue || prop.Body > short.MaxValue)
                    throw new InvalidDataException($"Model {prop.Model} body {prop.Body} is not a valid prop.");
                if (request.Summon is not (0 or 1))
                    throw new InvalidDataException($"Summon {request.Summon} is not a prop slot.");
                var group = "prop-" + Guid.NewGuid().ToString("N")[..12];
                var events = ImmutableArray.CreateBuilder<TimelineEvent>();
                // A prop on a gear prop slot lasts the whole clip from frame 0 (see GearPropRows.Whole, which every build applies again).
                var slotProp = prop.Source?.Slot != null;
                var start = slotProp ? 0 : request.Start;
                var length = slotProp && request.ClipLength > 0 ? request.ClipLength : Length(PropLength);
                events.Add(Event("C173", start, 0, SyncEffect, new() { [TimelineEffectCheck.LoopField] = 1 }, group));
                // A prop on a gear prop slot rides the slot's In use state (State_2, schema value 3), whose bone its clip is baked against.
                var state = slotProp ? 3 : 0;
                events.Add(Event("C198", start, length, "",
                    new() { ["Model"] = prop.Model, ["Body"] = prop.Body, ["Variant"] = prop.Variant, ["SummonId"] = request.Summon, ["AtchState"] = state },
                    group) with { Source = prop.Source });
                if (prop.WeaponTimeline is { } timeline)
                {
                    var animated = Math.Min(start + AnimationDelay, TimelineDocument.MaxFrames);
                    // The animation plays on the prop's own summon: target 2 for summon 0, 3 for summon 1.
                    events.Add(Event("C031", animated, 1, "", new() { ["WeaponTimeline"] = timeline, ["TargetType"] = 2 + request.Summon }, group));
                    events.Add(Event("C094", start, AnimationDelay, "", new() { ["StartVisibility"] = 0, ["EndVisibility"] = 0 }, group));
                    events.Add(Event("C094", animated, 7, "", new() { ["StartVisibility"] = 0, ["EndVisibility"] = 1 }, group));
                }
                // The fade-out ends with the prop; the hold keeps it hidden to the clip's end, at least a frame. A prop
                // that lasts to the clip's end gets neither: a fade-out there hides it for good once the clip loops.
                var end = Math.Min(start + length, TimelineDocument.MaxFrames);
                if (request.ClipLength <= 0 || end < request.ClipLength)
                {
                    var fading = Math.Max(start, end - FadeOutFrames);
                    events.Add(Event("C094", fading, Math.Max(1, end - fading), "", new() { ["StartVisibility"] = 1, ["EndVisibility"] = 0 }, group));
                    events.Add(Event("C094", end, Math.Clamp(request.ClipLength - end, 1, TimelineDocument.MaxFrames), "",
                        new() { ["StartVisibility"] = 0, ["EndVisibility"] = 0 }, group));
                }
                return events.ToImmutable();
            default:
                throw new InvalidDataException($"Cannot add {request.Kind}.");
        }
    }

    /// <summary>
    /// The summon slot a prop added at <paramref name="start"/> for <paramref name="duration"/> frames (0: the
    /// default <see cref="PropLength"/>) gets: the first one no summon in <paramref name="doc"/> holds over that span
    /// (a C198 on its slot, or a C043 given a model, always slot 0), else 0. Two props on one slot at once show only
    /// the later one (Toast and Read, seen in game 2026-10-29).
    /// </summary>
    public static int FreeSummon(TimelineDocument doc, int start, int duration = 0)
    {
        var end = start + (duration > 0 ? duration : PropLength);
        if (doc.Length > start)
            end = Math.Min(end, doc.Length);
        bool Busy(int slot) => !doc.Events.IsDefault && doc.Events.Any(e =>
            e.Values != null && e.Values.GetValueOrDefault("Model") > 0 &&
            (e.Magic == "C198" && (int)e.Values.GetValueOrDefault("SummonId") == slot || e.Magic == "C043" && slot == 0) &&
            e.Start < end && (e.Duration <= 0 ? doc.Length : e.Start + e.Duration) > start);
        return Busy(0) && !Busy(1) ? 1 : 0;
    }

    /// <summary>
    /// Adds an entry for an added event with the bytes its fields do not cover: C010's
    /// animation range, C031's summon target, C094's summon filter, C173's sync settings; a C014
    /// gets its on flag, attach state and object from its values.
    /// The caller then writes the event's start, duration, path and values over it.
    /// </summary>
    internal static short AddTo(TmbFile file, TimelineEvent e)
    {
        if (!CanCreate(e.Magic)) throw new InvalidDataException($"Cannot add {TmbEntrySchema.Get(e.Magic).Name} entries.");
        var bytes = new byte[TmbEntrySchema.Get(e.Magic).Size];
        var span = bytes.AsSpan();
        switch (e.Magic)
        {
            case "C010":
                // Time control plays the face's range over the duration: 0 to 1 holds a pose. Without
                // it the motion plays at its own pace, which vanilla writes as 0 to its length.
                var timed = e.Values.GetValueOrDefault(TmbEntrySchema.TimeControlField) != 0;
                BinaryPrimitives.WriteSingleLittleEndian(span[28..], timed ? 1 : e.Duration);
                break;
            case "C031":
                BinaryPrimitives.WriteInt16LittleEndian(span[22..], 2);
                break;
            case "C173":
                BinaryPrimitives.WriteInt32LittleEndian(span[12..], 1);
                BinaryPrimitives.WriteInt16LittleEndian(span[26..], -1);
                BinaryPrimitives.WriteInt32LittleEndian(span[28..], 1);
                BinaryPrimitives.WriteInt32LittleEndian(span[32..], 1);
                break;
            case "C014":
                BinaryPrimitives.WriteInt32LittleEndian(span[12..], (int)e.Values.GetValueOrDefault("Enabled", 1));
                BinaryPrimitives.WriteInt32LittleEndian(span[20..], (int)e.Values.GetValueOrDefault("ObjectPosition"));
                BinaryPrimitives.WriteInt32LittleEndian(span[24..], (int)e.Values.GetValueOrDefault("ObjectControl", 2));
                break;
        }
        var id = file.AddEntry(e.Magic, bytes);
        if (e.Magic == "C094") file.SetBlock(id, 28, SummonFilter);
        return id;
    }

    /// <summary>A new event of <paramref name="magic"/>, keyed "" until the editor gives it a key.</summary>
    internal static TimelineEvent Event(string magic, int start, int duration, string path, Dictionary<string, double> values, string? group = null)
    {
        var kind = TmbEntrySchema.Get(magic);
        var (lane, access, reason) = TmbEntrySchema.Classify(magic, path);
        return new TimelineEvent("", magic, lane, start, kind.HasDuration ? duration : 0, access == TimelineAccess.Editable && kind.HasDuration,
            path, access, reason, false, values.ToImmutableDictionary(), group);
    }

    private static Dictionary<string, double> EffectDefaults() => new()
    {
        ["Bind1.Origin"] = 1, ["Bind1.Type"] = 0, ["Bind1.Id"] = -1, ["Bind2.Origin"] = 2, ["Bind2.Type"] = 0, ["Bind2.Id"] = -1,
        ["Scale.X"] = 1, ["Scale.Y"] = 1, ["Scale.Z"] = 1, ["Rotation.X"] = 0, ["Rotation.Y"] = 0, ["Rotation.Z"] = 0,
        ["Position.X"] = 0, ["Position.Y"] = 0, ["Position.Z"] = 0, ["Color.R"] = 1, ["Color.G"] = 1, ["Color.B"] = 1, ["Color.A"] = 1,
        ["Visibility"] = 3,
    };

    private static void RequirePath(string path, string extension)
    {
        if (path.Length is 0 or >= 256 || path.Any(c => c is < '!' or > '~' or '\\') || path.StartsWith('/') ||
            !path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"'{path}' is not a {extension} game path.");
    }

    private static bool IsMotion(string name) => name.Length is > 0 and < 64 &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
}
