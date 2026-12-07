using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Services;

namespace InstantEdit.Services.ItemEffects;

/// <summary>
/// A gear slot the item effect editor works on, in the order of the character's drawn equipment models; the names are Penumbra's
/// equip slot names in meta.json. Weapons aren't offered (out of scope).
/// </summary>
internal enum ItemEffectSlot { Head, Body, Hands, Legs, Feet, Ears, Neck, Wrists, RFinger, LFinger }

/// <summary>One gear model: its set and slot. Every variant (colour version) of it shares the set's effect folder.</summary>
internal sealed record ItemEffectTarget(ushort Set, ItemEffectSlot Slot)
{
    private static readonly Regex ModelPath = new(@"^chara/(equipment|accessory)/(e|a)(\d{4})/model/c\d{4}\2\3_(met|top|glv|dwn|sho|ear|nek|wrs|rir|ril)\.mdl$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public bool IsAccessory => Slot >= ItemEffectSlot.Ears;

    /// <summary>The slot's name for the user.</summary>
    public string SlotLabel => Slot switch
    {
        ItemEffectSlot.RFinger => "Right ring", ItemEffectSlot.LFinger => "Left ring", _ => Slot.ToString(),
    };

    /// <summary>The slot's entry index in each IMC row (head 0 to feet 4; ears 0 to left ring 4).</summary>
    public int Part => Slot switch
    {
        ItemEffectSlot.Head => 0, ItemEffectSlot.Body => 1, ItemEffectSlot.Hands => 2, ItemEffectSlot.Legs => 3, ItemEffectSlot.Feet => 4,
        ItemEffectSlot.Ears => 0, ItemEffectSlot.Neck => 1, ItemEffectSlot.Wrists => 2, ItemEffectSlot.RFinger => 3, ItemEffectSlot.LFinger => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(Slot)),
    };

    /// <summary>Penumbra's equip slot value for the slot's IMC edits.</summary>
    public byte EquipSlot => Slot switch
    {
        ItemEffectSlot.Head => 3, ItemEffectSlot.Body => 4, ItemEffectSlot.Hands => 5, ItemEffectSlot.Legs => 7, ItemEffectSlot.Feet => 8,
        ItemEffectSlot.Ears => 9, ItemEffectSlot.Neck => 10, ItemEffectSlot.Wrists => 11, ItemEffectSlot.RFinger => 12, ItemEffectSlot.LFinger => 14,
        _ => throw new ArgumentOutOfRangeException(nameof(Slot)),
    };

    /// <summary>Whether the slot's IMC sound is offered: only Body's was measured to change a sound (2026-12-01).</summary>
    public bool HasSound => Slot == ItemEffectSlot.Body;

    private string Folder => IsAccessory ? $"chara/accessory/a{Set:D4}" : $"chara/equipment/e{Set:D4}";

    /// <summary>The set's IMC file.</summary>
    public string ImcPath => $"{Folder}/{(IsAccessory ? 'a' : 'e')}{Set:D4}.imc";

    /// <summary>The effect file an IMC effect id <paramref name="id"/> loads for this set.</summary>
    public string EffectPath(byte id) => $"{Folder}/vfx/eff/{(IsAccessory ? "va" : "ve")}{id:D4}.avfx";

    /// <summary>The target a gear model's game path names; null for any other file or a weapon.</summary>
    public static ItemEffectTarget? FromModel(string gamePath)
    {
        var match = ModelPath.Match(gamePath.Replace('\\', '/'));
        if (!match.Success || !ushort.TryParse(match.Groups[3].Value, out var set))
            return null;
        ItemEffectSlot slot = match.Groups[4].Value.ToLowerInvariant() switch
        {
            "met" => ItemEffectSlot.Head, "top" => ItemEffectSlot.Body, "glv" => ItemEffectSlot.Hands, "dwn" => ItemEffectSlot.Legs,
            "sho" => ItemEffectSlot.Feet, "ear" => ItemEffectSlot.Ears, "nek" => ItemEffectSlot.Neck, "wrs" => ItemEffectSlot.Wrists,
            "rir" => ItemEffectSlot.RFinger, _ => ItemEffectSlot.LFinger,
        };
        var target = new ItemEffectTarget(set, slot);
        return target.IsAccessory == match.Groups[2].Value.Equals("a", StringComparison.OrdinalIgnoreCase) ? target : null;
    }
}

/// <summary>One IMC entry of the target slot: a variant (0 is the default row) and its fields.</summary>
internal sealed record ItemEffectRow(byte Variant, ImcEntry Entry);

/// <summary>
/// What the target's IMC says now: the slot's entry for every variant, and the effect ids the set's other slots use
/// (they share the set's effect folder, so an id one of them uses can't be given another file).
/// </summary>
internal sealed record ItemEffectRows(ItemEffectTarget Target, IReadOnlyList<ItemEffectRow> Rows, IReadOnlySet<byte> OtherIds)
{
    /// <summary>The effect ids the slot's rows use now, lowest first.</summary>
    public IReadOnlyList<byte> Ids => [.. Rows.Select(r => r.Entry.VfxId).Where(id => id != 0).Distinct().Order()];

    /// <summary>The sound the slot's rows use, when they all use one.</summary>
    public byte? Sound => Rows.Select(r => r.Entry.SoundId).Distinct().ToList() is [var only] ? only : null;

    /// <summary>
    /// The rows of <paramref name="target"/> in the IMC file <paramref name="imc"/>, with <paramref name="overrides"/> (IMC edits
    /// from the collection or the mod, in Penumbra's meta.json form) written over them in order. An edit for a variant past the
    /// file's adds that row. Null when the file can't be read.
    /// </summary>
    public static ItemEffectRows? From(ItemEffectTarget target, byte[] imc, IEnumerable<JsonNode?> overrides)
    {
        if (ImcReader.Parse(imc) is not { } data || target.Part >= data.PartCount)
            return null;
        var parts = Enumerable.Range(0, data.PartCount).ToDictionary(p => p, p => new SortedDictionary<int, ImcEntry>());
        for (var variant = 0; variant <= data.VariantCount; variant++)
            for (var part = 0; part < data.PartCount; part++)
                if (data.Entry(part, variant) is { } entry)
                    parts[part][variant] = entry;
        foreach (var node in overrides)
            if (Override(node, target) is { } edit && edit.Part < data.PartCount)
                parts[edit.Part][edit.Variant] = edit.Entry;
        var rows = parts[target.Part].Select(p => new ItemEffectRow((byte)p.Key, p.Value)).ToList();
        var others = parts.Where(p => p.Key != target.Part).SelectMany(p => p.Value.Values).Select(e => e.VfxId).Where(id => id != 0).ToHashSet();
        return new ItemEffectRows(target, rows, others);
    }

    /// <summary>An IMC edit of the target's set and kind (equipment or accessory): its part, variant and entry; null for any other.</summary>
    private static (int Part, byte Variant, ImcEntry Entry)? Override(JsonNode? node, ItemEffectTarget target)
    {
        try
        {
            if (node?["Type"]?.GetValue<string>() != "Imc" || node["Manipulation"] is not JsonObject m)
                return null;
            var kind = m["ObjectType"]?.GetValue<string>();
            if (kind != (target.IsAccessory ? "Accessory" : "Equipment") || Number(m["PrimaryId"]) != target.Set)
                return null;
            var part = m["EquipSlot"]?.GetValue<string>() switch
            {
                "Head" or "Ears" => 0, "Body" or "Neck" => 1, "Hands" or "Wrists" => 2, "Legs" or "RFinger" => 3, "Feet" or "LFinger" => 4,
                _ => -1,
            };
            var variant = Number(m["Variant"]);
            if (part < 0 || variant is < 0 or > byte.MaxValue || m["Entry"] is not JsonObject e)
                return null;
            var sound = Number(e["SoundId"]);
            return (part, (byte)variant, new ImcEntry((byte)Number(e["MaterialId"]), (byte)Number(e["DecalId"]),
                (ushort)(Number(e["AttributeMask"]) & 0x3FF), (byte)((sound > 0x3F ? sound >> 10 : sound) & 0x3F),
                (byte)Number(e["VfxId"]), (byte)Number(e["MaterialAnimationId"])));
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static int Number(JsonNode? node) => node is JsonValue value
        ? value.TryGetValue<int>(out var number) ? number : value.TryGetValue<string>(out var text) && int.TryParse(text, out var parsed) ? parsed : 0
        : 0;
}

/// <summary>
/// The editor's change to an item: <paramref name="Effect"/> the effect file to use (null keeps the item's effect as it is,
/// unless <paramref name="Remove"/>), <paramref name="Files"/> other files the effect needs (a library effect's textures and
/// sounds, by game path), and <paramref name="Sound"/> a new IMC sound (Body only; null keeps it). <paramref name="Own"/> is the
/// effect id <paramref name="Effect"/> was made from when it is the item's own effect edited (moved, re-attached): only the rows
/// using that id change then, since the item's other variants may show other effects. Null for a new effect, which every row gets.
/// </summary>
internal sealed record ItemEffectChange(byte[]? Effect, bool Remove, IReadOnlyDictionary<string, byte[]> Files, byte? Sound, byte? Own = null);

/// <summary>
/// A sound picked for an item's effect: the label shown, the game path the effect plays it from, and its file when the game lacks
/// it (null for a game sound).
/// </summary>
internal sealed record ItemEffectSound(string Label, string GamePath, byte[]? File);

/// <summary>What a change writes: an IMC edit per variant row of the slot, and the files by game path.</summary>
internal sealed record ItemEffectWrite(byte VfxId, IReadOnlyList<ImcManipulation> Imc, IReadOnlyDictionary<string, byte[]> Files)
{
    public bool IsEmpty => Imc.Count == 0 && Files.Count == 0;
}

/// <summary>Turns an item's rows and the editor's change into the IMC edits and files that make it.</summary>
internal static class ItemEffectPlan
{
    /// <summary>
    /// The effect id the item's new effect goes under: an id the slot already uses alone (lowest first), else the lowest id no
    /// other slot of the set uses. The set's slots share one effect folder, so a file under another slot's id would change it too.
    /// </summary>
    public static byte Id(ItemEffectRows rows)
    {
        foreach (var id in rows.Ids)
            if (!rows.OtherIds.Contains(id))
                return id;
        for (var id = 1; id <= byte.MaxValue; id++)
            if (!rows.OtherIds.Contains((byte)id))
                return (byte)id;
        throw new InvalidDataException("This set has no free effect number.");
    }

    /// <summary>
    /// The movement sound a Body IMC sound id plays: 0 is sound/foot/dev/6999.scd, any other n is 6993 + n (measured for 1, 2 and 5
    /// on 2026-12-01; the others follow the same steps).
    /// </summary>
    public static string SoundPath(byte sound) => $"sound/foot/dev/{(sound == 0 ? 6999 : 6993 + sound)}.scd";

    /// <summary>
    /// The edits for <paramref name="change"/>: the slot's variant rows get the new effect id (0 when removed; for the item's own
    /// effect edited, only the rows using it) and the new sound, their other fields as they are. A change that keeps both writes no
    /// IMC edit. The item's own effect keeps its id unless another slot shares it; then it moves to an id nothing of the set uses.
    /// With <paramref name="under"/>, the rows the place it is saved into gives the item, every field the change doesn't set comes
    /// from there instead (so a save doesn't fix the material or attribute choices other mods or options made); a variant it lacks
    /// keeps <paramref name="rows"/>' entry.
    /// </summary>
    public static ItemEffectWrite Write(ItemEffectRows rows, ItemEffectChange change, ItemEffectRows? under = null)
    {
        var places = under?.Rows.ToDictionary(row => row.Variant, row => row.Entry);
        var target = rows.Target;
        byte? vfx = change.Remove ? (byte)0
            : change.Effect == null ? null
            : change.Own is { } own and > 0 ? rows.OtherIds.Contains(own) ? Free(rows) : own
            : Id(rows);
        var edited = change.Effect != null && change.Own is { } from and > 0 ? from : (byte?)null;
        byte? sound = target.HasSound ? change.Sound : null;
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (change.Effect != null && vfx is byte id && id > 0)
        {
            foreach (var (path, bytes) in change.Files)
                files[path] = bytes;
            files[target.EffectPath(id)] = change.Effect;
        }
        var imc = new List<ImcManipulation>();
        foreach (var (variant, entry) in rows.Rows)
        {
            var effect = edited == null || entry.VfxId == edited ? vfx : null;
            if (effect == null && sound == null)
                continue;
            var place = places != null && places.TryGetValue(variant, out var found) ? found : entry;
            imc.Add(ImcManipulation.Gear(target.Set, variant, target.IsAccessory, target.EquipSlot, place.MaterialId, place.DecalId,
                place.AttributeMask, sound ?? place.SoundId, effect ?? place.VfxId, place.MaterialAnimationId));
        }
        return new ItemEffectWrite(vfx ?? 0, imc, files);
    }

    /// <summary>The lowest effect id neither the slot nor the set's other slots use.</summary>
    private static byte Free(ItemEffectRows rows)
    {
        for (var id = 1; id <= byte.MaxValue; id++)
            if (!rows.OtherIds.Contains((byte)id) && !rows.Ids.Contains((byte)id))
                return (byte)id;
        throw new InvalidDataException("This set has no free effect number.");
    }

}
