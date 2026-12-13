using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Check;

/// <summary>Lenient readers for Penumbra's JSON, which may store numbers as strings.</summary>
internal static class JsonNumbers
{
    public static bool TryGetInt(JToken? token, out int value)
    {
        value = 0;
        switch (token?.Type)
        {
            case JTokenType.Integer:
                var number = token.Value<long>();
                if (number is < int.MinValue or > int.MaxValue) return false;
                value = (int)number;
                return true;
            case JTokenType.Float:
                var real = token.Value<double>();
                if (real != Math.Floor(real) || real is < int.MinValue or > int.MaxValue) return false;
                value = (int)real;
                return true;
            case JTokenType.String:
                return int.TryParse(token.Value<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            default:
                return false;
        }
    }

    public static int GetInt(JToken? token, int fallback) => TryGetInt(token, out var value) ? value : fallback;
}

internal enum MetaType
{
    Unknown,
    Imc,
    Eqdp,
    Eqp,
    Est,
    Gmp,
    Rsp,
    GlobalEqp,
    Atch,
    Shp,
    Atr,
}

/// <summary>An EQDP manipulation: one race's entry for a set, of which the slot's two bits matter.</summary>
internal sealed record EqdpMeta(ushort Race, ushort SetId, EquipSlot Slot, ushort Entry)
{
    /// <summary>The slot's two bits (material, model), shifted down.</summary>
    public int SlotBits => (Entry >> SlotInfo.EqdpShift(Slot)) & 3;

    public bool HasModel => (SlotBits & 2) != 0;
}

/// <summary>An IMC manipulation or IMC group identifier: which model's variant it sets, and to what.</summary>
internal sealed record ImcMeta(string ObjectType, ushort PrimaryId, ushort SecondaryId, int Variant, EquipSlot? Slot, string? BodySlot, ImcEntry Entry);

/// <summary>
/// One manipulation of an option. <see cref="Root"/> is the item it changes, or null for kinds not
/// tied to one item (racial scaling, global EQP, attachments, shapes, attributes), which are never
/// taken for leftovers.
/// </summary>
internal sealed record ParsedManipulation(MetaType Type, string TypeName, JObject Json, string Identity, GameRoot? Root, EqdpMeta? Eqdp, ImcMeta? Imc,
    string Description);

/// <summary>Reads and writes Penumbra's manipulation JSON for the check (Mod Optimizer's MetaManipulations).</summary>
internal static class MetaManipulations
{
    public static ParsedManipulation Parse(JObject json)
    {
        var typeName = json.Value<string>("Type") ?? string.Empty;
        var type = Enum.TryParse<MetaType>(typeName, true, out var parsed) ? parsed : MetaType.Unknown;
        var body = json["Manipulation"] as JObject;
        var identity = PenumbraModMeta.IdentityOf(json);
        if (body is null)
            return new ParsedManipulation(MetaType.Unknown, typeName, json, identity, null, null, null, typeName);

        EqdpMeta? eqdp = null;
        ImcMeta? imc = null;
        GameRoot? root = null;
        var setId = (ushort)JsonNumbers.GetInt(body["SetId"], 0);
        switch (type)
        {
            case MetaType.Eqdp when SlotInfo.TryFromPenumbra(body.Value<string>("Slot"), out var slot)
                                 && RaceInfo.TryFromPenumbra(body.Value<string>("Race"), body.Value<string>("Gender"), out var race):
                eqdp = new EqdpMeta(race, setId, slot, (ushort)JsonNumbers.GetInt(body["Entry"], 0));
                root = Gear(SlotInfo.IsAccessory(slot), setId);
                break;
            case MetaType.Eqp when SlotInfo.TryFromPenumbra(body.Value<string>("Slot"), out var slot):
                root = Gear(SlotInfo.IsAccessory(slot), setId);
                break;
            case MetaType.Gmp:
                root = Gear(false, setId);
                break;
            case MetaType.Est:
                root = body.Value<string>("Slot")?.ToLowerInvariant() switch
                {
                    "hair"           => new GameRoot(GameRootKind.Hair, setId, 0, string.Empty),
                    "face"           => new GameRoot(GameRootKind.Face, setId, 0, string.Empty),
                    "body" or "head" => Gear(false, setId),
                    _                => null,
                };
                break;
            case MetaType.Imc:
                imc = ParseImc(body);
                root = imc is null ? null : RootOf(imc);
                break;
        }
        return new ParsedManipulation(type, typeName, json, identity, root, eqdp, imc, Describe(typeName, body));
    }

    /// <summary>
    /// What Penumbra takes a manipulation to be about, for one written the way its mod loader reads it, field by field,
    /// as Penumbra writes it: the type and every field it writes, enum values by name (any case of the letters, never
    /// their numbers), numbers as JSON numbers or plain digits, an entry it can read, and nothing its own checks turn
    /// down. Penumbra's older reader takes such an entry the same way. Two manipulations with one key are one entry to
    /// Penumbra. Null for anything else: the loader drops a manipulation it can't read whole, while the older reader
    /// reads more spellings, so a key would claim more than either can be relied on for.
    /// </summary>
    public static string? PenumbraKey(JObject json)
    {
        if (json["Manipulation"] is not JObject body || !TryName(json["Type"], MetaTypes, out var typeValue) || typeValue is 0)
            return null;
        var type = (MetaType)typeValue;
        if (!EntryRead(type, body["Entry"]))
            return null;

        var key = new StringBuilder(type.ToString());
        bool Add(string field, long value)
        {
            key.Append('|').Append(field).Append('=').Append(value);
            return true;
        }
        bool Number(string field, long max, out long value) => TryNumber(body[field], max, out value) && Add(field, value);
        bool Name(string field, IReadOnlyDictionary<string, long> names, Func<long, bool> allowed, out long value)
            => TryName(body[field], names, out value) && allowed(value) && Add(field, value);
        bool Text(string field, Func<string, bool> allowed)
        {
            if (body[field] is not JValue { Type: JTokenType.String } token || (string)token! is not { } text || !allowed(text))
                return false;
            key.Append('|').Append(field).Append('=').Append(text);
            return true;
        }
        // Written only when not the default: left out, the default; written, read as anything else. Penumbra's older reader
        // takes some of these (a condition, a race condition) through types of its own: only as a JSON number for both.
        bool OptionalNumber(string field, long max, long missing, out long value)
        {
            value = missing;
            return body[field] is null ? Add(field, missing) : body[field] is JValue { Type: JTokenType.Integer } && Number(field, max, out value);
        }
        bool OptionalName(string field, IReadOnlyDictionary<string, long> names, long missing, out long value)
        {
            value = missing;
            return body[field] is null ? Add(field, missing) : Name(field, names, _ => true, out value);
        }
        // A player race the files are kept for: male or female, not an NPC's.
        bool Player() => Name("Gender", Genders, g => g is 1 or 2, out _) && Name("Race", ModelRaces, r => r is >= 1 and <= 9, out _);

        var ok = type switch
        {
            MetaType.Imc  => ImcFields(),
            MetaType.Eqdp => Player() && Number("SetId", ushort.MaxValue, out _) && Name("Slot", EquipSlots, GearSlots.Contains, out _),
            MetaType.Eqp  => Number("SetId", ushort.MaxValue, out _) && Name("Slot", EquipSlots, EqpSlots.Contains, out _),
            MetaType.Est  => Player() && Number("SetId", ushort.MaxValue, out _) && Name("Slot", EstSlots, _ => true, out _),
            MetaType.Gmp  => Number("SetId", ushort.MaxValue, out _),
            MetaType.Rsp  => Name("SubRace", SubRaces, s => s is >= 1 and <= 16, out _) && Name("Attribute", RspAttributes, a => a < 14, out _),
            MetaType.GlobalEqp => Name("Type", GlobalEqpTypes, _ => true, out var globalType)
                                  && OptionalNumber("Condition", ushort.MaxValue, 0, out var condition) && (globalType <= 4 ? condition != 0 : condition == 0),
            MetaType.Atch => Player() && Text("Type", t => t.Length is >= 1 and <= 4 && t.All(c => c is > ' ' and <= '~'))
                             && Number("Index", ushort.MaxValue - 1, out _),
            MetaType.Shp  => ShapeOrAttribute("Shape", "shpx_", withConnector: true),
            MetaType.Atr  => ShapeOrAttribute("Attribute", "atrx_", withConnector: false),
            _             => false,
        };
        return ok ? key.ToString() : null;

        bool ImcFields()
        {
            if (!Name("ObjectType", ObjectTypes, t => t is 2 or 3 or 6 or 11 or 13, out var objectType)
                || !Number("PrimaryId", ushort.MaxValue, out var primaryId) || !Number("Variant", byte.MaxValue, out _))
                return false;
            return objectType switch
            {
                // Accessory, equipment: their set's slot, and no secondary id but 0.
                3 or 11 => Name("EquipSlot", EquipSlots, GearSlots.Contains, out _) && (body["SecondaryId"] is null || TryNumber(body["SecondaryId"], 0, out _)),
                // Demihuman: both.
                2 => Number("SecondaryId", ushort.MaxValue, out _) && Name("EquipSlot", EquipSlots, GearSlots.Contains, out _),
                // Monster, weapon: no slot, and not an off-hand's id Penumbra moves to its main hand's.
                _ => Number("SecondaryId", ushort.MaxValue, out _) && (body["EquipSlot"] is null || TryName(body["EquipSlot"], EquipSlots, out var none) && none == 0)
                     && !(primaryId / 100 is 3 or 16 or 18 or 26 or 30 or 31 && primaryId % 100 > 50),
            };
        }

        bool ShapeOrAttribute(string field, string prefix, bool withConnector)
        {
            if (!Text(field, t => t.StartsWith(prefix, StringComparison.Ordinal) && Encoding.UTF8.GetByteCount(t) is >= 6 and <= 30)
                || !OptionalName("Slot", HumanSlots, NoSlot, out var slot) || slot == 17)   // UnkBonus
                return false;
            // An id only with a slot; a hair, face or ear's up to 255.
            if (body["Id"] is null)
                Add("Id", -1);
            else if (slot == NoSlot || !Number("Id", slot is >= 10 and <= 12 ? byte.MaxValue : 160 * 64 - 1, out _))
                return false;
            if (withConnector)
            {
                if (!OptionalName("ConnectorCondition", ConnectorConditions, 0, out var connector))
                    return false;
                var fits = connector switch
                {
                    1 => slot is 1 or 2 or NoSlot,   // wrists: body, hands
                    2 => slot is 1 or 3 or NoSlot,   // waist: body, legs
                    3 => slot is 3 or 4 or NoSlot,   // ankles: legs, feet
                    _ => true,
                };
                if (!fits)
                    return false;
            }
            return OptionalNumber("GenderRaceCondition", ushort.MaxValue, 0, out var genderRace)
                   && (genderRace == 0 || genderRace % 100 == 1 && genderRace / 100 is >= 1 and <= 18);
        }
    }

    /// <summary>Whether Penumbra's mod loader reads a manipulation's entry (value) of this type: the kind of token, each field it reads in range.</summary>
    private static bool EntryRead(MetaType type, JToken? entry)
    {
        bool Fields(params (string Name, long Max)[] numbers)
            => entry is JObject obj && numbers.All(n => obj[n.Name] is null || TryNumber(obj[n.Name], n.Max, out _));
        bool Real(JToken? token) => token is JValue { Type: JTokenType.Integer or JTokenType.Float };
        return type switch
        {
            MetaType.Imc => Fields(("MaterialId", byte.MaxValue), ("DecalId", byte.MaxValue), ("VfxId", byte.MaxValue), ("MaterialAnimationId", byte.MaxValue),
                ("SoundId", byte.MaxValue), ("AttributeMask", ushort.MaxValue)),
            MetaType.Gmp => Fields(("RotationA", ushort.MaxValue), ("RotationB", ushort.MaxValue), ("RotationC", ushort.MaxValue), ("UnknownA", byte.MaxValue),
                                ("UnknownB", byte.MaxValue))
                            && new[] { "Enabled", "Animated" }.All(f => entry![f] is null or JValue { Type: JTokenType.Boolean }),
            MetaType.Atch => entry is JObject atch && atch["Bone"] is JValue { Type: JTokenType.String } bone && (string)bone! is { Length: > 0 } name
                             && Encoding.UTF8.GetByteCount(name) <= 34
                             && new[] { "Scale", "OffsetX", "OffsetY", "OffsetZ", "RotationX", "RotationY", "RotationZ" }.All(f => atch[f] is null || Real(atch[f])),
            MetaType.Eqdp or MetaType.Est => entry is JValue { Type: JTokenType.Integer, Value: long small } && small is >= 0 and <= ushort.MaxValue,
            MetaType.Eqp => entry is JValue { Type: JTokenType.Integer } eqp
                            && (eqp.Value is long whole ? whole >= 0 : eqp.Value is BigInteger big && big >= 0 && big <= ulong.MaxValue),
            MetaType.Rsp => Real(entry),
            MetaType.Shp or MetaType.Atr => entry is JValue { Type: JTokenType.Boolean },
            _ => true,   // a global EQP entry has none
        };
    }

    /// <summary>A number as Penumbra's mod loader reads one: a whole JSON number or plain digits, up to <paramref name="max"/>.</summary>
    private static bool TryNumber(JToken? token, long max, out long value)
    {
        value = 0;
        switch (token)
        {
            case JValue { Type: JTokenType.Integer, Value: long whole }:
                value = whole;
                return whole >= 0 && whole <= max;
            case JValue { Type: JTokenType.String } text:
                var digits = (string)text!;
                return digits.Length is > 0 and <= 10 && digits.All(char.IsAsciiDigit)
                       && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value <= max;
            default:
                return false;
        }
    }

    /// <summary>An enum value as Penumbra's mod loader reads one: its name as text, any case of its letters.</summary>
    private static bool TryName(JToken? token, IReadOnlyDictionary<string, long> names, out long value)
    {
        value = 0;
        return token is JValue { Type: JTokenType.String } text && (string)text! is { } name && name.All(char.IsAscii) && names.TryGetValue(name, out value);
    }

    private static Dictionary<string, long> Names(params string[] names)
        => names.Select((name, index) => (name, index)).Where(n => n.name.Length > 0)
            .ToDictionary(n => n.name, n => (long)n.index, StringComparer.OrdinalIgnoreCase);

    private const long NoSlot = uint.MaxValue;

    // Penumbra's names for its identifier fields, each at its number.
    private static readonly Dictionary<string, long> MetaTypes =
        Names("Unknown", "Imc", "Eqdp", "Eqp", "Est", "Gmp", "Rsp", "GlobalEqp", "Atch", "Shp", "Atr");
    private static readonly Dictionary<string, long> Genders = Names("Unknown", "Male", "Female", "MaleNpc", "FemaleNpc");
    private static readonly Dictionary<string, long> ModelRaces =
        Names("Unknown", "Midlander", "Highlander", "Elezen", "Lalafell", "Miqote", "Roegadyn", "AuRa", "Hrothgar", "Viera");
    private static readonly Dictionary<string, long> SubRaces = Names("Unknown", "Midlander", "Highlander", "Wildwood",
        "Duskwight", "Plainsfolk", "Dunesfolk", "SeekerOfTheSun", "KeeperOfTheMoon", "Seawolf", "Hellsguard", "Raen", "Xaela", "Helion", "Lost", "Rava", "Veena");
    private static readonly Dictionary<string, long> RspAttributes = Names("MaleMinSize", "MaleMaxSize", "MaleMinTail",
        "MaleMaxTail", "FemaleMinSize", "FemaleMaxSize", "FemaleMinTail", "FemaleMaxTail", "BustMinX", "BustMinY", "BustMinZ", "BustMaxX", "BustMaxY", "BustMaxZ",
        "NumAttributes");
    private static readonly Dictionary<string, long> EquipSlots = Names("Unknown", "MainHand", "OffHand", "Head", "Body",
        "Hands", "Belt", "Legs", "Feet", "Ears", "Neck", "Wrists", "RFinger", "BothHand", "LFinger", "HeadBody", "BodyHandsLegsFeet", "SoulCrystal", "LegsFeet",
        "FullBody", "BodyHands", "BodyLegsFeet", "ChestHands", "ChestLegs", "Nothing", "All");
    // The slots with EQDP files (and IMC files of equipment and accessories), and those with EQP entries.
    private static readonly HashSet<long> GearSlots = [3, 4, 5, 7, 8, 9, 10, 11, 12, 14];
    private static readonly HashSet<long> EqpSlots = [3, 4, 5, 7, 8];
    private static readonly Dictionary<string, long> HumanSlots = new(Names("Head", "Body", "Hands", "Legs", "Feet", "Ears",
        "Neck", "Wrists", "RFinger", "LFinger", "Hair", "Face", "Ear", "", "", "", "Glasses", "UnkBonus"), StringComparer.OrdinalIgnoreCase) { ["Unknown"] = NoSlot };
    private static readonly Dictionary<string, long> ObjectTypes = Names("Unknown", "Vfx", "DemiHuman", "Accessory", "World",
        "Housing", "Monster", "Icon", "LoadingScreen", "Map", "Interface", "Equipment", "Character", "Weapon", "Font");
    private static readonly Dictionary<string, long> ConnectorConditions = Names("None", "Wrists", "Waist", "Ankles");
    private static readonly Dictionary<string, long> GlobalEqpTypes = Names("DoNotHideEarrings", "DoNotHideNecklace",
        "DoNotHideBracelets", "DoNotHideRingR", "DoNotHideRingL", "DoNotHideHrothgarHats", "DoNotHideVieraHats", "HideHorns", "HideVieraEars", "HideMiqoteEars");
    private static readonly Dictionary<string, long> EstSlots = Names("Hair", "Face", "Body", "Head");

    /// <summary>An IMC identifier with its entry (an IMC manipulation's body, or an IMC group's identifier and default entry).</summary>
    public static ImcMeta? ParseImc(JObject identifier, JToken? entry = null)
    {
        var objectType = identifier.Value<string>("ObjectType");
        var parsedEntry = ImcEntryOf(entry ?? identifier["Entry"]);
        if (objectType is null || parsedEntry is null) return null;
        EquipSlot? slot = SlotInfo.TryFromPenumbra(identifier.Value<string>("EquipSlot"), out var equipSlot) ? equipSlot : null;
        return new ImcMeta(objectType, (ushort)JsonNumbers.GetInt(identifier["PrimaryId"], 0), (ushort)JsonNumbers.GetInt(identifier["SecondaryId"], 0),
            JsonNumbers.GetInt(identifier["Variant"], 0), slot, identifier.Value<string>("BodySlot"), parsedEntry.Value);
    }

    /// <summary>An IMC entry as Penumbra writes it in JSON.</summary>
    public static ImcEntry? ImcEntryOf(JToken? token)
    {
        if (token is not JObject obj) return null;
        return new ImcEntry(
            (byte)JsonNumbers.GetInt(obj["MaterialId"], 0),
            (byte)JsonNumbers.GetInt(obj["DecalId"], 0),
            (ushort)(JsonNumbers.GetInt(obj["AttributeMask"], 0) & 0x3FF),
            (byte)(JsonNumbers.GetInt(obj["SoundId"], 0) & 0x3F),
            (byte)JsonNumbers.GetInt(obj["VfxId"], 0),
            (byte)JsonNumbers.GetInt(obj["MaterialAnimationId"], 0));
    }

    public static GameRoot? RootOf(ImcMeta imc) => imc.ObjectType.ToLowerInvariant() switch
    {
        "equipment" => Gear(false, imc.PrimaryId),
        "accessory" => Gear(true, imc.PrimaryId),
        "weapon"    => new GameRoot(GameRootKind.Weapon, imc.PrimaryId, imc.SecondaryId, string.Empty),
        "monster"   => new GameRoot(GameRootKind.Monster, imc.PrimaryId, imc.SecondaryId, string.Empty),
        "demihuman" => new GameRoot(GameRootKind.Demihuman, imc.PrimaryId, imc.SecondaryId, string.Empty),
        _           => null,
    };

    /// <summary>Whether an IMC identifier is about the given model (and, for gear, its slot).</summary>
    public static bool Targets(ImcMeta imc, ModelPathInfo model)
    {
        var expected = model.Kind switch
        {
            GameModelKind.Equipment => "Equipment",
            GameModelKind.Accessory => "Accessory",
            GameModelKind.Weapon    => "Weapon",
            GameModelKind.Monster   => "Monster",
            GameModelKind.Demihuman => "DemiHuman",
            _                       => null,
        };
        if (expected is null || !imc.ObjectType.Equals(expected, StringComparison.OrdinalIgnoreCase) || imc.PrimaryId != model.PrimaryId)
            return false;
        return model.Kind switch
        {
            GameModelKind.Equipment or GameModelKind.Accessory => imc.Slot == model.Slot,
            GameModelKind.Demihuman => imc.SecondaryId == model.SecondaryId && imc.Slot == model.Slot,
            _ => imc.SecondaryId == model.SecondaryId,
        };
    }

    /// <summary>An EQDP manipulation giving one race the slot bits (material, model) for a set.</summary>
    public static JObject Eqdp(ushort race, ushort setId, EquipSlot slot, int slotBits)
    {
        var who = RaceInfo.FromCode(race) ?? throw new ArgumentOutOfRangeException(nameof(race), race, "Not a playable race code.");
        return new JObject
        {
            ["Type"] = "Eqdp",
            ["Manipulation"] = new JObject
            {
                ["Gender"] = who.PenumbraGender,
                ["Race"]   = who.PenumbraRace,
                ["SetId"]  = setId,
                ["Slot"]   = SlotInfo.LabelMap[slot],
                ["Entry"]  = (slotBits & 3) << SlotInfo.EqdpShift(slot),
            },
        };
    }

    private static GameRoot Gear(bool accessory, ushort setId)
        => new(accessory ? GameRootKind.Accessory : GameRootKind.Equipment, setId, 0, string.Empty);

    private static string Describe(string type, JObject body)
    {
        var fields = new[] { "ObjectType", "Slot", "EquipSlot", "BodySlot", "SetId", "PrimaryId", "SecondaryId", "Variant", "Race", "Gender", "SubRace", "Attribute" }
            .Where(body.ContainsKey)
            .Select(key => $"{key} {body[key]}");
        return $"{type} ({string.Join(", ", fields)})";
    }
}
