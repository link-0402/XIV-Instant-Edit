using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>
/// The item a manipulation changes or a model belongs to: its set (or hairstyle, or weapon body) and,
/// for gear, its slot. Every race's model of an item is that one item.
/// </summary>
internal readonly record struct MetaItem(GameRoot Root, EquipSlot? Slot)
{
    public string Label => Slot is { } slot ? $"{Root.Label} · {SlotInfo.DisplayLabelMap[slot]}" : Root.Label;

    public string Key => $"{Root.Kind}:{Root.Primary}:{Root.Secondary}:{Slot}";

    /// <summary>The item a model's game path names; null for a model no manipulation is about (a body, a file somewhere else).</summary>
    public static MetaItem? OfModel(string gamePath)
        => ModelNaming.Parse(gamePath) is { } model && model.Kind != GameModelKind.Body ? new MetaItem(ResourceNaming.RootOf(model.Path), model.Slot) : null;

    /// <summary>
    /// The item a manipulation is about; null for the kinds tied to no one item (racial scaling, global
    /// EQP, attachments, shapes, attributes) and for one that can't be read.
    /// </summary>
    public static MetaItem? Of(ParsedManipulation manipulation)
    {
        if (manipulation.Root is not { } root)
            return null;
        bool gear = root.Kind is GameRootKind.Equipment or GameRootKind.Accessory;
        EquipSlot? slot = manipulation.Type switch
        {
            MetaType.Eqdp => manipulation.Eqdp?.Slot,
            MetaType.Imc  => manipulation.Imc?.Slot,
            MetaType.Gmp  => EquipSlot.Head,
            MetaType.Eqp or MetaType.Est when gear
                => SlotInfo.TryFromPenumbra((manipulation.Json["Manipulation"] as JObject)?.Value<string>("Slot"), out var named) ? named : null,
            _ => null,
        };
        return new MetaItem(root, slot);
    }
}

/// <summary>
/// The manipulations one place has for one item, or those of its manipulations tied to no item: what
/// a Metadata node of a mod's file views stands for.
/// </summary>
internal sealed record FileMeta(OptionRef Option, MetaItem? Item, IReadOnlyList<ParsedManipulation> Rows)
{
    public string AppliesTo => Item?.Label ?? "Not one item";

    /// <summary>The rows by type: "2 EQDP · 1 IMC".</summary>
    public string Counts
        => string.Join(" · ", Rows.GroupBy(TypeLabel, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => $"{group.Count()} {group.Key}"));

    public static string TypeLabel(ParsedManipulation row) => row.Type switch
    {
        MetaType.Unknown   => row.TypeName.Length > 0 ? row.TypeName : "?",
        MetaType.GlobalEqp => "Global EQP",
        _                  => row.Type.ToString().ToUpperInvariant(),
    };
}

/// <summary>
/// What a mod's files do not say themselves, read from meta.json for the node views: the effect a gear
/// item loads in a place (its IMC rows as that place gives them), why a place can't take an effect for
/// it, and the manipulations each place has, item by item. Each is read once per scene. Dalamud-free.
/// </summary>
internal sealed class FileExtras
{
    private readonly FileSceneSource _source;
    private readonly Dictionary<OptionRef, IReadOnlyList<JsonNode?>> _overrides = new();
    private readonly Dictionary<(OptionRef Place, ItemEffectTarget Item), string?> _effects = new();
    private readonly Dictionary<(OptionRef Place, ItemEffectTarget Item), string?> _blocks = new();
    private readonly Dictionary<OptionRef, (List<FileMeta> All, Dictionary<MetaItem, FileMeta> ByItem)> _metas = new();
    private List<OptionRef>? _carriers;
    private List<OptionRef>? _imcPlaces;

    public FileExtras(FileSceneSource source) => _source = source;

    /// <summary>Whether effects are read at all: the page gives the IMC files.</summary>
    public bool ReadsEffects => _source.Imc != null;

    /// <summary>Every place of the mod, the default files first.</summary>
    public IReadOnlyList<OptionRef> Carriers => _carriers ??= _source.Meta.FileCarriers().ToList();

    /// <summary>The default files and every place with an IMC edit of its own: the places an item's effect can differ in.</summary>
    public IReadOnlyList<OptionRef> ImcPlaces
        => _imcPlaces ??= Carriers.Where(place => place.IsDefault || _source.Meta.Manipulations(place).Any(m => (string?)m["Type"] == "Imc")).ToList();

    /// <summary>
    /// The game path of the effect file the item loads in <paramref name="place"/> (the lowest effect id of
    /// its IMC rows there, as the effect window reads a mod); null when it has none, or no IMC file is read.
    /// </summary>
    public string? EffectPath(OptionRef place, ItemEffectTarget item)
    {
        if (_source.Imc is not { } imc)
            return null;
        if (!_effects.TryGetValue((place, item), out var path))
        {
            if (!_overrides.TryGetValue(place, out var overrides))
                _overrides[place] = overrides = ItemEffectModWrite.Overrides(_source.Meta, place);
            _effects[(place, item)] = path = SetupEffects.OfItem(_source.Meta, place, item, imc(place, item), overrides)?.GamePath;
        }
        return path;
    }

    /// <summary>Why <paramref name="place"/> can't take an effect for the item (<see cref="ItemEffectModWrite.Problem"/>), or null.</summary>
    public string? Block(OptionRef place, ItemEffectTarget item)
    {
        if (!_blocks.TryGetValue((place, item), out var block))
            _blocks[(place, item)] = block = ItemEffectModWrite.Problem(_source.Meta, place, item);
        return block;
    }

    /// <summary>The manipulations of a place, item by item in the order meta.json lists them, those tied to no item last.</summary>
    public IReadOnlyList<FileMeta> MetaOf(OptionRef place) => Read(place).All;

    /// <summary>The manipulations a place has for one item, or null when it has none.</summary>
    public FileMeta? MetaOf(OptionRef place, MetaItem item) => Read(place).ByItem.GetValueOrDefault(item);

    /// <summary>The id of the node that stands for a place's rows for one item.</summary>
    public static string CardId(FileMeta meta) => $"meta|{meta.Option.Serialize()}|{meta.Item?.Key ?? "none"}";

    private (List<FileMeta> All, Dictionary<MetaItem, FileMeta> ByItem) Read(OptionRef place)
    {
        if (_metas.TryGetValue(place, out var read))
            return read;
        var rows = new Dictionary<MetaItem, List<ParsedManipulation>>();
        var order = new List<MetaItem>();
        var loose = new List<ParsedManipulation>();
        foreach (var json in _source.Meta.Manipulations(place))
        {
            var row = MetaManipulations.Parse(json);
            if (MetaItem.Of(row) is not { } item)
            {
                loose.Add(row);
                continue;
            }
            if (!rows.TryGetValue(item, out var list))
            {
                rows[item] = list = new List<ParsedManipulation>();
                order.Add(item);
            }
            list.Add(row);
        }
        var byItem = order.ToDictionary(item => item, item => new FileMeta(place, item, rows[item]));
        var all = order.Select(item => byItem[item]).ToList();
        if (loose.Count > 0)
            all.Add(new FileMeta(place, null, loose));
        return _metas[place] = (all, byItem);
    }
}
