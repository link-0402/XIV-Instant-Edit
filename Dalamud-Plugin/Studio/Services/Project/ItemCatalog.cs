using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services.Project;

/// <summary>The game's items as the mod reader asks for them: which item a model set is, which emote plays a timeline.</summary>
internal interface IItemCatalog
{
    /// <summary>Items and weapons are read, and the emote list is read or failed, so what the lookups say now is final.</summary>
    bool Ready { get; }

    /// <summary>The item with the lowest row id that uses that set in that slot.</summary>
    GameDataService.GameItem? Gear(EquipSlot slot, ushort setId);

    /// <summary>The weapon that uses that model, main hand first.</summary>
    WeaponModel? Weapon(ushort id, ushort body);

    /// <summary>The minion, else the mount, that uses a monster model or a demihuman model's part.</summary>
    CreatureModel? Creature(GameModelKind kind, ushort id, ushort body, EquipSlot? part);

    /// <summary>The emote or timeline with the lowest key that plays that timeline.</summary>
    AnimationTarget? AnimationFor(string timelineKey);

    /// <summary>Whether the game has that body or face for its race: a mod's file for another one replaces nothing.</summary>
    bool Has(FeatureSubject feature);

    /// <summary>What a saved key stands for (an added item's).</summary>
    PortSubject? Subject(uint key);
}
