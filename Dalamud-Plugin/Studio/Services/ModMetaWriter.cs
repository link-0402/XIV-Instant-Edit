using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services;

/// <summary>What one part of the mod carries: its default files, or one option — files (game path → path in the mod folder) and manipulations.</summary>
public sealed class ModCarrier
{
    public List<KeyValuePair<string, string>> Files { get; } = new();
    public List<ModEqdpOverride> Eqdp { get; } = new();
    public List<ModImcOverride>  Imc  { get; } = new();
    public List<ModEqpOverride>  Eqp  { get; } = new();
    public List<ModEstOverride>  Est  { get; } = new();

    /// <summary>Where props attach for a race (Penumbra's Atch manipulation).</summary>
    internal List<AtchManipulation> Atch { get; } = new();

    /// <summary>File swaps: game path → the game path loaded instead.</summary>
    public List<KeyValuePair<string, string>> Swaps { get; } = new();

    /// <summary>Metadata entries the user typed, as meta.json has them. One about the same thing as an entry above is written in its place.</summary>
    public List<string> Typed { get; } = new();

    public bool HasManipulations => Eqdp.Count + Imc.Count + Eqp.Count + Est.Count + Atch.Count + Typed.Count > 0;
    public bool IsEmpty => Files.Count + Swaps.Count == 0 && !HasManipulations;
}

/// <summary>One group of options as written into meta.json. Ids are kept from build to build, so Penumbra keeps what the player picked.</summary>
public sealed class ModGroupOut
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public bool Multi { get; init; }

    /// <summary>Set for a combining group: what players tick. <see cref="Options"/> are then the combinations, bit n of an index being choice n.</summary>
    public IReadOnlyList<ModChoiceOut>? Choices { get; init; }

    /// <summary>Penumbra picks a higher priority group's entries over a lower one's.</summary>
    public int Priority { get; init; }

    /// <summary>The page Penumbra lists the group on, from 0.</summary>
    public int Page { get; init; }

    /// <summary>Which options are on before the player picks: single, the option's index; multi, combining and IMC, one bit per option.</summary>
    public long DefaultSettings { get; init; }

    /// <summary>Set for an IMC group, whose options switch attribute bits instead of carrying files.</summary>
    public ModImcGroupOut? Imc { get; init; }

    /// <summary>Set for an IMC group made by hand; <see cref="Imc"/> is one made from an item's part tags.</summary>
    public PackImc? TypedImc { get; init; }

    public bool IsImc => Imc != null || TypedImc != null;

    public List<ModOptionOut> Options { get; } = new();
}

/// <summary>What players tick in a combining group; the combinations carry the files.</summary>
public sealed record ModChoiceOut(Guid Id, string Name, string Description);

public sealed class ModOptionOut
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public ModCarrier Contents { get; init; } = new();

    /// <summary>A multi-select group's option: a higher priority wins over a lower one. Written when it isn't 0.</summary>
    public int Priority { get; init; }

    /// <summary>An IMC group's option: the attribute bits it switches.</summary>
    public ushort AttributeMask { get; init; }
}

/// <summary>
/// The IMC entry an IMC group writes to every variant of a gear model, with the group's mask.
/// <see cref="OnlyAttributes"/> keeps each variant's own entry and changes only its mask; otherwise
/// every variant gets <see cref="Entry"/>, with the v0001 material the build writes to.
/// </summary>
public sealed class ModImcGroupOut
{
    public required EquipSlot      Slot           { get; init; }
    public required ushort         SetId          { get; init; }
    public required ModImcOverride Entry          { get; init; }
    public bool                    OnlyAttributes { get; init; }
}

/// <summary>
/// An Eqdp (Equipment Deformer Parameter) override: tells the game that a race has files of its
/// own for this item — a model, a material, or both (see <see cref="EqdpInfo"/>). Needed whenever a
/// port writes a model for a race the game gives none, and whenever it writes a material under a
/// base race the game has no material entry for.
/// </summary>
public sealed class ModEqdpOverride
{
    public required RaceGender RaceGender { get; init; }
    public required EquipSlot  Slot       { get; init; }
    public required ushort     SetId      { get; init; }

    /// <summary>The slot's bits as they should end up: what the game already grants, plus what this port needs.</summary>
    public required ushort     Entry      { get; init; }
}

/// <summary>What an IMC override is for: an equipment or accessory slot, one hand of a weapon, or a monster or demihuman (part) model.</summary>
public enum ImcObject { Equipment, MainHand, OffHand, Monster, Demihuman }

/// <summary>
/// An Imc override: forces a single dye/recolor variant's MaterialId back to 1 (the
/// "v0001" material folder this tool always writes to), while preserving every other
/// field of that variant's own vanilla entry (decal, VFX, animation, attributes, sound).
/// One of these is written per variant an item has, so the mod's material shows up
/// regardless of which specific recolor variant the equipped item instance uses.
/// </summary>
public sealed class ModImcOverride
{
    /// <summary>
    /// Gear, a weapon hand, or a monster or demihuman. Weapons and monsters ignore <see cref="Slot"/> and carry
    /// their body in <see cref="SecondaryId"/>; a demihuman carries its equipment id there and its part in <see cref="Slot"/>.
    /// </summary>
    public ImcObject          Object               { get; init; } = ImcObject.Equipment;
    public EquipSlot          Slot                 { get; init; }
    public required ushort    SetId                { get; init; }
    public ushort             SecondaryId          { get; init; }
    public required byte      Variant              { get; init; }

    /// <summary>The material folder the variant reads: v0001, where this tool writes its materials, unless an item without materials keeps its own.</summary>
    public byte               MaterialId           { get; init; } = 1;
    public required byte      DecalId              { get; init; }
    public required byte      VfxId                { get; init; }
    public required byte      MaterialAnimationId  { get; init; }
    public required ushort    AttributeMask        { get; init; }
    public required byte      SoundId              { get; init; }
}

/// <summary>
/// An Eqp (Equipment Parameter) override: what a piece hides or shows on the rest of the
/// character. <see cref="Entry"/> is the whole 64-bit entry, as Penumbra serialises it; only the
/// bytes of the item's own slot are meaningful, the rest are carried over from the game's entry.
/// </summary>
public sealed class ModEqpOverride
{
    public required EquipSlot Slot  { get; init; }
    public required ushort    SetId { get; init; }
    public required ulong     Entry { get; init; }
}

/// <summary>
/// An Est (Extra Skeleton Table) override: which skeleton a race uses for a hair id, which is
/// what lets a ported hairstyle keep its physics on a race the game has no entry for.
/// </summary>
public sealed class ModEstOverride
{
    public required RaceGender RaceGender { get; init; }
    public required ushort     SetId      { get; init; }
    public required ushort     SkeletonId { get; init; }

    /// <summary>Penumbra's EstType member name; only hair is offered for now.</summary>
    public string Slot { get; init; } = "Hair";
}

/// <summary>The mod's identity and descriptive fields as written into meta.json.</summary>
public sealed class ModMetaInfo
{
    /// <summary>Mod identifier: new for every mod a build makes.</summary>
    public Guid   Identifier  { get; init; } = Guid.NewGuid();
    public string Author      { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Version     { get; init; } = "1.0";
    public string Website     { get; init; } = string.Empty;

    /// <summary>Penumbra's mod tags.</summary>
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Writes the Penumbra <c>meta.json</c> (FileVersion 4, as of Penumbra 1.7+) for a
/// created mod: its default files, then its groups of options, each option with its own
/// files and manipulations. The layout mirrors what Penumbra's ModSerialization/GroupSerialization
/// write. Since 1.7, groups and default options live in meta.json again (no more
/// separate group_*.json / default_mod.json files), and every mod/group/option gets
/// a stable GUID identifier.
/// </summary>
public static class ModMetaWriter
{
    /// <summary>
    /// Writes meta.json into <paramref name="modPath"/>. Files map game paths to mod-relative
    /// paths (a default file usually sits at its game path; an option's in a folder of its own).
    /// </summary>
    public static void Write(string modPath, string modName, ModCarrier defaults, IReadOnlyList<ModGroupOut> groups, ModMetaInfo? info = null)
    {
        info ??= new ModMetaInfo();

        // Written next to it and then moved over it, so meta.json is never seen half written.
        var path = Path.Combine(modPath, "meta.json");
        var tmp  = path + ".tmp";
        try
        {
            using (var stream = File.Create(tmp))
            using (var j = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                WriteMeta(j, modName, defaults, groups, info);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { /* a stray .tmp is harmless */ }
        }
    }

    private static void WriteMeta(Utf8JsonWriter j, string modName, ModCarrier defaults, IReadOnlyList<ModGroupOut> groups, ModMetaInfo info)
    {
        j.WriteStartObject();
        j.WriteNumber("FileVersion", 4);
        j.WriteString("Identifier", info.Identifier);
        j.WriteString("LastWrite", DateTime.UtcNow);
        j.WriteString("Name", modName);
        j.WriteString("Author", info.Author);
        j.WriteString("Description", info.Description);
        j.WriteString("Version", info.Version);
        j.WriteString("Website", info.Website);
        if (info.Tags.Count > 0)
        {
            j.WriteStartArray("ModTags");
            foreach (var tag in info.Tags)
                j.WriteStringValue(tag);
            j.WriteEndArray();
        }

        if (!defaults.IsEmpty)
        {
            j.WriteStartObject("DefaultData");
            WriteContents(j, defaults);
            j.WriteEndObject();
        }

        var written = groups.Where(g => g.Options.Count > 0).ToList();
        if (written.Count > 0)
        {
            j.WriteStartArray("Groups");
            foreach (var group in written)
                WriteGroup(j, group);
            j.WriteEndArray();
        }

        j.WriteEndObject();
    }

    private static void WriteGroup(Utf8JsonWriter j, ModGroupOut group)
    {
        j.WriteStartObject();
        j.WriteString("Type", group.IsImc ? "Imc" : group.Choices != null ? "Combining" : group.Multi ? "Multi" : "Single");
        j.WriteString("Id", group.Id.ToString());
        j.WriteString("Name", group.Name);
        j.WriteString("Description", group.Description);
        j.WriteNumber("Priority", group.Priority);
        j.WriteNumber("Page", group.Page);
        j.WriteNumber("DefaultSettings", group.DefaultSettings);
        if (group.Imc is { } imc)
            WriteImcGroup(j, imc);
        if (group.TypedImc is { } typed)
            WriteImcGroup(j, typed);
        if (group.Choices is { } choices)
        {
            WriteCombinations(j, choices, group.Options);
            j.WriteEndObject();
            return;
        }

        j.WriteStartArray("Options");
        foreach (var option in group.Options)
        {
            j.WriteStartObject();
            j.WriteString("Id", option.Id.ToString());
            j.WriteString("Name", option.Name);
            j.WriteString("Description", option.Description);
            if (group.Multi && option.Priority != 0)
                j.WriteNumber("Priority", option.Priority);
            if (group.IsImc)
                j.WriteNumber("AttributeMask", option.AttributeMask);
            else
                WriteContents(j, option.Contents);
            j.WriteEndObject();
        }
        j.WriteEndArray();

        j.WriteEndObject();
    }

    /// <summary>A combining group's options carry nothing themselves: each combination of them has a container, in the order of their bits.</summary>
    private static void WriteCombinations(Utf8JsonWriter j, IReadOnlyList<ModChoiceOut> choices, IReadOnlyList<ModOptionOut> combinations)
    {
        j.WriteStartArray("Options");
        foreach (var choice in choices)
        {
            j.WriteStartObject();
            j.WriteString("Id", choice.Id.ToString());
            j.WriteString("Name", choice.Name);
            j.WriteString("Description", choice.Description);
            j.WriteEndObject();
        }
        j.WriteEndArray();
        j.WriteStartArray("Containers");
        foreach (var combination in combinations)
        {
            j.WriteStartObject();
            WriteContents(j, combination.Contents);
            j.WriteEndObject();
        }
        j.WriteEndArray();
    }

    /// <summary>An IMC group's identifier and entry, as Penumbra's ImcModGroup writes them; the mask is the options' alone.</summary>
    private static void WriteImcGroup(Utf8JsonWriter j, ModImcGroupOut imc)
    {
        j.WriteBoolean("AllVariants", true);
        j.WriteBoolean("OnlyAttributes", imc.OnlyAttributes);
        j.WriteStartObject("Identifier");
        j.WriteNumber("PrimaryId", imc.SetId);
        j.WriteNumber("SecondaryId", 0);
        j.WriteNumber("Variant", 1);
        j.WriteString("ObjectType", SlotInfo.IsAccessory(imc.Slot) ? "Accessory" : "Equipment");
        j.WriteString("EquipSlot", SlotInfo.LabelMap[imc.Slot]);
        j.WriteString("BodySlot", "Unknown");
        j.WriteEndObject();
        j.WriteStartObject("DefaultEntry");
        j.WriteNumber("MaterialId", imc.Entry.MaterialId); // 1, the v0001 folder this tool writes to, unless the item has no materials
        j.WriteNumber("DecalId", imc.Entry.DecalId);
        j.WriteNumber("VfxId", imc.Entry.VfxId);
        j.WriteNumber("MaterialAnimationId", imc.Entry.MaterialAnimationId);
        j.WriteNumber("AttributeMask", 0);
        j.WriteNumber("SoundId", imc.Entry.SoundId);
        j.WriteEndObject();
    }

    /// <summary>An IMC group made by hand, with its item and values as they were typed.</summary>
    private static void WriteImcGroup(Utf8JsonWriter j, PackImc imc)
    {
        var (identifier, entry) = PenumbraModMeta.SplitImc(JObject.Parse(imc.Item)) ?? throw new InvalidDataException("An IMC group names no item.");
        j.WriteBoolean("AllVariants", imc.AllVariants);
        j.WriteBoolean("OnlyAttributes", imc.OnlyAttributes);
        j.WritePropertyName("Identifier");
        j.WriteRawValue(identifier.ToString(Newtonsoft.Json.Formatting.None));
        j.WritePropertyName("DefaultEntry");
        j.WriteRawValue(entry.ToString(Newtonsoft.Json.Formatting.None));
    }

    private static void WriteContents(Utf8JsonWriter j, ModCarrier contents)
    {
        if (contents.Files.Count > 0)
        {
            j.WriteStartObject("Files");
            foreach (var (gamePath, relPath) in contents.Files)
                j.WriteString(gamePath, relPath);
            j.WriteEndObject();
        }
        if (contents.Swaps.Count > 0)
        {
            j.WriteStartObject("FileSwaps");
            foreach (var (gamePath, target) in contents.Swaps)
                j.WriteString(gamePath, target);
            j.WriteEndObject();
        }
        if (contents.Typed.Count > 0)
            WriteWithTyped(j, contents);
        else if (contents.HasManipulations)
            WriteManipulations(j, contents.Eqdp, contents.Imc, contents.Eqp, contents.Est, contents.Atch);
    }

    /// <summary>The manipulations with the typed ones among them: what the user typed for an entry replaces what the set-up makes for it.</summary>
    private static void WriteWithTyped(Utf8JsonWriter j, ModCarrier contents)
    {
        var typed = contents.Typed.Select(PackExtras.Identity).ToHashSet(StringComparer.Ordinal);
        j.WriteStartArray("Manipulations");
        foreach (var made in ManipulationJsons(contents.Eqdp, contents.Imc, contents.Eqp, contents.Est).Concat(contents.Atch.Select(AtchJson)))
            if (!typed.Contains(PackExtras.Identity(made)))
                j.WriteRawValue(made);
        foreach (var json in contents.Typed)
            j.WriteRawValue(json);
        j.WriteEndArray();
    }

    /// <summary>One Atch manipulation as meta.json carries it, compact: what an animation save adds to an existing mod.</summary>
    internal static string AtchJson(AtchManipulation manipulation)
    {
        using var stream = new MemoryStream();
        using (var j = new Utf8JsonWriter(stream))
            WriteAtch(j, manipulation);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>As Penumbra's AtchManipulation serialises: the entry, then the identifier (gender, race, point code, state).</summary>
    private static void WriteAtch(Utf8JsonWriter j, AtchManipulation o)
    {
        var (gender, race) = AnimationMetadata.GenderRaceNames(o.GenderRace);
        j.WriteStartObject();
        j.WriteString("Type", "Atch");
        j.WriteStartObject("Manipulation");
        j.WriteStartObject("Entry");
        j.WriteString("Bone", o.Entry.Bone);
        j.WriteNumber("Scale", o.Entry.Scale);
        j.WriteNumber("OffsetX", o.Entry.Offset.X);
        j.WriteNumber("OffsetY", o.Entry.Offset.Y);
        j.WriteNumber("OffsetZ", o.Entry.Offset.Z);
        j.WriteNumber("RotationX", o.Entry.Rotation.X);
        j.WriteNumber("RotationY", o.Entry.Rotation.Y);
        j.WriteNumber("RotationZ", o.Entry.Rotation.Z);
        j.WriteEndObject();
        j.WriteString("Gender", gender);
        j.WriteString("Race", race);
        j.WriteString("Type", o.Code);
        j.WriteNumber("Index", o.State);
        j.WriteEndObject();
        j.WriteEndObject();
    }

    /// <summary>One compact JSON per entry, as <see cref="WriteManipulations"/> writes them: what live saving puts into an existing mod.</summary>
    internal static List<string> ManipulationJsons(IReadOnlyList<ModEqdpOverride> eqdp, IReadOnlyList<ModImcOverride> imc,
        IReadOnlyList<ModEqpOverride> eqp, IReadOnlyList<ModEstOverride> est)
    {
        var jsons = new List<string>();
        foreach (var o in eqp)  jsons.Add(Compact(j => WriteEqp(j, o)));
        foreach (var o in est)  jsons.Add(Compact(j => WriteEst(j, o)));
        foreach (var o in eqdp) jsons.Add(Compact(j => WriteEqdp(j, o)));
        foreach (var o in imc)  jsons.Add(Compact(j => WriteImc(j, o)));
        return jsons;
    }

    /// <summary>One group as compact JSON, as <see cref="WriteGroup"/> writes it.</summary>
    internal static string GroupJson(ModGroupOut group) => Compact(j => WriteGroup(j, group));

    private static string Compact(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var j = new Utf8JsonWriter(stream))
            write(j);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteManipulations(Utf8JsonWriter j, IReadOnlyList<ModEqdpOverride> eqdpOverrides,
        IReadOnlyList<ModImcOverride> imcOverrides, IReadOnlyList<ModEqpOverride> eqpOverrides,
        IReadOnlyList<ModEstOverride> estOverrides, IReadOnlyList<AtchManipulation> atchOverrides)
    {
        j.WriteStartArray("Manipulations");
        foreach (var o in eqpOverrides)
            WriteEqp(j, o);
        foreach (var o in estOverrides)
            WriteEst(j, o);
        foreach (var o in eqdpOverrides)
            WriteEqdp(j, o);
        foreach (var o in imcOverrides)
            WriteImc(j, o);
        foreach (var o in atchOverrides)
            WriteAtch(j, o);
        j.WriteEndArray();
    }

    private static void WriteEqp(Utf8JsonWriter j, ModEqpOverride o)
    {
        j.WriteStartObject();
        j.WriteString("Type", "Eqp");
        j.WriteStartObject("Manipulation");
        j.WriteNumber("Entry", o.Entry);
        j.WriteNumber("SetId", o.SetId);
        j.WriteString("Slot", SlotInfo.LabelMap[o.Slot]);
        j.WriteEndObject();
        j.WriteEndObject();
    }

    private static void WriteEst(Utf8JsonWriter j, ModEstOverride o)
    {
        j.WriteStartObject();
        j.WriteString("Type", "Est");
        j.WriteStartObject("Manipulation");
        j.WriteNumber("Entry", o.SkeletonId);
        j.WriteString("Gender", o.RaceGender.PenumbraGender);
        j.WriteString("Race", o.RaceGender.PenumbraRace);
        j.WriteNumber("SetId", o.SetId);
        j.WriteString("Slot", o.Slot);
        j.WriteEndObject();
        j.WriteEndObject();
    }

    private static void WriteEqdp(Utf8JsonWriter j, ModEqdpOverride o)
    {
        j.WriteStartObject();
        j.WriteString("Type", "Eqdp");
        j.WriteStartObject("Manipulation");
        j.WriteNumber("Entry", o.Entry);
        j.WriteString("Gender", o.RaceGender.PenumbraGender);
        j.WriteString("Race", o.RaceGender.PenumbraRace);
        j.WriteNumber("SetId", o.SetId);
        j.WriteString("Slot", SlotInfo.LabelMap[o.Slot]);
        j.WriteEndObject();
        j.WriteEndObject();
    }

    private static void WriteImc(Utf8JsonWriter j, ModImcOverride o)
    {
        j.WriteStartObject();
        j.WriteString("Type", "Imc");
        j.WriteStartObject("Manipulation");
        // As Penumbra writes them: weapon and monster entries have a body and no equipment slot,
        // demihuman entries an equipment id and a part, gear only its slot.
        bool bodied = o.Object is ImcObject.MainHand or ImcObject.OffHand or ImcObject.Monster;
        j.WriteNumber("PrimaryId", o.SetId);
        j.WriteNumber("SecondaryId", o.Object == ImcObject.Equipment ? 0 : o.SecondaryId);
        j.WriteNumber("Variant", o.Variant);
        j.WriteString("ObjectType", o.Object switch
        {
            ImcObject.MainHand or ImcObject.OffHand => "Weapon",
            ImcObject.Monster                       => "Monster",
            ImcObject.Demihuman                     => "DemiHuman",
            _                                       => SlotInfo.IsAccessory(o.Slot) ? "Accessory" : "Equipment",
        });
        j.WriteString("EquipSlot", bodied ? "Unknown" : SlotInfo.LabelMap[o.Slot]);
        j.WriteString("BodySlot", bodied ? "Body" : "Unknown");
        j.WriteStartObject("Entry");
        j.WriteNumber("MaterialId", o.MaterialId); // 1, the v0001 folder this tool writes to, unless the item has no materials
        j.WriteNumber("DecalId", o.DecalId);
        j.WriteNumber("VfxId", o.VfxId);
        j.WriteNumber("MaterialAnimationId", o.MaterialAnimationId);
        j.WriteNumber("AttributeMask", o.AttributeMask);
        j.WriteNumber("SoundId", o.SoundId);
        j.WriteEndObject();
        j.WriteEndObject();
        j.WriteEndObject();
    }
}
