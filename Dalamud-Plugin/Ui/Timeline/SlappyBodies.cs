using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using InstantEdit.Services.BodyParts;

namespace InstantEdit.Ui.Timeline;

/// <summary>Which bodies Slappy's pairs take.</summary>
internal static class SlappyBodies
{
    // The game's customize values: Lalafell, and the grown and elderly body types (4 is a child's).
    private const byte Lalafell = 3, Races = 8, Grown = 1, Elderly = 3, Child = 4;

    /// <summary>Whether a drawn body is an adult one: a grown model (<see cref="BodyPartRaces.Allowed"/>) whose customize says neither Lalafell nor child.</summary>
    /// <param name="model">The drawn model's race code, such as 201.</param>
    public static bool Adult(int model, byte race, byte bodyType) =>
        BodyPartRaces.Allowed(model) && race is >= 1 and <= Races and not Lalafell && bodyType is Grown or Elderly;

    /// <summary>Whether customize values about to be drawn already rule the body out.</summary>
    public static bool Unfit(byte race, byte bodyType) => race == Lalafell || bodyType == Child;

    /// <summary>
    /// Whether the actor at <paramref name="index"/> is drawn with an adult body, by the drawn model and by what the character is set to; a
    /// body that can't be read isn't. Null while there is no actor, or it is between two bodies and the next isn't ruled out. Framework
    /// thread only.
    /// </summary>
    public static unsafe bool? At(IObjectTable objects, int index)
    {
        if (index < 0 || index >= objects.Length || objects[index] is not Dalamud.Game.ClientState.Objects.Types.ICharacter { Address: not 0 } actor)
            return null;
        var character = (Character*)actor.Address;
        ref var set = ref character->DrawData.CustomizeData;
        var drawn = character->GetCharacterBase();
        if (drawn == null)
            return Unfit(set.Race, set.BodyType) ? false : null;
        if (drawn->GetModelType() != CharacterBase.ModelType.Human)
            return false;
        var human = (Human*)drawn;
        return Adult(human->RaceSexId, human->Customize.Race, human->Customize.BodyType) && Adult(human->RaceSexId, set.Race, set.BodyType);
    }
}
