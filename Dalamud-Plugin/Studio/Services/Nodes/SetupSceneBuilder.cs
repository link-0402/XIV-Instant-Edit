using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>What a set-up node stands for when it has no <see cref="Target"/> of its own.</summary>
internal enum SetupPartKind { Effect, AddRace, AddMaterial, KeptMaterial, AddEffect }

/// <summary>
/// The tag of a set-up node without a <see cref="Target"/>: the effect the mod or the game has for the
/// item, an add node, or a material a model keeps as it is (<see cref="GamePath"/>). Every other set-up
/// node is tagged with the <see cref="Target"/> it selects; an effect set up here is one of them.
/// </summary>
internal readonly record struct SetupPart(SetupPartKind Kind, uint Item, string GamePath = "");

/// <summary>An item's effect as it is today: its file's game path, and whether only the game has it.</summary>
internal sealed record SetupEffect(string GamePath, bool FromGame = false);

/// <summary>What a set-up scene needs that only the game's data or the open mod knows, as delegates so the scenes build offline.</summary>
internal sealed record SetupSource
{
    /// <summary>A local .mdl's material per mesh of its first LOD (<c>StudioHost.ModelFiles.Read</c>).</summary>
    public required Func<string, ModelFileFacts> ModelFacts { get; init; }

    /// <summary>The race a model's materials are named for (<c>GameDataService.MaterialRaceFor</c>).</summary>
    public required Func<PortSubject, RaceGender, RaceGender> MaterialRace { get; init; }

    /// <summary>Whether the game has a file at a game path (<c>GameDataService.Exists</c>).</summary>
    public Func<string, bool> GameHas { get; init; } = _ => false;

    /// <summary>An open mod: whether the mod has a file at a game path. Null in the build window.</summary>
    public Func<string, bool>? ModHas { get; init; }

    /// <summary>An open mod: the effect an item has there today without one set up here (the mod's file, or the game's), or null.</summary>
    public Func<PortItem, SetupEffect?>? EffectOf { get; init; }

    /// <summary>The races the game has a model of the item for (<c>GameDataService.GetNativeRaces</c>), for the chips.</summary>
    public Func<PortSubject, IReadOnlySet<RaceGender>>? NativeRaces { get; init; }
}

/// <summary>
/// An item's set-up as nodes, and the build window's options and groups as what Build will make.
///
/// An item's scene has one model node per race model, each with a socket per material its file names
/// ("1 top_a"), wired to the material each mesh of that name resolves to as the model inspector's
/// mesh table resolves it: one of the item's materials (automatic or picked), another item's material
/// (a shared link, drawn from elsewhere), or the file's own material kept as it is (the game's, the
/// body mod's, the mod's, or missing). Material nodes have a socket per texture slot; a slot that
/// reads another slot's file (<see cref="TextureSlot.SharedGamePath"/>) points at that slot's node, and
/// only a slot reading what nothing in the pack writes gets a node of its own. Then Metadata (gear and
/// hair), the item's effect (the one set up here, else the mod's or the game's, else for gear the node
/// that adds one), and the add nodes.
///
/// Node ids come from the target a tile selects (<see cref="IdOf"/>); a scene of several items puts the
/// item's key before them (<see cref="InPack"/>). Dalamud-free.
/// </summary>
internal static class SetupSceneBuilder
{
    public const string MetadataId = "meta", EffectId = "effect", AddRaceId = "add|race", AddMaterialId = "add|material", AddEffectId = "add|effect",
        ItemId = "item";

    /// <summary>The scene keys folds are kept under.</summary>
    public static string ItemKey(uint item) => $"item|{item}";
    public static string PlaceKey(string place) => "place|" + place;
    public static string GroupKey(Guid group) => $"group|{group:D}";

    /// <summary>A node's id in its item's scene, from the target its tile selects: "model0", "mat1", "tex1.0"; "item" for a whole item.</summary>
    public static string IdOf(Target target) => target.Kind switch
    {
        TargetKind.Model    => $"model{target.Index}",
        TargetKind.Material => $"mat{target.Index}",
        TargetKind.Texture  => $"tex{target.Index}.{target.SubIndex}",
        TargetKind.Meta     => MetadataId,
        TargetKind.Effect   => EffectId,
        _                   => ItemId,
    };

    /// <summary>A node's id in a scene of several items: the item's key, then its id in the item's scene.</summary>
    public static string InPack(uint item, string id) => $"{item}|{id}";

    /// <summary>A material a model keeps as it is, by its game path.</summary>
    public static string KeptId(string gamePath) => "kept|" + PathNormalizer.GamePath(gamePath);

    /// <summary>One file of a slot of variants, in the options and groups: the slot's id and the name its option is made for.</summary>
    public static string VariantId(string slotId, string key) => slotId + VariantMark + key;

    private const string VariantMark = "|v|";

    /// <summary>An option's own copy of a part that has no entry of its own (a slot's file, the item's metadata): the part's id and the place.</summary>
    public static string ChangeId(string partId, string place) => partId + ChangeMark + place;

    private const string ChangeMark = "|in|";

    /// <summary>What an option's view says while the option changes nothing of what it shows.</summary>
    public const string NothingChanged = "Nothing changed in this option. Tick Whole chain to see what is underneath.";

    /// <summary>How a group's options are picked, as the build window says it.</summary>
    public static string KindLabel(PackGroup group) => group.Imc != null ? "IMC attributes" : group.Combining ? "combining" : group.Multi ? "pick any" : "pick one";

    /// <summary>Where a node's place chip or "Go to" leads: an option (or the default files), or another item.</summary>
    public static Target? TargetOf(NodePlace place)
    {
        if (place.Key.StartsWith(OptionPrefix, StringComparison.Ordinal))
            return Target.ForPackOption(place.Key[OptionPrefix.Length..]);
        if (place.Key.StartsWith(ItemPrefix, StringComparison.Ordinal) && uint.TryParse(place.Key[ItemPrefix.Length..], out var item))
            return new Target(TargetKind.Item, item);
        return null;
    }

    private const string OptionPrefix = "opt:", ItemPrefix = "item:";

    /// <summary>A place of the pack as nodes name it.</summary>
    public static NodePlace PlaceOf(PortSession session, string place)
        => new(OptionPrefix + place, session.Label(place), session.Find(place)?.Option.Name ?? "Default files");

    /// <summary>An item as nodes name it: where another item's node lives, and whose a chain of an option is.</summary>
    public static NodePlace PlaceOf(PortItem item) => new(ItemPrefix + item.Key, item.Subject.DisplayName, item.Subject.DisplayName);

    /// <summary>
    /// The node a target names: the node tagged with it (the one in use among copies first); for a slot
    /// that reads another slot's file, the node its socket points at. Null when the scene has none.
    /// </summary>
    public static string? Find(NodeScene scene, Target target)
    {
        NodeCard? found = null;
        foreach (var card in scene.Cards)
        {
            if (card.Tag is not Target tag || tag != target)
                continue;
            if (card.Origin == NodeOrigin.Here && (card.CopiesKey == null || card.Wins))
                return card.Id;
            found ??= card;
        }
        if (found != null)
            return found.Id;
        if (target.Kind == TargetKind.Texture
            && scene.Cards.FirstOrDefault(card => card.Tag is Target { Kind: TargetKind.Material } m && m.Item == target.Item && m.Index == target.Index) is { } material
            && target.SubIndex >= 0 && target.SubIndex < material.Sockets.Count && !material.Sockets[target.SubIndex].Placeholder)
            return material.Sockets[target.SubIndex].To.FirstOrDefault();
        return null;
    }

    /// <summary>The texture slot behind a material node's socket, or null for its "+ Texture slot" row and any other node's socket.</summary>
    public static Target? SlotOf(NodeCard card, int socket)
        => card.Tag is Target { Kind: TargetKind.Material } material && socket >= 0 && socket < card.Sockets.Count && !card.Sockets[socket].Placeholder
            ? new Target(TargetKind.Texture, material.Item, material.Index, socket)
            : null;

    /// <summary>
    /// What a click on a node of <paramref name="item"/>'s set-up selects, which is what the inspector then
    /// shows: the node's own part of the item; on the row of a slot that reads another slot's file (it has
    /// no node of its own), that slot; a material a model keeps, the first of the item's models that keeps it
    /// (its mesh table sets what a mesh uses); for anything else that is not a part of this item (another
    /// item's node, the mod's or the game's effect, an add node), the item itself. Never another item's
    /// part: the item shown follows the selection.
    /// </summary>
    public static Target SelectionFor(PortItem item, NodeScene scene, NodeCard card, int socket, PortSession session)
    {
        if (SetupActions.ForSocket(card, socket, scene, session).Count > 0 && SlotOf(card, socket) is { } slot)
            return slot;
        if (card.Tag is SetupPart { Kind: SetupPartKind.KeptMaterial }
            && scene.Cards.FirstOrDefault(model => model.Origin is not (NodeOrigin.Elsewhere or NodeOrigin.Beneath) && model.Tag is Target { Kind: TargetKind.Model } own && own.Item == item.Key
                                                   && model.Targets.Contains(card.Id))?.Tag is Target keeps)
            return keeps;
        return card.Origin != NodeOrigin.Elsewhere && card.Tag is Target own && own.Item == item.Key ? own : new Target(TargetKind.Item, item.Key);
    }

    /// <summary>
    /// What a click on a node of an option's view (<see cref="ForOptionView"/>) selects: the node's part (on a slot's row
    /// without a node of its own, that slot) with the place viewed, so the inspector edits the option's own part and draws
    /// one from underneath read only (<see cref="PortSession.SelectIn"/>). Null for a node of no item's part, and for a whole
    /// item's node (an animation's, one with nothing set up): the option stays selected, as in the default files.
    /// </summary>
    public static (Target Target, string Place, string? From)? PickIn(NodeScene scene, NodeCard card, int socket, PortSession session)
    {
        if (scene.Viewed is not { } viewed || card.Origin == NodeOrigin.Elsewhere || card.Tag is not Target { Kind: not TargetKind.Item } target || session.FindItem(target.Item) == null)
            return null;
        if ((SetupActions.ForSocket(card, socket, scene, session).Count > 0 ? SlotOf(card, socket) : null) is { } slot)
            return (slot, viewed, null);
        // A node from underneath says where it comes from: another option's own file for a slot, or its own metadata rows.
        string? from = card.From?.Key is { } key && key.StartsWith(OptionPrefix, StringComparison.Ordinal) ? key[OptionPrefix.Length..] : null;
        return (target, viewed, from);
    }

    /// <summary>
    /// The options that have their own copy of the part <paramref name="target"/> names, or their own file for it: a model
    /// of its race, a material of its name, the slot's file, the item's metadata. The default files are not among them, but for
    /// the rows of an item in an option.
    /// </summary>
    public static List<string> ChangedIn(PortSession session, PortItem item, Target target)
    {
        IEnumerable<string> places = target.Kind switch
        {
            TargetKind.Model when target.Index >= 0 && target.Index < item.Models.Count
                => item.Models.Where(m => m.RaceGender == item.Models[target.Index].RaceGender && session.IsCopy(item, m)).Select(m => session.PlaceOf(item, m)),
            TargetKind.Material when target.Index >= 0 && target.Index < item.Materials.Count
                => item.Materials.Where(m => string.Equals(m.Name, item.Materials[target.Index].Name, StringComparison.OrdinalIgnoreCase) && session.IsCopy(item, m))
                    .Select(m => session.PlaceOf(item, m)),
            TargetKind.Texture when target.Index >= 0 && target.Index < item.Materials.Count
                                    && target.SubIndex >= 0 && target.SubIndex < item.Materials[target.Index].Textures.Count
                => item.Materials[target.Index].Textures[target.SubIndex].Changes.Where(change => session.Exists(change.Place)).Select(change => change.Place),
            TargetKind.Meta => session.MetaPlacesOf(item).Select(rows => rows.Place),
            _ => [],
        };
        return places.Where(place => place.Length > 0 || target.Kind == TargetKind.Meta).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// A texture slot as <see cref="KeyOf"/> names it: its material's name and its type, and only for a second slot of
    /// the same type in that material, which one of them it is.
    /// </summary>
    private static string TextureKey(MaterialSetup material, int slot)
    {
        var type = material.Textures[slot].Type;
        int earlier = material.Textures.Take(slot).Count(other => other.Type == type);
        return $"tex|{material.Name.ToLowerInvariant()}|{type}" + (earlier > 0 ? "|" + earlier : string.Empty);
    }

    /// <summary>The options other than <paramref name="place"/> that change a node's part, as nodes name them; empty for a node of no item's part.</summary>
    private static List<NodePlace> ChangedBy(PortSession session, PortItem item, object? tag, string? place)
        => tag is Target target
            ? ChangedIn(session, item, target).Where(other => !string.Equals(other, place, StringComparison.OrdinalIgnoreCase)).Select(other => PlaceOf(session, other)).ToList()
            : [];

    /// <summary>
    /// Which part of an item a node of a scene of several items is, among the copies places have of it: a race's model, a
    /// material by name, a texture slot by its material's name and its type (<see cref="TextureKey"/>), the item's metadata, its effect, the item itself. Null for
    /// what Build writes nowhere (a kept file, another item's part).
    /// </summary>
    private static string? KeyOf(PortItem item, Part part) => part.Place == null ? null : part.Tag switch
    {
        Target { Kind: TargetKind.Model } t when t.Index >= 0 && t.Index < item.Models.Count
            => "model|" + item.Models[t.Index].RaceGender.RaceCode,
        Target { Kind: TargetKind.Material } t when t.Index >= 0 && t.Index < item.Materials.Count
            => "mat|" + item.Materials[t.Index].Name.ToLowerInvariant(),
        Target { Kind: TargetKind.Texture } t when t.Index >= 0 && t.Index < item.Materials.Count
                                                   && t.SubIndex >= 0 && t.SubIndex < item.Materials[t.Index].Textures.Count
            => TextureKey(item.Materials[t.Index], t.SubIndex),
        Target { Kind: TargetKind.Meta } => "meta",
        Target { Kind: TargetKind.Effect } or SetupPart { Kind: SetupPartKind.Effect } => "effect",
        Target { Kind: TargetKind.Item } => "item",
        _ => null,
    };

    /// <summary>
    /// The file a node of one variant stands for (a slot of variants in an option or a group has one node
    /// per file), or null for any other node.
    /// </summary>
    public static string? VariantFileOf(NodeCard card, PortSession session)
    {
        int at = card.Id.LastIndexOf(VariantMark, StringComparison.Ordinal);
        if (at < 0 || card.Tag is not Target target || session.FindItem(target.Item) is not { } item)
            return null;
        object? slot = target.Kind switch
        {
            TargetKind.Model when target.Index >= 0 && target.Index < item.Models.Count => item.Models[target.Index],
            TargetKind.Texture when target.Index >= 0 && target.Index < item.Materials.Count
                                    && target.SubIndex >= 0 && target.SubIndex < item.Materials[target.Index].Textures.Count
                => item.Materials[target.Index].Textures[target.SubIndex],
            _ => null,
        };
        if (slot == null)
            return null;
        var files = session.VariantFiles(slot);
        var keys = session.VariantKeysOf(slot);
        var key = card.Id[(at + VariantMark.Length)..];
        return files.FirstOrDefault(file => keys[file] == key);
    }

    /// <summary>
    /// Everything of a scene that is drawn or acted on, as one string: two scenes built from an unchanged
    /// set-up have the same, so a page can keep the scene it has (and what was arranged for it).
    /// </summary>
    public static string Signature(NodeScene scene)
    {
        const char sep = '\u001f';
        static string Place(NodePlace? place) => place == null ? string.Empty : $"{place.Key}{sep}{place.Label}{sep}{place.Short}{sep}{place.On}";

        var text = new StringBuilder();
        text.AppendJoin(sep, scene.Kind, scene.Key, scene.Draft, scene.Note, scene.Viewed).Append('\n').AppendJoin(sep, scene.Tops).Append('\n');
        foreach (var card in scene.Cards)
        {
            text.AppendJoin(sep, card.Id, card.Kind, card.Column, card.Title, card.Sub, card.Origin, Place(card.From), card.CopiesKey, card.Wins,
                card.FoldedByDefault, card.RefusesWire, card.Tag, Place(card.OnlyIn));
            if (card.OutrankedBy is { } outranked)
                text.Append('\u001c').Append(outranked.Group).Append(sep).Append(Place(outranked.Winner)).Append(sep).AppendJoin(sep, outranked.With.Select(with => Place(with)));
            foreach (var place in card.Places)
                text.Append('\u001e').Append(Place(place));
            foreach (var place in card.ChangedBy)
                text.Append('\u001b').Append(Place(place));
            foreach (var socket in card.Sockets)
                text.Append('\u001d').AppendJoin(sep, socket.Label, socket.Note, socket.NoteIsProblem, socket.Placeholder, socket.Takes, socket.Slot)
                    .Append(sep).AppendJoin(',', socket.To);
            text.Append('\n');
        }
        return text.ToString();
    }

    // ── Scenes ───────────────────────────────────────────────────────────────

    /// <summary>One item's set-up: what the tiles of <c>ItemSetupView</c> show, as nodes.</summary>
    public static NodeScene ForItem(PortItem item, PortSession session, SetupSource source)
    {
        var chain = new Chain(item, session, source, split: false);
        var pointed = chain.Parts.SelectMany(part => part.Sockets.SelectMany(socket => socket.To)).ToHashSet(StringComparer.Ordinal);
        var scene = new NodeScene { Kind = NodeSceneKind.Item, Key = ItemKey(item.Key), Draft = !session.ForMod };
        foreach (var part in chain.Parts)
        {
            var own = part.Tag is Target target ? OwnPlace(session, item, target) : null;
            scene.Add(Card(part, part.Id, id => id, part.Origin, part.From, [], null, false, part.Folded, null,
                    changedBy: part.Origin == NodeOrigin.Here ? ChangedBy(session, item, part.Tag, own) : null),
                top: part.Kind == NodeKind.Model || !pointed.Contains(part.Id));
        }
        return scene;
    }

    /// <summary>The place a part of an item goes into.</summary>
    private static string OwnPlace(PortSession session, PortItem item, Target target) => target.Kind switch
    {
        TargetKind.Model when target.Index >= 0 && target.Index < item.Models.Count => session.PlaceOf(item, item.Models[target.Index]),
        TargetKind.Material when target.Index >= 0 && target.Index < item.Materials.Count => session.PlaceOf(item, item.Materials[target.Index]),
        TargetKind.Texture when target.Index >= 0 && target.Index < item.Materials.Count
                                && target.SubIndex >= 0 && target.SubIndex < item.Materials[target.Index].Textures.Count
            => session.PlaceOf(item, item.Materials[target.Index], item.Materials[target.Index].Textures[target.SubIndex]),
        _ => session.PlaceOf(item),
    };

    /// <summary>
    /// What Build puts into one place (an option, or the default files with <see cref="PackPlace.Default"/>):
    /// each item's chain that has something there, what leads to it from elsewhere and the textures beside
    /// it. Chains after the first start folded.
    /// </summary>
    public static NodeScene ForPlace(string place, PortSession session, SetupSource source)
        => Pack(session, source, NodeSceneKind.Option, PlaceKey(place), new HashSet<string>(StringComparer.Ordinal) { place },
            string.IsNullOrEmpty(place) ? "Nothing in the default files yet." : NothingChanged);

    /// <summary>What Build puts into a group's options, each node naming the option it goes into.</summary>
    public static NodeScene ForGroup(PackGroup group, PortSession session, SetupSource source)
        => Pack(session, source, NodeSceneKind.Group, GroupKey(group.Id),
            group.Options.Select(option => PackPlace.Of(group.Id, option.Id)).ToHashSet(StringComparer.Ordinal),
            group.Imc != null ? PortSession.NoFiles : group.Options.Count == 0 ? "No options yet" : "Nothing added yet");

    /// <summary>
    /// What an option could change, as Penumbra applies it while the option is on: every item with a part in a place that
    /// can be on with it (<see cref="PlacePrecedence.Together"/>), each part once. Per part (a race's model, a material, a
    /// texture slot, the item's metadata; see <see cref="KeyOf"/>), of the copies the places on with the option have:
    /// the option's own, as its own node, with "Only in" when others have the part too and the group that wins over it
    /// (<see cref="NodeCard.OutrankedBy"/>); else the copy that applies with <paramref name="picks"/> on (the viewed option
    /// on, its pick-one siblings off), the top one when none is on, as <see cref="NodeOrigin.Beneath"/> with the others as
    /// hidden copies and the options that change it (<see cref="NodeCard.ChangedBy"/>). The parts of pick-one siblings never show.
    /// </summary>
    /// <param name="picks">The places on: <see cref="PlacePrecedence.DraftPicks"/> in the build window, the collection's settings in a mod.</param>
    public static NodeScene ForOptionView(string place, PortSession session, SetupSource source, PlacePrecedence precedence, IEnumerable<string> picks)
    {
        var on = precedence.SeenFrom(place, picks);
        var cards = new List<(NodeCard Card, bool Top)>();
        var stubs = new List<NodeCard>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int chains = 0;
        bool own = false;
        bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        foreach (var item in session.Items)
        {
            var chain = new Chain(item, session, source, split: true);
            var byId = chain.Parts.ToDictionary(part => part.Id, StringComparer.Ordinal);
            var keys = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in chain.Parts)
                if (KeyOf(item, part) is { } key)
                    keys[part.Id] = key;
                else if (Same(part.Place, place))
                    keys[part.Id] = "own|" + part.Id;   // no copies elsewhere (an item with nothing set up, an animation, its effect): the option's own
            var together = chain.Parts.Where(part => keys.ContainsKey(part.Id) && precedence.Together(part.Place!, place)).ToList();
            if (together.Count == 0)
                continue;
            chains++;

            // Per part: the node shown for it, and how each copy of it is drawn.
            var shown = new Dictionary<string, string>(StringComparer.Ordinal);
            var plan = new Dictionary<string, (NodeOrigin Origin, NodePlace? From, string? Copies, bool Wins, NodePlace? OnlyIn, NodeOutranked? Outranked, List<NodePlace>? ChangedBy)>(StringComparer.Ordinal);
            foreach (var same in together.GroupBy(part => keys[part.Id], StringComparer.Ordinal))
            {
                var candidates = same.ToList();
                var mine = candidates.FirstOrDefault(part => Same(part.Place, place));
                if (mine != null)
                {
                    own = true;
                    shown[same.Key] = mine.Id;
                    var others = candidates.Where(part => !Same(part.Place, place)).Select(part => part.Place!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var over = others.Where(other => precedence.Outranks(other, place)).ToList();
                    NodeOutranked? outranked = null;
                    if (over.Count > 0)
                    {
                        var winner = precedence.Ranked(over)[0];
                        var group = precedence.GroupOf(winner);
                        outranked = new NodeOutranked(group?.Name ?? string.Empty,
                            over.Where(other => precedence.GroupOf(other) == group).Select(other => PlaceOf(session, other)).ToList(), PlaceOf(session, winner));
                    }
                    plan[mine.Id] = (mine.Origin, null, null, false, others.Count > 0 ? PlaceOf(session, place) : null, outranked, null);
                    continue;
                }

                // Nothing of its own: the copy that applies with the picks, else the top one.
                var live = candidates.Where(part => on.Contains(part.Place!)).Select(part => part.Place!).ToList();
                var top = precedence.Ranked(live.Count > 0 ? live : candidates.Select(part => part.Place!))[0];
                var applies = candidates.First(part => Same(part.Place, top));
                shown[same.Key] = applies.Id;
                string? copies = candidates.Count > 1 ? InPack(item.Key, "under|" + same.Key) : null;
                var changedBy = candidates.Where(part => part != applies && part.Place!.Length > 0).Select(part => part.Place!)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Select(other => PlaceOf(session, other)).ToList();
                foreach (var candidate in candidates)
                    plan[candidate.Id] = (candidate.Origin is NodeOrigin.Here or NodeOrigin.Empty ? NodeOrigin.Beneath : candidate.Origin,
                        PlaceOf(session, candidate.Place!) with { On = on.Contains(candidate.Place!) }, copies, candidate == applies, null, null,
                        candidate == applies ? changedBy : null);
            }

            // A socket points at the node shown for the part it names; what Build writes nowhere comes along where a shown node points at it.
            string Shown(string id) => keys.TryGetValue(id, out var key) && shown.TryGetValue(key, out var to) ? to : id;
            var included = new HashSet<string>(plan.Keys, StringComparer.Ordinal);
            var queue = new Queue<string>(plan.Keys);
            while (queue.Count > 0)
                foreach (var to in byId[queue.Dequeue()].Sockets.SelectMany(socket => socket.To).Select(Shown))
                    if (byId.TryGetValue(to, out var next) && !keys.ContainsKey(to) && included.Add(to))
                        queue.Enqueue(to);

            string Map(string id) => byId.TryGetValue(id, out var part) && part.Foreign ? id : InPack(item.Key, id);
            var inScene = included.Select(Map).ToHashSet(StringComparer.Ordinal);
            var pointed = included.SelectMany(id => byId[id].Sockets.SelectMany(socket => socket.To)).Select(Shown).Where(included.Contains).ToHashSet(StringComparer.Ordinal);
            foreach (var part in chain.Parts.Where(part => included.Contains(part.Id)))
            {
                bool top = !pointed.Contains(part.Id);
                bool folded = part.Folded || chains > 1 && top;
                var card = plan.TryGetValue(part.Id, out var how)
                    ? Card(part, Map(part.Id), id => Map(Shown(id)), how.Origin, how.From, [], how.Copies, how.Wins, folded, null, inScene.Contains,
                        how.OnlyIn, how.Outranked, how.ChangedBy)
                    : Card(part, Map(part.Id), id => Map(Shown(id)), part.Origin, part.From, [], null, false, folded, null, inScene.Contains);
                if (part.Foreign)
                    stubs.Add(card);
                else if (ids.Add(card.Id))
                    cards.Add((card, top));
            }
        }

        foreach (var stub in stubs)
            if (ids.Add(stub.Id))
                cards.Add((stub, false));

        var scene = new NodeScene { Kind = NodeSceneKind.Option, Key = PlaceKey(place), Draft = !session.ForMod, Note = own ? null : NothingChanged, Viewed = place };
        foreach (var (card, top) in cards)
            scene.Add(card, top);
        return scene;
    }

    private static NodeScene Pack(PortSession session, SetupSource source, NodeSceneKind kind, string key, HashSet<string> scope, string emptyNote)
    {
        var cards = new List<(NodeCard Card, bool Top)>();
        var stubs = new List<NodeCard>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int chains = 0;
        foreach (var item in session.Items)
        {
            var chain = new Chain(item, session, source, split: true);
            var byId = chain.Parts.ToDictionary(part => part.Id, StringComparer.Ordinal);
            var parents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var part in chain.Parts)
                foreach (var to in part.Sockets.SelectMany(socket => socket.To).Distinct(StringComparer.Ordinal))
                {
                    if (!parents.TryGetValue(to, out var list))
                        parents[to] = list = new List<string>();
                    list.Add(part.Id);
                }

            bool InScope(Part part) => part.Place != null && scope.Contains(part.Place);
            var inScope = chain.Parts.Where(InScope).ToList();
            if (inScope.Count == 0)
                continue;

            // What is there, what it leads to, what leads to it, and the textures beside a texture that is there.
            var included = new HashSet<string>(StringComparer.Ordinal);
            void Down(string id)
            {
                if (!byId.TryGetValue(id, out var part) || !included.Add(id))
                    return;
                foreach (var to in part.Sockets.SelectMany(socket => socket.To))
                    Down(to);
            }
            void Up(string id)
            {
                foreach (var parent in parents.GetValueOrDefault(id) ?? [])
                    if (included.Add(parent))
                        Up(parent);
            }
            foreach (var part in inScope)
                Down(part.Id);
            foreach (var part in inScope)
                Up(part.Id);
            foreach (var part in inScope.Where(part => part.Kind == NodeKind.Texture))
                foreach (var parent in parents.GetValueOrDefault(part.Id) ?? [])
                    foreach (var sibling in byId[parent].Sockets.SelectMany(socket => socket.To))
                        Down(sibling);

            chains++;
            string Map(string id) => byId.TryGetValue(id, out var part) && part.Foreign ? id : InPack(item.Key, id);
            foreach (var part in chain.Parts.Where(part => included.Contains(part.Id)))
            {
                bool here = InScope(part);
                var origin = part.Place == null ? part.Origin : here ? NodeOrigin.Here : NodeOrigin.Elsewhere;
                var from = part.Place == null ? part.From : here ? null : PlaceOf(session, part.Place);
                List<NodePlace> places = kind == NodeSceneKind.Group && here ? [PlaceOf(session, part.Place!)] : [];

                string? copies = null;
                bool wins = false;
                if (part.Copies != null)
                {
                    var same = chain.Parts.Where(p => p.Copies == part.Copies && included.Contains(p.Id)).ToList();
                    if (same.Any(p => !InScope(p)))
                    {
                        copies = InPack(item.Key, part.Copies);
                        wins = here || !same.Any(InScope) && same[0] == part;
                    }
                }

                bool top = !(parents.GetValueOrDefault(part.Id) ?? []).Any(included.Contains);
                var card = Card(part, Map(part.Id), Map, origin, from, places, copies, wins, part.Folded || chains > 1 && top, included,
                    changedBy: here ? ChangedBy(session, item, part.Tag, part.Place) : null);
                if (part.Foreign)
                    stubs.Add(card);
                else if (ids.Add(card.Id))
                    cards.Add((card, top));
            }
        }

        // Another item's node a chain points at is drawn once, as that item's own when its chain is here too.
        foreach (var stub in stubs)
            if (ids.Add(stub.Id))
                cards.Add((stub, false));

        var scene = new NodeScene { Kind = kind, Key = key, Draft = !session.ForMod, Note = cards.Count == 0 ? emptyNote : null };
        foreach (var (card, top) in cards)
            scene.Add(card, top);
        return scene;
    }

    /// <param name="keep">For a scene that maps several parts to one node: whether a node a socket points at, mapped, is in the scene.</param>
    private static NodeCard Card(Part part, string id, Func<string, string> map, NodeOrigin origin, NodePlace? from, List<NodePlace> places,
        string? copies, bool wins, bool folded, HashSet<string>? included, Func<string, bool>? keep = null, NodePlace? onlyIn = null,
        NodeOutranked? outranked = null, List<NodePlace>? changedBy = null)
        => new()
        {
            Id = id, Kind = part.Kind, Column = part.Column ?? FileSceneBuilder.ColumnOf(part.Kind), Title = part.Title, Sub = part.Sub,
            Origin = origin, From = from, Places = places, CopiesKey = copies, Wins = wins, FoldedByDefault = folded, Tag = part.Tag,
            RefusesWire = part.RefusesWire, OnlyIn = onlyIn, OutrankedBy = outranked, ChangedBy = changedBy ?? [],
            Sockets = part.Sockets.Select(socket => new NodeSocket
            {
                Label = socket.Label, Note = socket.Note, NoteIsProblem = socket.NoteIsProblem, Takes = socket.Takes, Placeholder = socket.Placeholder,
                Slot = socket.Slot,
                To = socket.To.Where(to => included == null || included.Contains(to)).Select(map).Where(to => keep == null || keep(to))
                    .Distinct(StringComparer.Ordinal).ToList(),
            }).ToList(),
        };

    // ── What a wire reads ────────────────────────────────────────────────────

    /// <summary>The game path a slot's own texture is written at: the one the mod has it at, else the one composed from its material's name.</summary>
    public static string WrittenPath(PortItem item, MaterialSetup material, TextureSlot slot)
        => PathNormalizer.GamePath(!string.IsNullOrWhiteSpace(slot.GamePath) ? slot.GamePath
            : item.Subject.TextureGamePath(MaterialNaming.ComposeTextureName(material.Name, slot.Postfix)));

    /// <summary>Whether Build writes a file for a slot: not one that reads another's, and not the diffuse a dyeable material is made from.</summary>
    public static bool Writes(MaterialSetup material, TextureSlot slot) => !slot.IsShared && !ReferenceEquals(slot, DyeableSetup.DiffuseOf(material));

    /// <summary>A material name as a model's socket carries it (<see cref="NodeSocket.Slot"/>): lower case, without its slash and extension.</summary>
    public static string PlainName(string name)
    {
        name = name.Trim().TrimStart('/').ToLowerInvariant();
        return name.EndsWith(".mtrl", StringComparison.Ordinal) ? name[..^5] : name;
    }

    /// <summary>The files a race model is built from, each with the variant its links are kept under (-1 for the model's own file).</summary>
    public static IEnumerable<(string Path, int Variant)> FilesOf(RaceModelEntry model)
        => model.UseDummy ? []
            : model.UseVariants ? model.VariantPaths.Select((path, v) => (path, v)).Where(file => !string.IsNullOrWhiteSpace(file.path))
            : string.IsNullOrWhiteSpace(model.SourcePath) ? [] : [(model.SourcePath, -1)];

    // ── One item's nodes ─────────────────────────────────────────────────────

    /// <summary>A node of an item before it is put into a scene.</summary>
    private sealed class Part
    {
        public required string Id { get; init; }
        public required NodeKind Kind { get; init; }
        public required string Title { get; init; }
        public string Sub { get; init; } = string.Empty;
        public NodeOrigin Origin { get; init; } = NodeOrigin.Here;
        public NodePlace? From { get; init; }
        public object? Tag { get; init; }

        /// <summary>The place Build writes it into (scenes of several items only); null for what Build writes nowhere.</summary>
        public string? Place { get; init; }

        /// <summary>Another item's node: its id is already the one a scene of several items gives it.</summary>
        public bool Foreign { get; init; }

        public bool Folded { get; init; }

        /// <summary>The column, when it is not the one of its kind (an add node).</summary>
        public int? Column { get; init; }

        /// <summary>A texture nothing in the pack writes: a wire cannot be dropped on it.</summary>
        public bool RefusesWire { get; init; }

        /// <summary>The slot a file of variants belongs to: the files of one slot are copies of one another. Also a slot's file and an option's own files for it.</summary>
        public string? Copies { get; set; }

        public List<NodeSocket> Sockets { get; } = new();
    }

    /// <summary>The nodes of one item, in the order a scene lists them: models, materials, textures, what they keep or share, Metadata, the effect, the add nodes.</summary>
    private sealed class Chain
    {
        private readonly PortItem _item;
        private readonly PortSession _session;
        private readonly SetupSource _source;

        /// <summary>A scene of several items: each file of variants is a node of its own, in the option it goes into.</summary>
        private readonly bool _split;

        private readonly List<Part> _textures = new(), _others = new();
        private readonly Dictionary<(int Material, int Slot), List<string>> _slots = new();
        private readonly HashSet<string> _made = new(StringComparer.Ordinal);

        public List<Part> Parts { get; } = new();

        public Chain(PortItem item, PortSession session, SetupSource source, bool split)
        {
            _item = item;
            _session = session;
            _source = source;
            _split = split;

            var subject = item.Subject;
            if (item.Models.Count == 0 && item.Materials.Count == 0 && (split || item.Animation != null))
            {
                // An item with nothing to show as nodes (an animation, or nothing set up): one node for the item.
                Parts.Add(new Part
                {
                    Id = ItemId, Kind = item.Animation != null ? NodeKind.Animation : NodeKind.Other, Title = subject.DisplayName,
                    Sub = item.Summary(withTextures: false), Tag = new Target(TargetKind.Item, item.Key), Place = split ? session.PlaceOf(item) : null,
                });
                return;
            }

            AddTextures();
            var materials = item.Materials.Select((material, index) => MaterialPart(material, index)).ToList();

            Part? meta = subject is GearSubject or FeatureSubject { Kind: SubjectKind.Hair }
                ? new Part
                {
                    Id = MetadataId, Kind = NodeKind.Metadata, Title = "Metadata", Sub = subject is GearSubject ? "EQP · EQDP" : "EST",
                    Tag = new Target(TargetKind.Meta, item.Key), Place = split ? session.PlaceOf(item) : null,
                }
                : null;
            // Among several items, each option's own metadata for the item is a node of its own, a copy of the item's.
            var metas = new List<Part>();
            if (meta != null)
            {
                metas.Add(meta);
                if (split)
                    foreach (var rows in session.MetaPlacesOf(item))   // the default files' own rows of an item in an option too
                        metas.Add(new Part
                        {
                            Id = ChangeId(MetadataId, rows.Place), Kind = NodeKind.Metadata, Title = meta.Title, Sub = meta.Sub, Tag = meta.Tag,
                            Place = rows.Place, Copies = MetadataId,
                        });
                if (metas.Count > 1)
                    meta.Copies = MetadataId;
            }
            // The effect set up here; else what the mod or the game has for the item; else, for gear in its own set-up, the node that adds one.
            bool takesEffect = SetupEffectPlan.TargetOf(subject) != null;
            Part? effect = item.Meta.Effect is { } setup && takesEffect
                ? new Part
                {
                    Id = EffectId, Kind = NodeKind.Effect, Title = setup.DisplayName, Sub = "Effect",
                    Tag = new Target(TargetKind.Effect, item.Key), Place = split ? session.PlaceOf(item) : null,
                }
                : source.EffectOf?.Invoke(item) is { } fx
                    ? new Part
                    {
                        Id = EffectId, Kind = NodeKind.Effect, Title = Path.GetFileName(fx.GamePath), Origin = fx.FromGame ? NodeOrigin.Game : NodeOrigin.Here,
                        Tag = new SetupPart(SetupPartKind.Effect, item.Key, fx.GamePath), Place = split && !fx.FromGame ? session.PlaceOf(item) : null,
                    }
                    : !split && takesEffect ? Add(SetupPartKind.AddEffect, AddEffectId, "Effect") : null;

            var models = new List<Part>();
            for (int i = 0; i < item.Models.Count; i++)
                models.AddRange(ModelParts(i, effect, metas));

            Parts.AddRange(models);
            if (!split && subject.MultiRace)
                Parts.Add(Add(SetupPartKind.AddRace, AddRaceId, "Race model"));
            Parts.AddRange(materials);
            Parts.AddRange(_textures);
            Parts.AddRange(_others);
            Parts.AddRange(metas);
            if (effect != null)
                Parts.Add(effect);
            if (!split)
                Parts.Add(Add(SetupPartKind.AddMaterial, AddMaterialId, "Material"));
        }

        /// <summary>An add node, in the column of what it adds.</summary>
        private Part Add(SetupPartKind kind, string id, string title)
            => new()
            {
                Id = id, Kind = NodeKind.Add, Title = title, Origin = NodeOrigin.Add, Tag = new SetupPart(kind, _item.Key),
                Column = FileSceneBuilder.ColumnOf(kind switch
                {
                    SetupPartKind.AddMaterial => NodeKind.Material,
                    SetupPartKind.AddEffect   => NodeKind.Effect,
                    _                         => NodeKind.Model,
                }),
            };

        // ── Textures ───────────────────────────────────────────────────

        /// <summary>The slot of <paramref name="item"/> that writes <paramref name="path"/>, if any.</summary>
        private static (int Material, int Slot)? Writer(PortItem item, string path)
        {
            for (int m = 0; m < item.Materials.Count; m++)
                for (int t = 0; t < item.Materials[m].Textures.Count; t++)
                    if (!item.Materials[m].Textures[t].IsShared && WrittenPath(item, item.Materials[m], item.Materials[m].Textures[t]) == path)
                        return (m, t);
            return null;
        }

        private void AddTextures()
        {
            var item = _item;
            for (int m = 0; m < item.Materials.Count; m++)
            {
                var material = item.Materials[m];
                for (int t = 0; t < material.Textures.Count; t++)
                    if (!material.Textures[t].IsShared)
                    {
                        _slots[(m, t)] = OwnTexture(m, t);
                        if (_split)
                            AddChanges(m, t);
                    }
            }

            // A slot that reads another slot's file points at that slot; one reading what nothing writes is a node of its own.
            for (int m = 0; m < item.Materials.Count; m++)
            {
                var material = item.Materials[m];
                for (int t = 0; t < material.Textures.Count; t++)
                {
                    var slot = material.Textures[t];
                    if (!slot.IsShared)
                        continue;
                    var path = PathNormalizer.GamePath(slot.SharedGamePath);
                    if (Writer(item, path) is { } own && _slots.TryGetValue(own, out var ids))
                    {
                        _slots[(m, t)] = ids;
                        continue;
                    }
                    var other = _session.Items.Where(i => i != item).Select(i => (Item: i, Slot: Writer(i, path))).FirstOrDefault(found => found.Slot != null);
                    if (other.Slot is { } theirs)
                    {
                        var id = InPack(other.Item.Key, IdOf(new Target(TargetKind.Texture, other.Item.Key, theirs.Material, theirs.Slot)));
                        var writer = other.Item.Materials[theirs.Material];
                        if (_made.Add(id))
                            _others.Add(new Part
                            {
                                Id = id, Kind = NodeKind.Texture, Title = Face(writer, writer.Textures[theirs.Slot], other.Item.Subject).Title,
                                Origin = NodeOrigin.Elsewhere, Foreign = true,
                                From = _split ? PlaceOf(_session, _session.PlaceOf(other.Item, writer, writer.Textures[theirs.Slot])) : PlaceOf(other.Item),
                                Tag = new Target(TargetKind.Texture, other.Item.Key, theirs.Material, theirs.Slot),
                                RefusesWire = !Writes(writer, writer.Textures[theirs.Slot]),
                            });
                        _slots[(m, t)] = [id];
                        continue;
                    }
                    var kept = IdOf(new Target(TargetKind.Texture, item.Key, m, t));
                    _textures.Add(new Part
                    {
                        Id = kept, Kind = NodeKind.Texture, Title = Path.GetFileName(path), Origin = KeptOrigin(path),
                        Tag = new Target(TargetKind.Texture, item.Key, m, t), RefusesWire = true,
                    });
                    _slots[(m, t)] = [kept];
                }
            }
        }

        /// <summary>A slot's own texture: one node, or in a scene of several items one per file of variants that has an option.</summary>
        private List<string> OwnTexture(int m, int t)
        {
            var item = _item;
            var material = item.Materials[m];
            var slot = material.Textures[t];
            var target = new Target(TargetKind.Texture, item.Key, m, t);
            var id = IdOf(target);
            if (_split && slot is { UseVariants: true, UseWhiteDummy: false } && _session.VariantGroupOf(slot) is { } group)
            {
                var files = _session.VariantFiles(slot);
                var keys = _session.VariantKeysOf(slot);
                int names = keys.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count();
                var made = new List<string>();
                foreach (var file in files)
                {
                    if (PortSession.OptionFor(group, keys[file]) is not { } option)
                        continue;
                    // Two files of one name fill one option: one node, the first file's.
                    var variant = VariantId(id, keys[file]);
                    if (made.Contains(variant))
                        continue;
                    _textures.Add(new Part
                    {
                        Id = variant, Kind = NodeKind.Texture, Title = Path.GetFileName(file), Sub = $"1 of {names} variants", Tag = target,
                        Place = PackPlace.Of(group.Id, option.Id), Copies = id,
                    });
                    made.Add(variant);
                }
                if (made.Count > 0)
                    return made;
            }

            var (title, sub, origin) = Face(material, slot, item.Subject);
            _textures.Add(new Part
            {
                Id = id, Kind = NodeKind.Texture, Title = title, Sub = sub, Origin = origin, Tag = target,
                Place = _split ? _session.PlaceOf(item, material, slot) : null,
                RefusesWire = !Writes(material, slot),   // a dyeable material's diffuse becomes its colour table, not a file
            });
            return [id];
        }

        /// <summary>
        /// An option's own files for a slot (<see cref="TextureSlot.Changes"/>), in a scene of several items: a node each in
        /// its option, a copy of the slot's own node, which its material's socket points at too.
        /// </summary>
        private void AddChanges(int m, int t)
        {
            var material = _item.Materials[m];
            var slot = material.Textures[t];
            var target = new Target(TargetKind.Texture, _item.Key, m, t);
            var id = IdOf(target);
            var own = _session.PlaceOf(_item, material, slot);
            var changes = slot.Changes.Where(change => _session.Exists(change.Place) && change.Place.Length > 0
                                                       && !string.Equals(change.Place, own, StringComparison.OrdinalIgnoreCase)).ToList();
            if (changes.Count == 0 || _slots[(m, t)] is not [var single] || single != id)
                return;
            _textures.First(part => part.Id == id).Copies = id;
            foreach (var change in changes)
            {
                var changed = ChangeId(id, change.Place);
                _textures.Add(new Part
                {
                    Id = changed, Kind = NodeKind.Texture, Title = Path.GetFileName(change.SourcePath), Tag = target, Place = change.Place, Copies = id,
                    RefusesWire = true,   // its file is set from the node's menu or a drop, not by a wire
                });
                _slots[(m, t)].Add(changed);
            }
        }

        /// <summary>What a texture node is called and says under its name: the file, the files of its variants, a placeholder, or nothing yet.</summary>
        private (string Title, string Sub, NodeOrigin Origin) Face(MaterialSetup material, TextureSlot slot, PortSubject subject)
        {
            if (DyeableSetup.MakesIndex(material, slot))
                return ("From diffuse", string.Empty, NodeOrigin.Here);
            if (slot.UseWhiteDummy)
                return ("Placeholder", DummyTextureLibrary.Resolve(slot.Type, slot.DummyPreset).Label, NodeOrigin.Here);
            if (slot.UseVariants)
            {
                var files = slot.VariantPaths.Count > 0 ? slot.VariantPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList() : _session.VariantFiles(slot).ToList();
                if (files.Count > 0)
                {
                    var keys = PortSession.VariantKeys(files, slot.VariantNames);
                    return (string.Join(", ", files.Select(file => keys[file])), $"Variants · {files.Count} file(s)", NodeOrigin.Here);
                }
                return string.IsNullOrWhiteSpace(slot.SourcePath)
                    ? ("No variant files", "Drop images here", NodeOrigin.Empty)
                    : (Path.GetFileName(slot.SourcePath.TrimEnd('\\', '/')), "Variants", NodeOrigin.Here);
            }
            if (string.IsNullOrWhiteSpace(slot.SourcePath))
                return ("No image set", "Drop one here", NodeOrigin.Empty);
            var sub = ReferenceEquals(DyeableSetup.DiffuseOf(material), slot) ? "Dyeable"
                    : DyeableSetup.ShadesMask(material, slot) ? "Shaded by diffuse"
                    : string.Empty;
            return (Path.GetFileName(slot.SourcePath), sub, NodeOrigin.Here);
        }

        /// <summary>Where a file nothing in the pack writes comes from: the mod's own, the game's, or nowhere.</summary>
        private NodeOrigin KeptOrigin(string path)
            => _source.ModHas?.Invoke(path) == true ? NodeOrigin.Here : _source.GameHas(path) ? NodeOrigin.Game : NodeOrigin.Missing;

        // ── Materials ──────────────────────────────────────────────────

        private Part MaterialPart(MaterialSetup material, int index)
        {
            var part = new Part
            {
                Id = $"mat{index}", Kind = NodeKind.Material, Title = material.Name, Sub = ShaderInfo.DisplayName(material.ShaderType),
                Tag = new Target(TargetKind.Material, _item.Key, index), Place = _split ? _session.PlaceOf(_item, material) : null,
            };
            for (int t = 0; t < material.Textures.Count; t++)
                part.Sockets.Add(new NodeSocket { Label = TextureTypeInfo.DisplayName(material.Textures[t].Type), To = _slots[(index, t)].ToList(), Takes = NodeKind.Texture });
            // A slot is added in the item's own set-up; an option or a group only shows what Build will make.
            if (!_split)
                part.Sockets.Add(new NodeSocket { Label = "+ Texture slot", Placeholder = true, Takes = NodeKind.Texture });
            return part;
        }

        // ── Models ─────────────────────────────────────────────────────

        /// <summary>A race model's node, or in a scene of several items one per file of its variants that has an option.</summary>
        private IEnumerable<Part> ModelParts(int index, Part? effect, List<Part> meta)
        {
            var item = _item;
            var model = item.Models[index];
            var target = new Target(TargetKind.Model, item.Key, index);
            var id = IdOf(target);
            // In its item's set-up a model is named for its race; among several items for its item, and it says its race.
            var race = item.Subject.HasRaces ? model.RaceGender.DisplayName : null;
            var title = _split ? item.Subject.DisplayName : race ?? "Model";
            string Says(string text) => _split && race != null ? $"{race} · {text}" : text;
            bool folded = index > 0;

            if (_split && model is { UseVariants: true, UseDummy: false } && _session.VariantGroupOf(model) is { } group)
            {
                var files = _session.VariantFiles(model);
                var keys = _session.VariantKeysOf(model);
                var made = new List<Part>();
                foreach (var file in files)
                {
                    if (PortSession.OptionFor(group, keys[file]) is not { } option)
                        continue;
                    // A file listed twice fills one option: one node.
                    var variant = VariantId(id, keys[file]);
                    if (made.Any(other => other.Id == variant))
                        continue;
                    var part = new Part
                    {
                        Id = variant, Kind = NodeKind.Model, Title = title, Sub = Says(Path.GetFileName(file)), Tag = target,
                        Place = PackPlace.Of(group.Id, option.Id), Copies = id, Folded = folded,
                    };
                    part.Sockets.AddRange(MaterialSockets(model, [(file, model.VariantPaths.IndexOf(file))]));
                    Extras(part, effect, meta);
                    made.Add(part);
                }
                if (made.Count > 0)
                    return made;
            }

            var (sub, origin) = Describe(model);
            var single = new Part
            {
                Id = id, Kind = NodeKind.Model, Title = title, Sub = Says(sub), Origin = origin, Tag = target, Folded = folded,
                Place = _split ? _session.PlaceOf(item, model) : null,
            };
            if (model.UseDummy)
            {
                for (int m = 0; m < item.Materials.Count; m++)
                    single.Sockets.Add(new NodeSocket { Label = $"{m + 1} {FileSceneBuilder.ShortMaterialName(item.Materials[m].Name)}", To = [$"mat{m}"] });
            }
            else
            {
                single.Sockets.AddRange(MaterialSockets(model, FilesOf(model)));
            }
            Extras(single, effect, meta);
            return [single];
        }

        private static void Extras(Part model, Part? effect, List<Part> meta)
        {
            if (effect != null)
                model.Sockets.Add(new NodeSocket { Label = "Effect", To = [effect.Id] });
            if (meta.Count > 0)
                model.Sockets.Add(new NodeSocket { Label = "Metadata", To = meta.Select(part => part.Id).ToList() });
        }

        /// <summary>What a race model's tile says under its name, and whether it has anything to build from.</summary>
        private (string Sub, NodeOrigin Origin) Describe(RaceModelEntry model)
        {
            if (model.UseDummy)
                return ($"Generated dummy · {_item.Materials.Count} mesh part(s)", NodeOrigin.Here);
            if (model.UseVariants)
                return model.VariantPaths.Count == 0
                    ? ("Variants · no files set", NodeOrigin.Empty)
                    : ($"Variants · {model.VariantPaths.Count} file(s): {string.Join(", ", PortSession.VariantNames(model.VariantPaths, model.VariantNames))}", NodeOrigin.Here);
            if (string.IsNullOrWhiteSpace(model.SourcePath))
                return ("No model file set — drop a .mdl here", NodeOrigin.Empty);
            return ($"Model · {Path.GetFileName(model.SourcePath)}", NodeOrigin.Here);
        }

        /// <summary>
        /// One socket per material the files name, in the order the meshes first use them, pointing at what
        /// each mesh of that name resolves to (<see cref="ModelMaterialLinks.Resolve"/>, as the mesh table).
        /// A file that cannot be read adds none.
        /// </summary>
        private List<NodeSocket> MaterialSockets(RaceModelEntry model, IEnumerable<(string Path, int Variant)> files)
        {
            var item = _item;
            var written = ModelMaterialLinks.WrittenNames(item.Subject, item.Materials, _source.MaterialRace(item.Subject, model.RaceGender));
            var sockets = new List<(string Name, NodeSocket Socket)>();
            foreach (var (path, variant) in files)
            {
                var facts = _source.ModelFacts(path);
                if (!facts.Ok)
                    continue;
                var links = model.LinksOf(variant);
                for (int mesh = 0; mesh < facts.Materials.Count; mesh++)
                {
                    var name = facts.Materials[mesh];
                    int stored = ModelMaterialLinks.Stored(links, mesh);
                    string to;
                    if (stored == ModelMaterialLinks.Shared)
                        to = SharedMaterial(model.SharedLink(variant, mesh)) ?? Kept(name, model);
                    else
                        to = ModelMaterialLinks.Resolve(stored, mesh, facts.Materials, written) is var resolved and >= 0 ? $"mat{resolved}" : Kept(name, model);

                    var key = PlainName(name);
                    var socket = sockets.FirstOrDefault(s => s.Name == key).Socket;
                    if (socket == null)
                    {
                        socket = new NodeSocket { Label = $"{sockets.Count + 1} {FileSceneBuilder.ShortMaterialName(name)}", Takes = NodeKind.Material, Slot = key };
                        sockets.Add((key, socket));
                    }
                    if (!socket.To.Contains(to))
                        socket.To.Add(to);
                }
            }
            return sockets.Select(s => s.Socket).ToList();
        }

        /// <summary>Another item's material a mesh is set to, drawn from that item; null when that item or material is gone.</summary>
        private string? SharedMaterial(SharedMaterialLink? link)
        {
            if (link == null || _session.FindItem(link.Item) is not { } other || other.Materials.FindIndex(m => m.Id == link.Material) is not (>= 0 and var index))
                return null;
            if (other == _item)
                return $"mat{index}";
            var id = InPack(other.Key, $"mat{index}");
            var material = other.Materials[index];
            if (_made.Add(id))
                _others.Add(new Part
                {
                    Id = id, Kind = NodeKind.Material, Title = MaterialCopy.RetargetName(material.Name, other.Subject, _item.Subject),
                    Sub = ShaderInfo.DisplayName(material.ShaderType), Origin = NodeOrigin.Elsewhere, Foreign = true,
                    From = _split ? PlaceOf(_session, _session.PlaceOf(other, material)) : PlaceOf(other),
                    Tag = new Target(TargetKind.Material, other.Key, index),
                });
            return id;
        }

        /// <summary>The material a mesh keeps as its file names it: the body mod's, the mod's own, the game's, or missing.</summary>
        private string Kept(string name, RaceModelEntry model)
        {
            var candidates = _item.Subject.VanillaMaterialPaths(name, model.RaceGender).Select(PathNormalizer.GamePath).ToList();
            var path = candidates.FirstOrDefault(p => _source.ModHas?.Invoke(p) == true || _source.GameHas(p)) ?? candidates.FirstOrDefault() ?? PlainName(name);
            var id = KeptId(path);
            if (_made.Add(id))
                _others.Add(new Part
                {
                    Id = id, Kind = NodeKind.Material, Title = Path.GetFileName(path),
                    Origin = ModelMaterialLinks.IsSharedFeature(name) ? NodeOrigin.BodyMod : KeptOrigin(path),
                    Tag = new SetupPart(SetupPartKind.KeptMaterial, _item.Key, path),
                    RefusesWire = true,   // a mesh keeps the name its file has: the mesh table sets that, no wire
                });
            return id;
        }
    }
}
