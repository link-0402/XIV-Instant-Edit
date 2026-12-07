using System.Text.Json;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// An Imc meta edit: the entry of <paramref name="Variant"/> of set <paramref name="Set"/>. A weapon edit (the default,
/// <c>ObjectType</c> Weapon, <c>EquipSlot</c> and <c>BodySlot</c> Unknown) names its body in <paramref name="Body"/>; a
/// gear edit (<see cref="Gear"/>) names Penumbra's object type and equip slot instead and has no body. Field names follow
/// Penumbra's meta_imc schema. <paramref name="Remove"/> marks an edit to take out, as <c>AtchManipulation</c> does.
/// </summary>
internal sealed record ImcManipulation(ushort Set, ushort Body, byte Variant, byte MaterialId, byte DecalId, ushort AttributeMask,
    byte SoundId, byte VfxId, byte MaterialAnimationId, bool Remove = false, byte ObjectType = ImcManipulation.Weapon, byte EquipSlot = 0)
{
    /// <summary>Penumbra's object type values for IMC identifiers.</summary>
    internal const byte Weapon = 13, Equipment = 11, Accessory = 3;

    /// <summary>
    /// An edit of a gear entry: Equipment or Accessory by <paramref name="accessory"/>, in Penumbra's equip slot
    /// <paramref name="equipSlot"/> (Head 3, Body 4, Hands 5, Legs 7, Feet 8, Ears 9, Neck 10, Wrists 11, RFinger 12, LFinger 14).
    /// </summary>
    internal static ImcManipulation Gear(ushort set, byte variant, bool accessory, byte equipSlot, byte materialId, byte decalId,
        ushort attributeMask, byte soundId, byte vfxId, byte materialAnimationId) =>
        new(set, 0, variant, materialId, decalId, attributeMask, soundId, vfxId, materialAnimationId,
            ObjectType: accessory ? Accessory : Equipment, EquipSlot: equipSlot);

    /// <summary>The edit as meta.json carries it, compact: the entry, then the identifier.</summary>
    internal string Json()
    {
        using var stream = new MemoryStream();
        using (var j = new Utf8JsonWriter(stream))
        {
            j.WriteStartObject();
            j.WriteString("Type", "Imc");
            j.WriteStartObject("Manipulation");
            j.WriteStartObject("Entry");
            j.WriteNumber("MaterialId", MaterialId);
            j.WriteNumber("DecalId", DecalId);
            j.WriteNumber("VfxId", VfxId);
            j.WriteNumber("MaterialAnimationId", MaterialAnimationId);
            j.WriteNumber("AttributeMask", AttributeMask);
            j.WriteNumber("SoundId", SoundId);
            j.WriteEndObject();
            j.WriteNumber("PrimaryId", Set);
            j.WriteNumber("SecondaryId", Body);
            j.WriteNumber("Variant", Variant);
            j.WriteString("ObjectType", InstantEdit.Services.Animations.AnimationMetadata.ObjectTypeName(ObjectType));
            j.WriteString("EquipSlot", EquipSlot == 0 ? "Unknown" : InstantEdit.Services.Animations.AnimationMetadata.EquipSlotName(EquipSlot));
            j.WriteString("BodySlot", "Unknown");
            j.WriteEndObject();
            j.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
