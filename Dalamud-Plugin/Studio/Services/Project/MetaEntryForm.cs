using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Check;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Project;

internal enum MetaFieldKind
{
    /// <summary>One of <see cref="MetaField.Choices"/>.</summary>
    Choice,
    Whole,
    Decimal,
    Text,
    Tick,
    /// <summary>Bits of a number, each with a tick of its own (<see cref="MetaField.Flags"/>).</summary>
    Flags,
}

internal sealed record MetaChoice(string Value, string Label);

/// <summary>One field of a metadata entry as the form shows it. <see cref="Path"/> is where it sits in the entry ("SetId", "Entry.Bone").</summary>
internal sealed record MetaField(string Path, string Label, MetaFieldKind Kind)
{
    public IReadOnlyList<MetaChoice> Choices { get; init; } = [];
    public IReadOnlyList<EqpFlag> Flags { get; init; } = [];
    public long Max { get; init; } = ushort.MaxValue;
    public string? Help { get; init; }

    /// <summary>Left out of the entry when it holds this: Penumbra takes a missing field as it.</summary>
    public string? Missing { get; init; }
}

internal sealed record MetaKind(MetaType Type, string Label, string Help);

/// <summary>
/// Penumbra's ten kinds of metadata entry (manipulations) as forms: the fields each has, how they are read and set in
/// its JSON, a new one of each, and what one says in a few words.
/// </summary>
internal static class MetaEntryForm
{
    public static readonly IReadOnlyList<MetaKind> Kinds =
    [
        new(MetaType.Eqp,       "What a piece hides (EQP)",      "Which other gear a piece hides or shows."),
        new(MetaType.Eqdp,      "Race models (EQDP)",            "Whether a race loads its own model and material for a piece."),
        new(MetaType.Imc,       "Item variant (IMC)",            "An item variant's material folder, parts, glow and sound."),
        new(MetaType.Est,       "Extra skeleton (EST)",          "The extra skeleton a hairstyle, face, hat or top uses."),
        new(MetaType.Gmp,       "Visor (GMP)",                   "How a helmet's visor opens."),
        new(MetaType.Rsp,       "Body size (RSP)",               "A clan's size limits."),
        new(MetaType.GlobalEqp, "Always show or hide",           "Keeps jewellery, hats, horns or ears shown or hidden."),
        new(MetaType.Atch,      "Weapon position (ATCH)",        "Where a weapon or prop sits on a race."),
        new(MetaType.Shp,       "Shape key (SHP)",               "Turns on a model's shpx_ shape key."),
        new(MetaType.Atr,       "Attribute (ATR)",               "Turns a model's atrx_ attribute on or off."),
    ];

    public static string LabelOf(MetaType type) => Kinds.FirstOrDefault(k => k.Type == type)?.Label ?? "Metadata";

    private static readonly IReadOnlyList<MetaChoice> Slots = SlotInfo.AllSlots.Select(SlotChoice).ToArray();
    private static readonly IReadOnlyList<MetaChoice> EqpSlots = SlotInfo.AllSlots.Where(EqpInfo.HasEntry).Select(SlotChoice).ToArray();
    private static readonly IReadOnlyList<MetaChoice> Accessories = SlotInfo.AllSlots.Where(SlotInfo.IsAccessory).Select(SlotChoice).ToArray();
    private static readonly IReadOnlyList<MetaChoice> Genders = [new("Male", "Male"), new("Female", "Female")];
    private static readonly IReadOnlyList<MetaChoice> Races = RaceInfo.RaceDisplayName.Select(r => new MetaChoice(r.Key.ToString(), r.Value)).ToArray();
    private static readonly IReadOnlyList<MetaChoice> EstSlots = [new("Hair", "Hair"), new("Face", "Face"), new("Head", "Head gear"), new("Body", "Body gear")];

    private static readonly IReadOnlyList<MetaChoice> Clans =
    [
        new("Midlander", "Midlander"), new("Highlander", "Highlander"), new("Wildwood", "Wildwood"), new("Duskwight", "Duskwight"),
        new("Plainsfolk", "Plainsfolk"), new("Dunesfolk", "Dunesfolk"), new("SeekerOfTheSun", "Seeker of the Sun"),
        new("KeeperOfTheMoon", "Keeper of the Moon"), new("Seawolf", "Sea Wolf"), new("Hellsguard", "Hellsguard"), new("Raen", "Raen"),
        new("Xaela", "Xaela"), new("Helion", "Helions"), new("Lost", "The Lost"), new("Rava", "Rava"), new("Veena", "Veena"),
    ];

    private static readonly IReadOnlyList<MetaChoice> Sizes =
    [
        new("MaleMinSize", "Male height, smallest"), new("MaleMaxSize", "Male height, tallest"),
        new("MaleMinTail", "Male tail, shortest"), new("MaleMaxTail", "Male tail, longest"),
        new("FemaleMinSize", "Female height, smallest"), new("FemaleMaxSize", "Female height, tallest"),
        new("FemaleMinTail", "Female tail, shortest"), new("FemaleMaxTail", "Female tail, longest"),
        new("BustMinX", "Bust X, smallest"), new("BustMinY", "Bust Y, smallest"), new("BustMinZ", "Bust Z, smallest"),
        new("BustMaxX", "Bust X, largest"), new("BustMaxY", "Bust Y, largest"), new("BustMaxZ", "Bust Z, largest"),
    ];

    private static readonly IReadOnlyList<MetaChoice> Always =
    [
        new("DoNotHideEarrings", "Always show these earrings"), new("DoNotHideNecklace", "Always show this necklace"),
        new("DoNotHideBracelets", "Always show these bracelets"), new("DoNotHideRingR", "Always show this right ring"),
        new("DoNotHideRingL", "Always show this left ring"), new("DoNotHideHrothgarHats", "Always show hats on Hrothgar"),
        new("DoNotHideVieraHats", "Always show hats on Viera"), new("HideHorns", "Always hide Au Ra horns"),
        new("HideVieraEars", "Always hide Viera ears"), new("HideMiqoteEars", "Always hide Miqo'te ears"),
    ];

    private static readonly IReadOnlyList<MetaChoice> HumanSlots =
    [
        new("Unknown", "Any"), new("Head", "Head"), new("Body", "Body"), new("Hands", "Hands"), new("Legs", "Legs"), new("Feet", "Feet"),
        new("Ears", "Earring"), new("Neck", "Neck"), new("Wrists", "Wrists"), new("RFinger", "Ring Right"), new("LFinger", "Ring Left"),
        new("Hair", "Hair"), new("Face", "Face"), new("Ear", "Viera ears"), new("Glasses", "Glasses"),
    ];

    private static readonly IReadOnlyList<MetaChoice> RaceConditions =
        [new("0", "Any"), .. RaceInfo.AllRaces.Select(r => new MetaChoice(RaceInfo.Code(r).ToString(CultureInfo.InvariantCulture), r.DisplayName))];

    private static readonly IReadOnlyList<MetaChoice> Connectors =
        [new("None", "Always"), new("Wrists", "Where top and gloves both have it"), new("Waist", "Where top and legs both have it"), new("Ankles", "Where legs and shoes both have it")];

    private static readonly IReadOnlyList<MetaChoice> ModelKinds =
        [new("Equipment", "Gear"), new("Accessory", "Accessory"), new("Weapon", "Weapon"), new("Monster", "Monster"), new("DemiHuman", "Demihuman")];

    private static readonly IReadOnlyList<EqpFlag> Parts =
        Enumerable.Range(0, 10).Select(i => new EqpFlag(1ul << i, ((char)('A' + i)).ToString(), $"Parts tagged with a variant attribute ending in _{(char)('a' + i)}.")).ToArray();

    private static MetaChoice SlotChoice(EquipSlot slot) => new(SlotInfo.LabelMap[slot], SlotInfo.DisplayLabelMap[slot]);

    public static MetaType TypeOf(JObject entry) => Enum.TryParse<MetaType>(entry.Value<string>("Type"), true, out var type) ? type : MetaType.Unknown;

    private static JObject Body(JObject entry) => entry["Manipulation"] as JObject ?? new JObject();

    /// <summary>Whether the form can show and change an entry: one Penumbra reads.</summary>
    public static bool CanEdit(JObject entry) => MetaManipulations.PenumbraKey(entry) != null;

    /// <summary>A new entry of a kind, one Penumbra reads as it is (an shape key or attribute still needs its name).</summary>
    public static JObject New(MetaType type)
    {
        var body = type switch
        {
            MetaType.Eqp       => new JObject { ["Entry"] = 0L, ["SetId"] = 1L, ["Slot"] = "Body" },
            MetaType.Eqdp      => new JObject { ["Entry"] = 0L, ["Gender"] = "Female", ["Race"] = "Midlander", ["SetId"] = 1L, ["Slot"] = "Body" },
            MetaType.Est       => new JObject { ["Entry"] = 1L, ["Gender"] = "Female", ["Race"] = "Midlander", ["SetId"] = 1L, ["Slot"] = "Hair" },
            MetaType.Gmp       => new JObject
            {
                ["Entry"] = new JObject
                {
                    ["Enabled"] = true, ["Animated"] = true, ["RotationA"] = 0L, ["RotationB"] = 0L, ["RotationC"] = 0L, ["UnknownA"] = 0L, ["UnknownB"] = 0L,
                },
                ["SetId"] = 1L,
            },
            MetaType.Rsp       => new JObject { ["Entry"] = 1.0, ["SubRace"] = "Midlander", ["Attribute"] = "FemaleMinSize" },
            MetaType.GlobalEqp => new JObject { ["Type"] = "DoNotHideVieraHats" },
            MetaType.Imc       => new JObject
            {
                ["Entry"] = new JObject
                {
                    ["MaterialId"] = 1L, ["DecalId"] = 0L, ["VfxId"] = 0L, ["MaterialAnimationId"] = 0L, ["AttributeMask"] = 1023L, ["SoundId"] = 0L,
                },
                ["ObjectType"] = "Equipment", ["PrimaryId"] = 1L, ["SecondaryId"] = 0L, ["Variant"] = 1L, ["EquipSlot"] = "Body", ["BodySlot"] = "Unknown",
            },
            MetaType.Atch      => new JObject
            {
                ["Entry"] = new JObject
                {
                    ["Bone"] = "n_hte_r", ["Scale"] = 1.0, ["OffsetX"] = 0.0, ["OffsetY"] = 0.0, ["OffsetZ"] = 0.0, ["RotationX"] = 0.0, ["RotationY"] = 0.0, ["RotationZ"] = 0.0,
                },
                ["Gender"] = "Female", ["Race"] = "Midlander", ["Type"] = "swd", ["Index"] = 0L,
            },
            MetaType.Shp       => new JObject { ["Entry"] = true, ["Shape"] = "shpx_" },
            MetaType.Atr       => new JObject { ["Entry"] = false, ["Attribute"] = "atrx_" },
            _                  => throw new ArgumentOutOfRangeException(nameof(type), type, "Not a kind of metadata entry."),
        };
        return new JObject { ["Type"] = type.ToString(), ["Manipulation"] = body };
    }

    /// <summary>The fields of an entry as it stands: some depend on others (a slot's EQP flags, a weapon's body).</summary>
    public static IReadOnlyList<MetaField> Fields(JObject entry)
    {
        var slot = Get(entry, "Slot");
        var gear = new MetaField("SetId", "Set", MetaFieldKind.Whole) { Help = "The number in the model's file name, 6012 for e6012." };
        MetaField[] race = [new("Race", "Race", MetaFieldKind.Choice) { Choices = Races }, new("Gender", "Gender", MetaFieldKind.Choice) { Choices = Genders }];
        MetaField Number(string path, string label, long max, string? help = null) => new(path, label, MetaFieldKind.Whole) { Max = max, Help = help };
        MetaField Real(string path, string label) => new(path, label, MetaFieldKind.Decimal);
        switch (TypeOf(entry))
        {
            case MetaType.Eqp:
                return
                [
                    new("Slot", "Slot", MetaFieldKind.Choice) { Choices = EqpSlots }, gear,
                    new("Entry", "Flags", MetaFieldKind.Flags) { Flags = SlotInfo.TryFromPenumbra(slot, out var eqp) ? EqpInfo.Flags(eqp) : [] },
                ];
            case MetaType.Eqdp:
                int shift = SlotInfo.TryFromPenumbra(slot, out var eqdp) ? SlotInfo.EqdpShift(eqdp) : 0;
                return
                [
                    new("Slot", "Slot", MetaFieldKind.Choice) { Choices = Slots }, gear, .. race,
                    new("Entry", "Uses its own", MetaFieldKind.Flags)
                    {
                        Flags = [new(2ul << shift, "Model", "Off: this race wears another race's model."), new(1ul << shift, "Material", "Off: this race uses the shared material.")],
                    },
                ];
            case MetaType.Est:
                return
                [
                    new("Slot", "For", MetaFieldKind.Choice) { Choices = EstSlots },
                    slot is "Hair" or "Face" ? gear with { Label = slot } : gear, .. race,
                    Number("Entry", "Skeleton", ushort.MaxValue, "The extra skeleton's number. 0 for none."),
                ];
            case MetaType.Gmp:
                return
                [
                    gear, new("Entry.Enabled", "Visor", MetaFieldKind.Tick), new("Entry.Animated", "Animated", MetaFieldKind.Tick),
                    Number("Entry.RotationA", "Rotation A", 1023), Number("Entry.RotationB", "Rotation B", 1023), Number("Entry.RotationC", "Rotation C", 1023),
                    Number("Entry.UnknownA", "Unknown A", 15), Number("Entry.UnknownB", "Unknown B", 15),
                ];
            case MetaType.Rsp:
                return
                [
                    new("SubRace", "Clan", MetaFieldKind.Choice) { Choices = Clans }, new("Attribute", "Size", MetaFieldKind.Choice) { Choices = Sizes }, Real("Entry", "Value"),
                ];
            case MetaType.GlobalEqp:
                var what = new MetaField("Type", "What", MetaFieldKind.Choice) { Choices = Always };
                return ForOneItem(Get(entry, "Type")) ? [what, gear with { Path = "Condition" }] : [what];
            case MetaType.Imc:
                var kind = Get(entry, "ObjectType");
                var head = new List<MetaField> { new("ObjectType", "Model", MetaFieldKind.Choice) { Choices = ModelKinds } };
                if (kind is "Weapon" or "Monster")
                    head.AddRange([Number("PrimaryId", "Model number", ushort.MaxValue), Number("SecondaryId", "Body", ushort.MaxValue)]);
                else
                {
                    if (kind == "DemiHuman")
                        head.Add(Number("SecondaryId", "Equipment", ushort.MaxValue));
                    head.Insert(1, gear with { Path = "PrimaryId", Label = kind == "DemiHuman" ? "Model number" : "Set" });
                    head.Insert(1, new("EquipSlot", "Slot", MetaFieldKind.Choice)
                    {
                        Choices = kind == "Accessory" ? Accessories : kind == "Equipment" ? EqpSlots : Slots,
                    });
                }
                return
                [
                    .. head, Number("Variant", "Variant", byte.MaxValue, "The item's colour variant, from 1."),
                    Number("Entry.MaterialId", "Material folder", byte.MaxValue, "1 for v0001."),
                    new("Entry.AttributeMask", "Parts shown", MetaFieldKind.Flags) { Flags = Parts },
                    Number("Entry.VfxId", "Glow", byte.MaxValue), Number("Entry.DecalId", "Decal", byte.MaxValue),
                    Number("Entry.MaterialAnimationId", "Material animation", byte.MaxValue), Number("Entry.SoundId", "Sound", 63),
                ];
            case MetaType.Atch:
                return
                [
                    .. race, new("Type", "Attach point", MetaFieldKind.Text) { Max = 4, Help = "Penumbra's code for the weapon or prop, swd for a sword." },
                    Number("Index", "State", ushort.MaxValue - 1, "0 is usually drawn, 1 sheathed."),
                    new("Entry.Bone", "Bone", MetaFieldKind.Text) { Max = 34 }, Real("Entry.Scale", "Scale"),
                    Real("Entry.OffsetX", "Offset X"), Real("Entry.OffsetY", "Offset Y"), Real("Entry.OffsetZ", "Offset Z"),
                    Real("Entry.RotationX", "Rotation X"), Real("Entry.RotationY", "Rotation Y"), Real("Entry.RotationZ", "Rotation Z"),
                ];
            case MetaType.Shp:
            case MetaType.Atr:
                bool shape = TypeOf(entry) == MetaType.Shp;
                var fields = new List<MetaField>
                {
                    shape
                        ? new("Shape", "Shape key", MetaFieldKind.Text) { Max = 30, Help = "Its full name, starting with shpx_." }
                        : new("Attribute", "Attribute", MetaFieldKind.Text) { Max = 30, Help = "Its full name, starting with atrx_." },
                    new("Entry", "On", MetaFieldKind.Tick),
                    new("Slot", "Slot", MetaFieldKind.Choice) { Choices = HumanSlots, Missing = "Unknown" },
                };
                if (body(entry, "Slot") != null)
                    fields.Add(new("Id", "Set", MetaFieldKind.Text) { Max = 5, Missing = string.Empty, Help = "Empty: any model in that slot." });
                fields.Add(new("GenderRaceCondition", "Race", MetaFieldKind.Choice) { Choices = RaceConditions, Missing = "0" });
                if (shape)
                    fields.Add(new("ConnectorCondition", "Turned on", MetaFieldKind.Choice) { Choices = Connectors, Missing = "None" });
                return fields;
            default:
                return [];
        }

        static JToken? body(JObject entry, string name) => Body(entry)[name];
    }

    /// <summary>The "always show" kinds that are about one accessory's set rather than a race.</summary>
    private static bool ForOneItem(string type) => type.StartsWith("DoNotHide", StringComparison.Ordinal) && !type.EndsWith("Hats", StringComparison.Ordinal);

    private static (JObject? Holder, string Name) Locate(JObject entry, string path)
    {
        var body = Body(entry);
        return path.StartsWith("Entry.", StringComparison.Ordinal) ? (body["Entry"] as JObject, path[6..]) : (body, path);
    }

    /// <summary>A field's value as text; empty when the entry doesn't have it.</summary>
    public static string Get(JObject entry, string path)
    {
        var (holder, name) = Locate(entry, path);
        return holder?[name] is JValue { Value: { } value } ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty : string.Empty;
    }

    public static string Get(JObject entry, MetaField field)
    {
        var value = Get(entry, field.Path);
        if (value.Length == 0)
            return field.Missing ?? value;
        // Penumbra takes a name in any case of its letters.
        return field.Choices.FirstOrDefault(c => c.Value.Equals(value, StringComparison.OrdinalIgnoreCase))?.Value ?? value;
    }

    public static ulong Bits(JObject entry, MetaField field) => ulong.TryParse(Get(entry, field.Path), NumberStyles.None, CultureInfo.InvariantCulture, out var bits) ? bits : 0;

    public static void SetBits(JObject entry, MetaField field, ulong bits) => Put(entry, field.Path, Whole(bits));

    /// <summary>Sets a field from text. A number is cut to its range, and text that is no number changes nothing.</summary>
    public static void Set(JObject entry, MetaField field, string text)
    {
        if (field.Missing != null && text.Trim() == field.Missing)
        {
            var (holder, name) = Locate(entry, field.Path);
            holder?.Remove(name);
            if (field.Path == "Slot")
                holder?.Remove("Id");   // an id only counts with a slot
            return;
        }
        switch (field.Kind)
        {
            case MetaFieldKind.Tick:
                Put(entry, field.Path, bool.TryParse(text, out bool on) && on);
                break;
            case MetaFieldKind.Decimal:
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double real) && double.IsFinite(real))
                    Put(entry, field.Path, TypeOf(entry) == MetaType.Rsp ? Math.Clamp(real, 0.01, 512) : real);   // a body size, in the range Penumbra has
                break;
            case MetaFieldKind.Whole:
            case MetaFieldKind.Text when field.Path == "Id":
            case MetaFieldKind.Choice when field.Path == "GenderRaceCondition":
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long whole))
                    Put(entry, field.Path, Math.Clamp(whole, 0, field.Path == "Id" ? ushort.MaxValue : field.Max));
                break;
            default:
                Put(entry, field.Path, text.Trim());
                Follow(entry, field.Path, text);
                break;
        }
    }

    /// <summary>After a choice changed: what depended on the old one goes to what fits the new one.</summary>
    private static void Follow(JObject entry, string path, string value)
    {
        var body = Body(entry);
        switch (path)
        {
            case "Type" when TypeOf(entry) == MetaType.GlobalEqp:
                if (!ForOneItem(value))
                    body.Remove("Condition");
                else if (body["Condition"] == null)
                    body["Condition"] = 1L;
                break;
            case "ObjectType":
                bool bodied = value is "Weapon" or "Monster";
                var slot = Get(entry, "EquipSlot");
                bool accessory = SlotInfo.TryFromPenumbra(slot, out var was) && SlotInfo.IsAccessory(was);
                body["EquipSlot"]   = bodied ? "Unknown" : value == "Accessory" ? accessory ? slot : "Ears" : accessory || slot is "" or "Unknown" ? "Body" : slot;
                body["BodySlot"]    = bodied ? "Body" : "Unknown";
                body["SecondaryId"] = value is "Equipment" or "Accessory" ? 0L : Math.Max(1, body.Value<long?>("SecondaryId") ?? 1);
                break;
        }
    }

    /// <summary>Whether another choice in <paramref name="field"/> leaves the entry's value meaningless: EQP and EQDP keep each slot's flags at bits of their own.</summary>
    public static bool ValueGoesWith(JObject entry, MetaField field) => field.Path == "Slot" && TypeOf(entry) is MetaType.Eqp or MetaType.Eqdp;

    private static void Put(JObject entry, string path, JToken value)
    {
        var (holder, name) = Locate(entry, path);
        if (holder != null)
            holder[name] = value;
    }

    /// <summary>A number the way one read from meta.json is held: past a long's range as a big one.</summary>
    internal static JValue Whole(ulong value) => value <= long.MaxValue ? new JValue((long)value) : new JValue((object)new BigInteger(value));

    /// <summary>Where an entry's choice is among its field's choices, which are in the game's order; -1 when it is none of them.</summary>
    internal static int IndexOf(JObject entry, string path)
    {
        if (Fields(entry).FirstOrDefault(f => f.Path == path) is not { } field)
            return -1;
        var value = Get(entry, field);
        return field.Choices.ToList().FindIndex(c => c.Value == value);
    }

    // ── Picking an item ──────────────────────────────────────────────────────

    /// <summary>The gear slot whose items the entry can be about, for picking one by name; null when it isn't about gear.</summary>
    public static EquipSlot? ItemSlot(JObject entry)
    {
        var name = TypeOf(entry) switch
        {
            MetaType.Eqp or MetaType.Eqdp or MetaType.Atr or MetaType.Shp => Get(entry, "Slot"),
            MetaType.Est       => Get(entry, "Slot") is "Head" or "Body" ? Get(entry, "Slot") : string.Empty,
            MetaType.Gmp       => "Head",
            MetaType.Imc       => Get(entry, "ObjectType") is "Equipment" or "Accessory" ? Get(entry, "EquipSlot") : string.Empty,
            MetaType.GlobalEqp => Get(entry, "Type") switch
            {
                "DoNotHideEarrings"  => "Ears",
                "DoNotHideNecklace"  => "Neck",
                "DoNotHideBracelets" => "Wrists",
                "DoNotHideRingR"     => "RFinger",
                "DoNotHideRingL"     => "LFinger",
                _                    => string.Empty,
            },
            _ => string.Empty,
        };
        return SlotInfo.TryFromPenumbra(name, out var slot) ? slot : null;
    }

    private static string SetPath(JObject entry) => TypeOf(entry) switch
    {
        MetaType.Imc                 => "PrimaryId",
        MetaType.GlobalEqp           => "Condition",
        MetaType.Atr or MetaType.Shp => "Id",
        _                            => "SetId",
    };

    /// <summary>Makes the entry about a gear set, and an IMC entry about its variant.</summary>
    public static void SetItem(JObject entry, ushort set, ushort variant)
    {
        var path = SetPath(entry);
        Put(entry, path, (long)set);
        if (path == "PrimaryId")
            Put(entry, "Variant", (long)Math.Clamp((int)variant, 1, byte.MaxValue));
    }

    /// <summary>The gear set an entry is about, 0 for none.</summary>
    public static int ItemSet(JObject entry) => int.TryParse(Get(entry, SetPath(entry)), out int set) ? set : 0;

    /// <summary>What an entry sets, as meta.json holds it; null for a kind that is only there or not.</summary>
    public static JToken? ValueOf(JObject entry) => Body(entry)["Entry"];

    public static void SetValue(JObject entry, JToken value) => Body(entry)["Entry"] = value.DeepClone();

    // ── Reading ──────────────────────────────────────────────────────────────

    /// <summary>Why an entry can't be written yet, or null.</summary>
    public static string? Problem(JObject entry)
    {
        if (MetaManipulations.PenumbraKey(entry) != null)
            return null;
        return TypeOf(entry) switch
        {
            MetaType.Shp                                            => NameProblem("Shape", "shpx_") ?? "That slot has no such joint.",
            MetaType.Atr                                            => NameProblem("Attribute", "atrx_") ?? "Penumbra can't read this entry.",
            MetaType.Atch when Get(entry, "Type").Length == 0       => "Enter an attach point.",
            MetaType.Atch when Get(entry, "Entry.Bone").Length == 0 => "Enter a bone.",
            MetaType.GlobalEqp                                      => "Pick an item.",
            MetaType.Imc when Get(entry, "ObjectType") == "Weapon"  => "Use the main hand's model number.",
            _                                                       => "Penumbra can't read this entry.",
        };

        string? NameProblem(string field, string prefix)
        {
            var name = Get(entry, field);
            return !name.StartsWith(prefix, StringComparison.Ordinal) || name.Length <= prefix.Length ? $"Enter a name starting with {prefix}." : null;
        }
    }

    /// <summary>What an entry is about: "Body 6012, Midlander (Female)".</summary>
    public static string Title(JObject entry)
    {
        string Slot(string path) => HumanSlots.Concat(EstSlots).FirstOrDefault(s => s.Value == Get(entry, path))?.Label ?? Get(entry, path);
        var race = RaceInfo.TryFromPenumbra(Get(entry, "Race"), Get(entry, "Gender"), out var code) ? RaceInfo.FromCode(code)?.DisplayName : null;
        var text = TypeOf(entry) switch
        {
            MetaType.Eqp                 => $"{Slot("Slot")} {Get(entry, "SetId")}",
            MetaType.Eqdp                => $"{Slot("Slot")} {Get(entry, "SetId")}, {race}",
            MetaType.Est                 => $"{Label(EstSlots, "Slot")} {Get(entry, "SetId")}, {race}",
            MetaType.Gmp                 => $"Head {Get(entry, "SetId")}",
            MetaType.Rsp                 => $"{Label(Clans, "SubRace")}, {Label(Sizes, "Attribute")}",
            MetaType.GlobalEqp           => Label(Always, "Type") + (Get(entry, "Condition") is { Length: > 0 } set and not "0" ? $" ({set})" : string.Empty),
            MetaType.Imc                 => $"{(Get(entry, "ObjectType") is "Equipment" or "Accessory" ? Slot("EquipSlot") : Label(ModelKinds, "ObjectType"))} {Get(entry, "PrimaryId")}"
                                            + (Get(entry, "SecondaryId") is not ("" or "0") and { } body ? $"/{body}" : string.Empty) + $", variant {Get(entry, "Variant")}",
            MetaType.Atch                => $"{Get(entry, "Type")} state {Get(entry, "Index")}, {race}",
            MetaType.Shp or MetaType.Atr => Get(entry, TypeOf(entry) == MetaType.Shp ? "Shape" : "Attribute")
                                            + (Get(entry, "Slot") is { Length: > 0 } ? $", {Slot("Slot")} {Get(entry, "Id")}".TrimEnd() : string.Empty)
                                            + (Get(entry, "GenderRaceCondition") is not ("" or "0") ? $", {Label(RaceConditions, "GenderRaceCondition")}" : string.Empty),
            _                            => entry.Value<string>("Type") ?? "Unknown entry",
        };
        return text;

        string Label(IReadOnlyList<MetaChoice> choices, string path)
            => choices.FirstOrDefault(c => c.Value.Equals(Get(entry, path), StringComparison.OrdinalIgnoreCase))?.Label ?? Get(entry, path);
    }

    /// <summary>What an entry sets, in a few words; empty for one whose title says it all.</summary>
    public static string Value(JObject entry)
    {
        var fields = Fields(entry);
        string On(MetaField field) => string.Join(", ", field.Flags.Where(f => (Bits(entry, field) & f.Bit) != 0).Select(f => f.Label));
        switch (TypeOf(entry))
        {
            case MetaType.Eqp:
                return On(fields[^1]) is { Length: > 0 } flags ? flags : "nothing on";
            case MetaType.Eqdp:
                return On(fields[^1]) is { Length: > 0 } own ? $"own {own.ToLowerInvariant()}" : "nothing of its own";
            case MetaType.Est:
                return $"skeleton {Get(entry, "Entry")}";
            case MetaType.Gmp:
                return Get(entry, "Entry.Enabled").Equals("true", StringComparison.OrdinalIgnoreCase) ? "visor on" : "visor off";
            case MetaType.Rsp:
                return Get(entry, "Entry");
            case MetaType.Imc:
                var shown = On(fields.First(f => f.Path == "Entry.AttributeMask")).Replace(", ", string.Empty);
                return $"v{Get(entry, "Entry.MaterialId").PadLeft(4, '0')}, {(shown.Length > 0 ? $"parts {shown}" : "no parts")}";
            case MetaType.Atch:
                return $"on {Get(entry, "Entry.Bone")}";
            case MetaType.Shp:
            case MetaType.Atr:
                return Get(entry, "Entry").Equals("true", StringComparison.OrdinalIgnoreCase) ? "on" : "off";
            default:
                return string.Empty;
        }
    }
}
