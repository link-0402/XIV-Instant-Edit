using System;
using System.Linq;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Models;

/// <summary>
/// A part as an option's view sees it: the option viewed, whether the part comes from underneath (read only there),
/// the place it comes from with its label, and why it can't be changed in the option (null when it can). For a texture
/// slot the option writes its own file for, <see cref="OwnFile"/> is that file: the slot's own settings stay read only.
/// Picked on another option's own file for the slot, <see cref="From"/> is that option and <see cref="FromFile"/> its file.
/// </summary>
internal sealed record PlaceAccess(string Viewed, bool ReadOnly, string From, string FromLabel, string? WhyNot, string? OwnFile = null, string? FromFile = null);

/// <summary>
/// An option changing a part of the tree underneath it, the way a Penumbra option replaces a file: its own copy of
/// a race model (a second entry of that race placed in the option), its own copy of a material (one of the same name
/// placed there, see <see cref="MaterialCopy.IntoPlace"/>), its own file for a texture slot (a
/// <see cref="TextureChange"/> on the slot, whose material stays one), or its own EQP and skeleton rows for the item
/// (<see cref="ItemMeta.InPlaces"/>). "Use the one underneath" takes it away again.
/// </summary>
internal sealed partial class PortSession
{
    private const string NoVariants  = "Variants can't be changed in one option.";
    private const string NoDummy     = "A dummy can't be changed in one option.";
    private const string NoHolder    = "A placeholder can't be changed in one option.";
    private const string NoDyeable   = "A dyeable diffuse can't be changed in one option.";
    private const string HasMaterial = "This option already has this material.";
    private const string MadeFromDyeable = "This is made from the dyeable diffuse.";

    /// <summary>Whether a material is an option's own copy of one the item has (made by "Change in this option" or a paste into an option, or read as one).</summary>
    public bool IsCopy(PortItem item, MaterialSetup material) => material.IsOptionCopy;

    // ── Why not ──────────────────────────────────────────────────────────────

    /// <summary>Why <paramref name="model"/> can't be changed in <paramref name="place"/>, or null when it can.</summary>
    public string? WhyNoChangeIn(PortItem item, RaceModelEntry model, string place)
    {
        if (!Exists(place))
            return OptionGone;
        if (model.UseVariants && !model.UseDummy)
            return WhyNoVariantIn(model.VariantGroup, place);
        if (model.UseDummy)
            return NoDummy;
        // The race's own model is there already: it is changed itself, not copied.
        if (PlaceOf(item, model) == place
            || item.Models.Exists(m => m != model && m.RaceGender == model.RaceGender && PlaceOf(item, m) == place && !IsCopy(item, m)))
            return AlreadyIn(place);
        return null;
    }

    /// <summary>Why <paramref name="material"/> can't be changed in <paramref name="place"/>, or null when it can.</summary>
    public string? WhyNoChangeIn(PortItem item, MaterialSetup material, string place)
    {
        if (!Exists(place))
            return OptionGone;
        if (PlaceOf(item, material) == place)
            return AlreadyIn(place);
        return item.Materials.Exists(m => string.Equals(m.Name, material.Name, StringComparison.OrdinalIgnoreCase) && PlaceOf(item, m) == place)
            ? HasMaterial
            : null;
    }

    /// <summary>Why <paramref name="texture"/> of <paramref name="material"/> can't be changed in <paramref name="place"/>, or null when it can.</summary>
    public string? WhyNoChangeIn(PortItem item, MaterialSetup material, TextureSlot texture, string place)
    {
        if (!Exists(place))
            return OptionGone;
        // A shared slot reads what another material writes: the change goes there.
        if (texture.IsShared)
            return Items.SelectMany(i => i.Materials).FirstOrDefault(m => m.Id == texture.SharedFrom) is { } writer
                ? $"Change it on {writer.Name}."
                : "Change it on the material that writes it.";
        if (texture.UseVariants && !texture.UseWhiteDummy)
            return WhyNoVariantIn(texture.VariantGroup, place);
        if (texture.UseWhiteDummy)
            return NoHolder;
        if (DyeableSetup.DiffuseOf(material) == texture)
            return NoDyeable;
        if (DyeableSetup.MakesIndex(material, texture) || DyeableSetup.ShadesMask(material, texture))
            return MadeFromDyeable;
        if (PlaceOf(item, material, texture) == place)
            return AlreadyIn(place);
        // The option has a copy of the material: its own slot is what it writes there.
        return item.Materials.Exists(m => m != material && string.Equals(m.Name, material.Name, StringComparison.OrdinalIgnoreCase) && PlaceOf(item, m) == place)
            ? $"Change it on this option's own {material.Name}."
            : null;
    }

    /// <summary>Why the item's metadata can't be changed in <paramref name="place"/>, or null when it can.</summary>
    public string? WhyNoChangeIn(PortItem item, string place)
    {
        if (!Exists(place))
            return OptionGone;
        if (PlaceOf(item) == place)
            return AlreadyIn(place);
        return item.Meta.In(place) != null ? $"{Label(place)} already has its own metadata." : null;
    }

    private string AlreadyIn(string place) => $"It already goes into {Label(place)}.";

    // ── Changing ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Gives <paramref name="place"/> its own copy of model <paramref name="index"/>, built from <paramref name="file"/>: the entry
    /// with its race and mesh links, without variants or a dummy. A copy of that race already there is replaced.
    /// Of a model with variants, an option of their group takes the file as its variant.
    /// False when refused (the reason in the status): nothing changed.
    /// </summary>
    public bool ChangeModelIn(PortItem item, int index, string place, string file)
    {
        if (index < 0 || index >= item.Models.Count || Refused(WhyNoChangeIn(item, item.Models[index], place)))
            return false;
        var model = item.Models[index];
        if (model.UseVariants && !model.UseDummy)
            return SetVariantIn(model, place, file);
        var copy = model.Clone();
        copy.Option         = place;
        copy.IsOptionCopy   = true;
        copy.SourcePath     = file;
        copy.UseVariants    = copy.UseDummy = copy.IsVanillaDummy = false;
        copy.VariantGroup   = null;
        copy.SlotLinkFiles  = null;
        copy.VariantPaths.Clear();
        copy.VariantNames.Clear();
        copy.ClearVariantLinks();

        var there = item.Models.FindIndex(m => m != model && m.RaceGender == model.RaceGender && PlaceOf(item, m) == place);
        if (there >= 0)
            item.Models[there] = copy;
        else
            item.Models.Add(copy);
        SortModels(item);
        FocusIn(new Target(TargetKind.Model, item.Key, item.Models.IndexOf(copy)), place);
        MarkDirty();
        return true;
    }

    /// <summary>
    /// Gives <paramref name="place"/> its own copy of material <paramref name="index"/>, as pasting it into an option does. It reads the
    /// original's textures only when those are in the default files; one in an option has them written again in <paramref name="place"/>.
    /// </summary>
    public void ChangeMaterialIn(PortItem item, int index, string place)
    {
        if (index < 0 || index >= item.Materials.Count || Refused(WhyNoChangeIn(item, item.Materials[index], place)))
            return;
        var source = item.Materials[index];
        // At the end: a material put in between would move the meshes that follow the order.
        item.Materials.Add(CopyInto(item, source, source, place));
        FocusIn(new Target(TargetKind.Material, item.Key, item.Materials.Count - 1), place);
        MarkDirty();
    }

    /// <summary>
    /// Has <paramref name="place"/> write the .mtrl <paramref name="file"/> for material <paramref name="index"/>: its own copy, made when it has
    /// none (that material when it is the copy). False when refused or the file can't be read (the reason in the status): nothing changed.
    /// </summary>
    public bool ChangeMaterialIn(PortItem item, int index, string place, string file)
    {
        if (index < 0 || index >= item.Materials.Count)
            return false;
        if (PlaceOf(item, item.Materials[index]) == place)
            return SetMaterialFile(item.Materials[index], file);
        // Read first: a file that can't be used leaves no copy behind.
        if (MaterialFile.Read(file, out _) != null)
        {
            if (Refused(WhyNoChangeIn(item, item.Materials[index], place)))
                return false;
            ChangeMaterialIn(item, index, place);
            index = item.Materials.Count - 1;
        }
        return SetMaterialFile(item.Materials[index], file);
    }

    /// <summary>
    /// <paramref name="place"/>'s own copy of <paramref name="source"/> (see <see cref="MaterialCopy.IntoPlace"/>): a slot written in
    /// the default files or in <paramref name="place"/> is read, one written in another option is written again. A slot the copy writes itself takes the file
    /// <paramref name="place"/> had for that slot of <paramref name="original"/> (the material in the item), and that change goes:
    /// one file at the path there.
    /// </summary>
    private MaterialSetup CopyInto(PortItem item, MaterialSetup source, MaterialSetup? original, string place)
    {
        // As MaterialCopy.AddShared decides it: a slot written where the copy is read too (the default files or its own place) is read.
        var copy = MaterialCopy.IntoPlace(source, item.Subject, place,
            slot => PlaceOf(item, source, slot) is var written && (written == PackPlace.Default || written == place), PlaceOf(item, source));
        if (original != null)
            for (int t = 0; t < copy.Textures.Count; t++)
                if (!copy.Textures[t].IsShared && SameSlot(original, copy, t) is { } slot
                    && slot.Changes.Find(c => string.Equals(c.Place, place, StringComparison.OrdinalIgnoreCase)) is { } change)
                {
                    // The slot as the change writes it: its file, not a texture made from other images.
                    var taken = copy.Textures[t].WithChange(change);
                    taken.Option = null;
                    copy.Textures[t] = taken;
                    slot.Changes.Remove(change);
                }
        return copy;
    }

    /// <summary>
    /// The slot of <paramref name="material"/> that is slot <paramref name="index"/> of <paramref name="other"/>: the one of its type,
    /// the same one of them where there are several (as nodes name slots). Null when it has none.
    /// </summary>
    private static TextureSlot? SameSlot(MaterialSetup material, MaterialSetup other, int index)
    {
        var type = other.Textures[index].Type;
        int nth = other.Textures.Take(index).Count(t => t.Type == type);
        return material.Textures.Where(t => t.Type == type).Skip(nth).FirstOrDefault();
    }

    /// <summary>
    /// Has <paramref name="place"/> write <paramref name="file"/> for a texture slot, replacing what it wrote there before; of a slot with
    /// variants, an option of their group takes it as its variant. False when refused (the reason in the status): nothing changed.
    /// </summary>
    public bool ChangeTextureIn(PortItem item, int material, int texture, string place, string file)
    {
        if (material < 0 || material >= item.Materials.Count || texture < 0 || texture >= item.Materials[material].Textures.Count)
            return false;
        var slot = item.Materials[material].Textures[texture];
        if (Refused(WhyNoChangeIn(item, item.Materials[material], slot, place)))
            return false;
        if (slot.UseVariants && !slot.UseWhiteDummy)
            return SetVariantIn(slot, place, file);
        slot.Changes.RemoveAll(c => c.Place == place);
        slot.Changes.Add(new TextureChange { Place = place, SourcePath = file });
        MarkDirty();
        return true;
    }

    // ── Emotes ───────────────────────────────────────────────────────────────

    private static IEnumerable<AnimationChange> AnimationChanges(PortItem item) => item.Animation?.Timelines.SelectMany(t => t.Changes) ?? [];

    /// <summary>The files an emote has for the place it is now in become its own there, where it has none.</summary>
    private static void JoinOwnAnimations(PortItem item)
    {
        foreach (var timeline in item.Animation?.Timelines ?? [])
            foreach (var change in timeline.Changes.Where(c => string.Equals(c.Place, item.Meta.Option ?? PackPlace.Default, StringComparison.OrdinalIgnoreCase)).ToList())
                item.Animation!.TakeIn(timeline, change, replace: false);
    }

    /// <summary>Why <paramref name="place"/> can't have files of its own for a timeline of an animation item, or null when it can.</summary>
    public string? WhyNoChangeIn(PortItem item, AnimationTimelineSetup timeline, string place)
        => !Exists(place)                                    ? OptionGone
         : PlaceOf(item) == place                            ? AlreadyIn(place)
         : timeline.Changes.Exists(c => c.Place == place)    ? $"{Label(place)} already has its own."
         : null;

    /// <summary>Gives <paramref name="place"/> files of its own for a timeline, none yet; null when refused (the reason in the status).</summary>
    public AnimationChange? ChangeAnimationIn(PortItem item, AnimationTimelineSetup timeline, string place)
    {
        if (Refused(WhyNoChangeIn(item, timeline, place)))
            return null;
        var change = new AnimationChange { Place = place };
        timeline.Changes.Add(change);
        MarkDirty();
        return change;
    }

    /// <summary>
    /// Several .pap files for one timeline: an option for each, named after its file, in the group the item's other files per option are
    /// in, or else a new one named after the item. A file for an option already there replaces its file.
    /// </summary>
    public PackGroup SpreadAnimations(PortItem item, AnimationTimelineSetup timeline, IReadOnlyList<string> files)
    {
        var group = AnimationChanges(item).Select(c => Find(c.Place)?.Group).FirstOrDefault(g => g is { Combining: false })
                    ?? AddGroup(Services.Project.ModPaste.UniqueName(Groups.Select(g => g.Name), item.Subject.DisplayName), multi: false);
        var keys = VariantKeys(files);
        // Two files that would share an option keep their whole names.
        var names = files.ToDictionary(f => f, f => OptionNameFor(keys[f], timeline.Label), StringComparer.OrdinalIgnoreCase);
        foreach (var file in names.GroupBy(n => n.Value, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).SelectMany(g => g.Select(n => n.Key)).ToList())
            names[file] = keys[file];
        int placed = 0;
        foreach (var file in names.Keys)
        {
            var name = names[file];
            var option = group.Options.Find(o => string.Equals(o.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)) ?? AddOption(group, name);
            if (option == null)
                break;
            placed++;
            var place = PackPlace.Of(group.Id, option.Id);
            if (place == PlaceOf(item))
            {
                timeline.PapSource = file;
                continue;
            }
            var change = timeline.Changes.Find(c => c.Place == place);
            if (change == null)
                timeline.Changes.Add(change = new AnimationChange { Place = place });
            change.PapSource = file;
        }
        MarkDirty();
        if (placed < names.Count)
            Notify($"{group.Name} is full: {placed} of {names.Count} files went in.", Severity.Warning);
        else
            Notify($"{placed} files went into options of {group.Name}.", Severity.Info);
        return group;
    }

    /// <summary>A file's option name without the timeline it is for at its end ("Wave_loop" of the Loop), so an emote's start, loop and end share options.</summary>
    internal static string OptionNameFor(string key, string timeline)
    {
        if (timeline.Length == 0 || !key.EndsWith(timeline, StringComparison.OrdinalIgnoreCase))
            return key;
        var cut = key[..^timeline.Length];
        var name = cut.TrimEnd(' ', '_', '-', '.');
        return name.Length > 0 && name.Length < cut.Length ? name : key;
    }

    /// <summary>Whether a place other than the item's own has metadata of its own for some item (see <see cref="ItemMeta.InPlaces"/>).</summary>
    public bool HasOwnMeta(string place)
        => Items.Exists(i => PlaceOf(i) != place && i.Meta.InPlaces.Exists(p => Exists(p.Place) && Valid(p.Place) == place));

    /// <summary>Whether anything of an item goes into <paramref name="place"/>: what <see cref="ContentsOf"/> lists, or an item's own metadata there.</summary>
    public bool HasItems(string place) => ContentsOf(place).Count > 0 || HasOwnMeta(place);

    /// <summary>Whether anything goes into <paramref name="place"/>: of an item, or a loose file, swap or metadata entry.</summary>
    public bool HasContents(string place) => HasItems(place) || Exists(place) && !ExtrasOf(place).IsEmpty;

    /// <summary>Gives <paramref name="place"/> metadata of its own for the item: a copy of the item's EQP and skeleton rows, edited there from then on.</summary>
    public void ChangeMetaIn(PortItem item, string place)
    {
        if (Refused(WhyNoChangeIn(item, place)))
            return;
        var rows = new PlaceMeta { Place = place, EstByRace = item.Meta.EstByRace.ToDictionary(kv => kv.Key, kv => kv.Value) };
        rows.TakeEqp(item.Meta);
        item.Meta.InPlaces.Add(rows);
        FocusIn(new Target(TargetKind.Meta, item.Key), place);
        MarkDirty();
    }

    /// <summary>
    /// Gives <paramref name="place"/>'s own rows for the item an EQP entry of their own, a copy of the item's, edited there from
    /// then on. False when the place has no rows of its own or they have one already.
    /// </summary>
    public bool ChangeEqpIn(PortItem item, string place)
    {
        if (!Exists(place) || item.Meta.In(place) is not { OwnEqp: false } rows)
            return false;
        rows.TakeEqp(item.Meta);
        MarkDirty();
        return true;
    }

    /// <summary>
    /// Takes <paramref name="place"/>'s own EQP entry for the item away, so the item's applies there again; its other rows
    /// stay (rows left with nothing go). False when it has none.
    /// </summary>
    public bool UseEqpUnderneath(PortItem item, string place)
    {
        if (item.Meta.In(place) is not { OwnEqp: true } rows)
            return false;
        (rows.EqpEntry, rows.EqpIsDefault, rows.OwnEqp) = (null, false, false);
        rows.CoveredEqp.Clear();
        if (rows.EstByRace.Count == 0)
            item.Meta.InPlaces.Remove(rows);
        MarkDirty();
        return true;
    }

    /// <summary>Selects what a change in <paramref name="place"/> made; picked in that option's view, it stays in the view.</summary>
    private void FocusIn(Target target, string place)
    {
        bool inView = string.Equals(SelectedIn, place, StringComparison.OrdinalIgnoreCase);
        Focus(target);
        if (inView)
            SelectIn(target, place);
    }

    /// <summary>
    /// Takes away what <paramref name="place"/> changes of <paramref name="target"/> (a model, a material, a texture or the
    /// metadata of an item), so the part underneath applies there again. False when it changes nothing of it.
    /// </summary>
    public bool UseUnderneath(Target target, string place)
    {
        if (FindItem(target.Item) is not { } item || target.Index < 0 && target.Kind != TargetKind.Meta)
            return false;
        // A copy taken out in the option's view leaves the option picked; elsewhere its item.
        var after = string.Equals(SelectedIn, place, StringComparison.OrdinalIgnoreCase) ? Target.ForPackOption(place) : new Target(TargetKind.Item, item.Key);
        switch (target.Kind)
        {
            case TargetKind.Meta:
                if (item.Meta.In(place) is not { } rows || !item.Meta.InPlaces.Remove(rows))
                    return false;
                break;
            case TargetKind.Model when target.Index < item.Models.Count:
            {
                var race = item.Models[target.Index].RaceGender;
                var copy = item.Models.FindIndex(m => m.RaceGender == race && PlaceOf(item, m) == place && IsCopy(item, m));
                if (copy < 0)
                    return false;
                item.Models.RemoveAt(copy);
                Selection = after;
                break;
            }
            case TargetKind.Material when target.Index < item.Materials.Count:
            {
                var name = item.Materials[target.Index].Name;
                var copy = item.Materials.FindIndex(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase) && PlaceOf(item, m) == place && IsCopy(item, m));
                if (copy < 0)
                    return false;
                TakeOutMaterial(item, copy);
                Selection = after;
                break;
            }
            case TargetKind.Texture when target.Index < item.Materials.Count && target.SubIndex >= 0 && target.SubIndex < item.Materials[target.Index].Textures.Count:
                if (item.Materials[target.Index].Textures[target.SubIndex].Changes.RemoveAll(c => c.Place == place) == 0)
                    return false;
                break;
            default:
                return false;
        }
        MarkDirty();
        return true;
    }

    // ── An option's view ─────────────────────────────────────────────────────

    /// <summary>Whether <paramref name="place"/> has its own copy of, or its own file for, the part <paramref name="target"/> names.</summary>
    public bool ChangesIn(Target target, string place)
    {
        if (FindItem(target.Item) is not { } item || place.Length == 0)
            return false;
        switch (target.Kind)
        {
            case TargetKind.Meta:
                return item.Meta.In(place) != null && PlaceOf(item) != place;
            case TargetKind.Model when target.Index >= 0 && target.Index < item.Models.Count:
            {
                var race = item.Models[target.Index].RaceGender;
                return item.Models.Exists(m => m.RaceGender == race && PlaceOf(item, m) == place && IsCopy(item, m));
            }
            case TargetKind.Material when target.Index >= 0 && target.Index < item.Materials.Count:
            {
                var name = item.Materials[target.Index].Name;
                return item.Materials.Exists(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase) && PlaceOf(item, m) == place && IsCopy(item, m));
            }
            case TargetKind.Texture when target.Index >= 0 && target.Index < item.Materials.Count
                                         && target.SubIndex >= 0 && target.SubIndex < item.Materials[target.Index].Textures.Count:
                return item.Materials[target.Index].Textures[target.SubIndex].Changes.Exists(c => string.Equals(c.Place, place, StringComparison.OrdinalIgnoreCase));
            default:
                return false;
        }
    }

    /// <summary>Why the part <paramref name="target"/> names can't be changed in <paramref name="place"/>, or null when it can.</summary>
    public string? WhyNoChangeIn(Target target, string place)
    {
        if (FindItem(target.Item) is not { } item)
            return OptionGone;
        return target.Kind switch
        {
            TargetKind.Meta => WhyNoChangeIn(item, place),
            TargetKind.Model when target.Index >= 0 && target.Index < item.Models.Count => WhyNoChangeIn(item, item.Models[target.Index], place),
            TargetKind.Material when target.Index >= 0 && target.Index < item.Materials.Count => WhyNoChangeIn(item, item.Materials[target.Index], place),
            TargetKind.Texture when target.Index >= 0 && target.Index < item.Materials.Count
                                    && target.SubIndex >= 0 && target.SubIndex < item.Materials[target.Index].Textures.Count
                => WhyNoChangeIn(item, item.Materials[target.Index], item.Materials[target.Index].Textures[target.SubIndex], place),
            _ => "This can't be changed in one option.",
        };
    }

    /// <summary>
    /// Gives <paramref name="place"/> its own copy of a material or of the item's metadata, as "Change in this option" does.
    /// False for a model or a texture, which need a file (<see cref="ChangeModelIn"/>, <see cref="ChangeTextureIn"/>), and when refused.
    /// </summary>
    public bool ChangeIn(Target target, string place)
    {
        if (FindItem(target.Item) is not { } item)
            return false;
        switch (target.Kind)
        {
            case TargetKind.Meta when WhyNoChangeIn(item, place) == null:
                ChangeMetaIn(item, place);
                return true;
            case TargetKind.Material when target.Index >= 0 && target.Index < item.Materials.Count && WhyNoChangeIn(item, item.Materials[target.Index], place) == null:
                ChangeMaterialIn(item, target.Index, place);
                return true;
            default:
                return false;
        }
    }

    private (Target Target, string Place, string? From)? _selectedIn;

    /// <summary>
    /// Selects a part picked in an option's view, so the inspector shows it as that option sees it (<see cref="Access"/>).
    /// <paramref name="from"/>: the place the picked node comes from, when it is another option's own file or rows for the part.
    /// </summary>
    public void SelectIn(Target target, string place, string? from = null)
    {
        Selection = target;   // forgets the view it was picked in before
        _selectedIn = (target, place, from);
    }

    /// <summary>
    /// The option whose view the selection was picked in; null once anything is selected another way, even the same part,
    /// and once the option is gone.
    /// </summary>
    public string? SelectedIn => _selectedIn is { } picked && picked.Target == Selection && Exists(picked.Place) ? picked.Place : null;

    /// <summary>The place the node picked in an option's view comes from (see <see cref="SelectIn"/>); null when not known.</summary>
    public string? PickedFrom => SelectedIn != null ? _selectedIn!.Value.From : null;

    // Where the places the items shown as read name are now, after options changed address since their read: null while none did.
    private Func<string, string?>? _readdressed;

    /// <summary>
    /// Options of the open mod changed address (on a mod addressed by position, one was removed or moved): what is picked by
    /// place follows <paramref name="now"/>. A picked option that went leaves its group picked, and a part picked in its view
    /// is then picked plainly. The items shown as read follow at their next read (see <see cref="FollowMod"/>).
    /// </summary>
    public void FollowPlaces(Func<string, string?> now)
    {
        var before = _readdressed;
        _readdressed = before == null ? now : place => before(place) is { } was ? now(was) : null;

        var picked = _selectedIn;
        if (Selection is { Kind: TargetKind.Option, Option.Length: > 0 } option)
            Selection = now(option.Option) is { } moved ? Target.ForPackOption(moved)
                : PackPlace.TryParse(option.Option, out var group, out _) && FindGroup(group) != null ? Target.ForPackGroup(group) : null;
        if (picked is { } seen && seen.Target == Selection)
            _selectedIn = now(seen.Place) is { } place ? (seen.Target, place, seen.From is { } from ? now(from) : null) : null;
    }

    /// <summary>
    /// What a picked model, material or texture of <paramref name="item"/> is, by what it is rather than its position: the
    /// race or name, its place (through <paramref name="place"/>) and whether it is a copy. Null for anything else.
    /// </summary>
    private static string? PickedPart(PortItem item, Target picked, Func<string, string?> place)
    {
        string Where(string? option) => option == null ? "item" : place(option) ?? "gone";
        return picked.Kind switch
        {
            TargetKind.Model when picked.Index >= 0 && picked.Index < item.Models.Count && item.Models[picked.Index] is { } model
                => $"model|{model.RaceGender}|{Where(model.Option)}|{model.IsOptionCopy}|{model.UseVariants}",
            TargetKind.Material or TargetKind.Texture when picked.Index >= 0 && picked.Index < item.Materials.Count && item.Materials[picked.Index] is { } material
                => $"material|{material.Name.ToLowerInvariant()}|{Where(material.Option)}|{material.IsOptionCopy}",
            _ => null,
        };
    }

    /// <summary>How the inspector draws the selection: read only when it comes from underneath the option it was picked in; null outside an option's view.</summary>
    public PlaceAccess? Access => Selection is { } target && SelectedIn is { } viewed ? AccessOf(target, viewed, PickedFrom) : null;

    /// <summary>
    /// How the part <paramref name="target"/> names looks from <paramref name="viewed"/>: the option's own (its copy, its file
    /// for a slot, its metadata, or a part that goes there), or read only from the place it comes from: <paramref name="pickedFrom"/>
    /// when that place has its own file for the slot or its own metadata. Null for variants seen from an option of their group:
    /// they open as they do anywhere.
    /// </summary>
    public PlaceAccess? AccessOf(Target target, string viewed, string? pickedFrom = null)
    {
        if (FindItem(target.Item) is not { } item || viewed.Length == 0)
            return null;
        if (Find(viewed) is { } option && VariantGroupOf(item, target) == option.Group.Id)
            return null;
        string from = target.Kind switch
        {
            TargetKind.Model when target.Index >= 0 && target.Index < item.Models.Count => PlaceOf(item, item.Models[target.Index]),
            TargetKind.Material when target.Index >= 0 && target.Index < item.Materials.Count => PlaceOf(item, item.Materials[target.Index]),
            TargetKind.Texture when target.Index >= 0 && target.Index < item.Materials.Count
                                    && target.SubIndex >= 0 && target.SubIndex < item.Materials[target.Index].Textures.Count
                => PlaceOf(item, item.Materials[target.Index], item.Materials[target.Index].Textures[target.SubIndex]),
            _ => PlaceOf(item),
        };
        // A model or material copy is a target of its own; a slot's own file and an option's metadata are the slot's and the item's.
        bool own = string.Equals(from, viewed, StringComparison.OrdinalIgnoreCase)
                   || target.Kind is TargetKind.Texture or TargetKind.Meta && ChangesIn(target, viewed);
        string? file = target.Kind == TargetKind.Texture && !string.Equals(from, viewed, StringComparison.OrdinalIgnoreCase)
            ? item.Materials[target.Index].Textures[target.SubIndex].Changes.Find(c => string.Equals(c.Place, viewed, StringComparison.OrdinalIgnoreCase))?.SourcePath
            : null;
        string? fromFile = null;
        if (!own && pickedFrom != null && !string.Equals(pickedFrom, from, StringComparison.OrdinalIgnoreCase)
            && (target.Kind == TargetKind.Meta ? item.Meta.In(pickedFrom) != null : target.Kind == TargetKind.Texture && ChangesIn(target, pickedFrom)))
        {
            from = pickedFrom;
            fromFile = target.Kind == TargetKind.Texture
                ? item.Materials[target.Index].Textures[target.SubIndex].Changes.Find(c => string.Equals(c.Place, pickedFrom, StringComparison.OrdinalIgnoreCase))?.SourcePath
                : null;
        }
        return new PlaceAccess(viewed, !own, from, Label(from), own ? null : WhyNoChangeIn(target, viewed), file, fromFile);
    }

    /// <summary>The group whose options give the model or texture slot <paramref name="target"/> names its variants; null when it has none.</summary>
    private static Guid? VariantGroupOf(PortItem item, Target target) => target.Kind switch
    {
        TargetKind.Model when target.Index >= 0 && target.Index < item.Models.Count
                              && item.Models[target.Index] is { UseVariants: true, UseDummy: false } model => model.VariantGroup,
        TargetKind.Texture when target.Index >= 0 && target.Index < item.Materials.Count
                                && target.SubIndex >= 0 && target.SubIndex < item.Materials[target.Index].Textures.Count
                                && item.Materials[target.Index].Textures[target.SubIndex] is { UseVariants: true, UseWhiteDummy: false } slot => slot.VariantGroup,
        _ => null,
    };

    /// <summary>
    /// Gives place <paramref name="to"/> clones of the copies, texture changes and own metadata <paramref name="from"/> has, for a pasted copy
    /// of an option. What was put into <paramref name="from"/> whole (an item, or a part with no other of its kind) stays there alone.
    /// </summary>
    private void CopyChanges(string from, string to)
    {
        foreach (var item in Items)
        {
            var models = item.Models.Where(m => PlaceOf(item, m) == from && IsCopy(item, m)).ToList();
            foreach (var model in models)
            {
                var copy = model.Clone();
                copy.Option = to;
                item.Models.Add(copy);
            }
            if (models.Count > 0)
                SortModels(item);

            foreach (var material in item.Materials.Where(m => PlaceOf(item, m) == from && IsCopy(item, m)).ToList())
            {
                var copy = material.Clone();
                copy.Id = Guid.NewGuid();
                copy.Option = to;
                item.Materials.Add(copy);
            }

            foreach (var slot in item.Materials.SelectMany(m => m.Textures))
                foreach (var change in slot.Changes.Where(c => c.Place == from).ToList())
                    slot.Changes.Add(new TextureChange { Place = to, SourcePath = change.SourcePath });

            foreach (var timeline in item.Animation?.Timelines ?? [])
                foreach (var change in timeline.Changes.Where(c => c.Place == from).ToList())
                {
                    var copy = change.Clone();
                    copy.Place = to;
                    timeline.Changes.Add(copy);
                }

            if (item.Meta.In(from) is { } rows)
            {
                var copy = rows.Clone();
                copy.Place = to;
                item.Meta.InPlaces.Add(copy);
            }
        }
    }
}
