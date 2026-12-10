using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>The effect an item of an open mod has today, for the Effect node of its set-up. Dalamud-free.</summary>
internal static class SetupEffects
{
    /// <summary>
    /// The effect file a gear model's item loads in <paramref name="option"/>: the one the lowest effect id of
    /// its IMC rows names, as the effect window reads a mod (<c>ItemEffectService.ReadMod</c>), and whether
    /// only the game has that file. <paramref name="imc"/> gives the IMC file the rows are read from (the
    /// mod's own, else the game's). Null for a model no IMC effect belongs to (a weapon, a feature), an item
    /// without an effect, or an IMC file that can't be read.
    /// </summary>
    public static SetupEffect? OfMod(PenumbraModMeta meta, OptionRef option, string modelGamePath, Func<ItemEffectTarget, byte[]?> imc)
        => ItemEffectTarget.FromModel(modelGamePath) is { } target ? OfItem(meta, option, target, imc(target)) : null;

    /// <summary>
    /// As <see cref="OfMod"/>, for a gear item and the IMC file its rows are read from. <paramref name="overrides"/> are the
    /// place's IMC edits (<see cref="ItemEffectModWrite.Overrides"/>) when the caller has read them already.
    /// </summary>
    public static SetupEffect? OfItem(PenumbraModMeta meta, OptionRef option, ItemEffectTarget target, byte[]? imc, IReadOnlyList<JsonNode?>? overrides = null)
    {
        if (imc == null || ItemEffectRows.From(target, imc, overrides ?? ItemEffectModWrite.Overrides(meta, option)) is not { } rows
            || rows.Ids.FirstOrDefault() is not (> 0 and var id))
            return null;
        var path = target.EffectPath(id);
        return new SetupEffect(path, FromGame: !(meta.TryGetFile(option, path, out _) || meta.TryGetFile(OptionRef.Default, path, out _)));
    }
}
