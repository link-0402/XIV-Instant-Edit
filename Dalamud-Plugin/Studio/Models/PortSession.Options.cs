using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Models;

/// <summary>What one option (or the default files) of the modpack's mod gets: an item, or one of an item's files put there on its own.</summary>
internal enum PlacedKind { Item, Model, Material, Texture, Variant, Animation }

/// <summary>One thing placed in an option, for the views that list an option's contents.</summary>
internal sealed record Placed(PlacedKind Kind, PortItem Item, string Label, string Detail, Target Target, string? File = null);

/// <summary>
/// The groups and options of the mod the modpack builds, and where each item and file of it goes.
/// An item goes into one place (the default files unless put into an option), its models and
/// materials with it unless put elsewhere, a material's textures with the material. A slot of
/// variants fills a group instead: each of its files goes into the option named after it (see
/// <see cref="VariantKeys"/>), so two slots of variants sharing a group put their files of the same
/// name, or in folders of the same name, into the same option.
/// </summary>
internal sealed partial class PortSession
{
    /// <summary>The largest number of options a multi-select group can have in Penumbra.</summary>
    public const int MaxMultiOptions = 32;

    public List<PackGroup> Groups => _store.Groups;

    public PackGroup? FindGroup(Guid id) => Groups.Find(g => g.Id == id);

    /// <summary>The group and option a place names, or null for the default files or a place no longer there.</summary>
    public (PackGroup Group, PackOption Option)? Find(string? place)
    {
        if (!PackPlace.TryParse(place, out var g, out var o) || FindGroup(g) is not { } group || group.Find(o) is not { } option)
            return null;
        return (group, option);
    }

    /// <summary>Whether a place can take files: the default files, or an option still there.</summary>
    public bool Exists(string? place) => string.IsNullOrEmpty(place) || Find(place) != null;

    /// <summary>"Default files", or "Group › Option".</summary>
    public string Label(string? place)
        => string.IsNullOrEmpty(place) ? "Default files" : Find(place) is { } found ? $"{found.Group.Name} › {found.Option.Name}" : "(removed option)";

    /// <summary>A place as saved, or the default files when what it names is gone.</summary>
    private string Valid(string? place) => Exists(place) ? place ?? PackPlace.Default : PackPlace.Default;

    // ── Where things go ──────────────────────────────────────────────────────

    public string PlaceOf(PortItem item) => Valid(item.Meta.Option);

    public string PlaceOf(PortItem item, RaceModelEntry model) => model.Option != null ? Valid(model.Option) : PlaceOf(item);

    public string PlaceOf(PortItem item, MaterialSetup material) => material.Option != null ? Valid(material.Option) : PlaceOf(item);

    public string PlaceOf(PortItem item, MaterialSetup material, TextureSlot texture)
        => texture.Option != null ? Valid(texture.Option) : PlaceOf(item, material);

    /// <summary>Whether a model is an option's own copy of a race the item has (made by "Change in this option", or read as one).</summary>
    public bool IsCopy(PortItem item, RaceModelEntry model) => model.IsOptionCopy;

    /// <summary>
    /// Puts an item into a place (its files follow unless put elsewhere). False, with the reason in the status,
    /// when that would bring it together with its own copy (see <see cref="WhyNotPlace(PortItem, string)"/>).
    /// </summary>
    public bool SetPlace(PortItem item, string place)
    {
        if (Refused(WhyNotPlace(item, place)))
            return false;
        item.Meta.Option = string.IsNullOrEmpty(place) ? null : place;
        JoinOwnAnimations(item);
        MarkDirty();
        return true;
    }

    /// <summary>
    /// Puts a model, material or texture into a place, or (null) lets it go with what it belongs to. A model or
    /// material refused by <c>WhyNotPlace</c> stays where it is, with the reason in the status.
    /// </summary>
    public void SetPlace(RaceModelEntry model, string? place)
    {
        if (Refused(WhyNotPlace(model, place)))
            return;
        model.Option = place;
        MarkDirty();
    }

    public void SetPlace(MaterialSetup material, string? place)
    {
        if (Refused(WhyNotPlace(material, place)))
            return;
        material.Option = place;
        MarkDirty();
    }

    public void SetPlace(TextureSlot texture, string? place)
    {
        if (Refused(WhyNotPlace(texture, place)))
            return;
        texture.Option = place;
        MarkDirty();
    }

    // ── Two of one kind in one place ─────────────────────────────────────────

    /// <summary>Why the item can't go into <paramref name="place"/>: a model, material or texture going with it would meet its own copy there. Null when it can.</summary>
    public string? WhyNotPlace(PortItem item, string place)
        => Clash(item, (owner, set) => ReferenceEquals(owner, item) ? place : set);

    /// <summary>Why a model can't go into <paramref name="place"/> (null: with its item): its race's other model is there. Null when it can.</summary>
    public string? WhyNotPlace(RaceModelEntry model, string? place)
        => Items.Find(i => i.Models.Contains(model)) is { } item
            ? Clash(item, (owner, set) => ReferenceEquals(owner, model) ? place : set)
            : null;

    /// <summary>Why a material can't go into <paramref name="place"/> (null: with its item): another material of its name, or a change of one of its textures, is there. Null when it can.</summary>
    public string? WhyNotPlace(MaterialSetup material, string? place)
        => Items.Find(i => i.Materials.Contains(material)) is { } item
            ? Clash(item, (owner, set) => ReferenceEquals(owner, material) ? place : set)
            : null;

    /// <summary>Why a texture can't go into <paramref name="place"/> (null: with its material): it has its own change there. Null when it can.</summary>
    public string? WhyNotPlace(TextureSlot texture, string? place)
        => Items.Find(i => i.Materials.Exists(m => m.Textures.Contains(texture))) is { } item
            ? Clash(item, (owner, set) => ReferenceEquals(owner, texture) ? place : set)
            : null;

    /// <summary>A model, material, texture, texture change or set of metadata rows of an item as the check below sees it: what one place may hold once, how the sentence names it, and its place.</summary>
    private readonly record struct PlacedPart(string Key, string Label, string Place);

    /// <summary>
    /// Where each part of <paramref name="item"/> goes when <paramref name="set"/> gives the place each owner (the item, a
    /// model, material, texture, texture change or a place's own metadata) is set to, given the place it is set to now (null: with what it belongs
    /// to). The same parts in the same order whatever <paramref name="set"/> says. A model or texture of variants fills its
    /// group's options instead of its place and a shared texture writes nothing, so they are left out.
    /// </summary>
    private List<PlacedPart> PartsOf(PortItem item, Func<object, string?, string?> set)
    {
        var parts = new List<PlacedPart>();
        var itemPlace = set(item, item.Meta.Option);
        foreach (var model in item.Models.Where(m => !m.UseVariants || m.UseDummy))
            parts.Add(new($"model {model.RaceGender.RaceCode}", item.Subject.HasRaces ? $"{model.RaceGender.DisplayName} models" : "models",
                Valid(set(model, model.Option) ?? itemPlace)));
        for (int m = 0; m < item.Materials.Count; m++)
        {
            var material = item.Materials[m];
            var materialPlace = set(material, material.Option) ?? itemPlace;
            parts.Add(new($"material {material.Name.ToLowerInvariant()}", $"{material.Name} materials", Valid(materialPlace)));
            for (int t = 0; t < material.Textures.Count; t++)
            {
                var tex = material.Textures[t];
                var key = $"texture {m} {t}";
                var label = $"{material.Name} · {TextureTypeInfo.DisplayName(tex.Type)} textures";
                if (!(tex.UseVariants && !tex.UseWhiteDummy) && !tex.IsShared)
                    parts.Add(new(key, label, Valid(set(tex, tex.Option) ?? materialPlace)));
                foreach (var change in tex.Changes)
                    parts.Add(new(key, label, Valid(set(change, change.Place))));
            }
        }
        foreach (var timeline in item.Animation?.Timelines ?? [])
        {
            var label = $"{timeline.Label} animations";
            if (timeline.PapSource.Length > 0 || timeline.TmbSource.Length > 0)
                parts.Add(new($"animation {timeline.Key}", label, Valid(itemPlace)));
            foreach (var change in timeline.Changes)
                parts.Add(new($"animation {timeline.Key}", label, Valid(set(change, change.Place))));
        }
        // The item's metadata where it goes, and the rows a place sets itself: one set per place.
        var metaLabel = item.Subject.Kind == SubjectKind.Hair ? "skeleton entries" : "metadata entries";
        parts.Add(new("meta", metaLabel, Valid(itemPlace)));
        foreach (var rows in item.Meta.InPlaces)
            parts.Add(new("meta", metaLabel, Valid(set(rows, rows.Place))));
        return parts;
    }

    /// <summary>
    /// "This would put two … in …" when setting the places <paramref name="set"/> gives (see <see cref="PartsOf"/>) brings two
    /// models of one race, two materials of one name, two files of one texture (its own and an option's change, or two
    /// changes) or two sets of metadata rows of <paramref name="item"/> together in one place; null when it doesn't. Two already together don't count:
    /// removing an option before this check existed could leave them so.
    /// </summary>
    private string? Clash(PortItem item, Func<object, string?, string?> set)
    {
        var now = PartsOf(item, (_, place) => place);
        var after = PartsOf(item, set);
        foreach (var same in Enumerable.Range(0, now.Count).GroupBy(i => (after[i].Key, after[i].Place)))
            if (same.Select(i => now[i].Place).Distinct().Count() > 1)
                return $"This would put two {after[same.First()].Label} in {Label(same.Key.Place)}.";
        return null;
    }

    /// <summary>Whether <paramref name="why"/> refuses an edit, said in the status.</summary>
    private bool Refused(string? why)
    {
        if (why == null)
            return false;
        Notify(why, Severity.Warning);
        return true;
    }

    // ── Shaping the structure ────────────────────────────────────────────────

    public PackGroup AddGroup(string name, bool multi)
    {
        var group = new PackGroup { Name = name.Trim(), Multi = multi };
        Groups.Add(group);
        MarkDirty();
        return group;
    }

    /// <summary>Adds an option to a group, or null when a multi-select group is full or players pick from the group's choices (see <see cref="AddChoice"/>).</summary>
    public PackOption? AddOption(PackGroup group, string name, string key = "")
    {
        if (group.HasChoices || group.Multi && group.Options.Count >= MaxMultiOptions)
            return null;
        var option = new PackOption { Name = name.Trim(), Key = key };
        group.Options.Add(option);
        MarkDirty();
        return option;
    }

    /// <summary>Why a group's options cannot be picked any number at once, or null when they can.</summary>
    public static string? WhyNotMulti(PackGroup group)
        => group.Options.Count > MaxMultiOptions ? $"A multi-select group can have at most {MaxMultiOptions} options. This one has {group.Options.Count}." : null;

    public void Rename(PackGroup group, string name)   { group.Name = name.Trim(); MarkDirty(); }

    public void Rename(PackOption option, string name)
    {
        if (IsCombination(option))
            return;
        option.Name = name.Trim();
        MarkDirty();
    }

    public void SetMulti(PackGroup group, bool multi)
    {
        if (multi && WhyNotMulti(group) != null || group.Multi == multi || group.HasChoices)
            return;
        // Penumbra keeps the pick over a switch: a Single group's option stays on, of a Multi group's the first.
        var first = group.Multi ? group.Options.FirstOrDefault(o => o.OnByDefault) : group.Options.FirstOrDefault(group.StartsOn);
        group.Multi = multi;
        foreach (var option in group.Options)
            option.OnByDefault = ReferenceEquals(option, first);
        MarkDirty();
    }

    /// <summary>Sets whether an option is on before the player picks; a Single group always has exactly one, so turning its option off does nothing.</summary>
    public void SetOnByDefault(PackGroup group, PackOption option, bool on)
    {
        if (group.StartsOn(option) == on || !group.Multi && !on || group.HasChoices)
            return;
        if (!group.Multi)
            foreach (var other in group.Options)
                other.OnByDefault = false;
        option.OnByDefault = on;
        MarkDirty();
    }

    /// <summary>Moves an option any number of places within its group (the order players see).</summary>
    public void MoveOption(PackGroup group, int index, int delta)
    {
        if (!group.Combining)
            MoveIn(group.Options, index, delta);
    }

    public void MoveGroup(PackGroup group, int delta) => MoveIn(Groups, Groups.IndexOf(group), delta);

    private void MoveIn<T>(List<T> list, int index, int delta)
    {
        int to = index + delta;
        if (delta == 0 || index < 0 || index >= list.Count || to < 0 || to >= list.Count)
            return;
        var entry = list[index];
        list.RemoveAt(index);
        list.Insert(to, entry);
        MarkDirty();
    }

    /// <summary>
    /// Lets <paramref name="place"/>'s parts apply over <paramref name="over"/>'s: its group goes just after that one's (the later
    /// group wins), or inside one pick-any group its option just before that one (the earlier option wins).
    /// </summary>
    public void LetWin(string place, string over)
    {
        if (Find(place) is not { } mine || Find(over) is not { } theirs || mine.Option == theirs.Option)
            return;
        if (mine.Group == theirs.Group)
        {
            mine.Group.Options.Remove(mine.Option);
            mine.Group.Options.Insert(mine.Group.Options.IndexOf(theirs.Option), mine.Option);
            mine.Option.Priority = Math.Max(mine.Option.Priority, theirs.Option.Priority);
        }
        else
        {
            Groups.Remove(mine.Group);
            Groups.Insert(Groups.IndexOf(theirs.Group) + 1, mine.Group);
            mine.Group.Priority = Math.Max(mine.Group.Priority, theirs.Group.Priority);
        }
        MarkDirty();
    }

    /// <summary>
    /// Takes an option out; whatever was put into it goes back with what it belongs to (an item to the
    /// default files). An option made for variant files leaves those files out of the mod. Its loose files,
    /// swaps and metadata entries belong to nothing else, so they go with it.
    /// </summary>
    public void RemoveOption(PackGroup group, PackOption option)
    {
        if (group.Combining)
            return;
        // An option made by hand takes variant files by its own name.
        RefreshVariantFiles();
        var filled = VariantSlots().Where(s => s.Group == group.Id).SelectMany(s => FilesIn(group, option, s.Slot).Select(f => VariantKeysOf(s.Slot)[f])).ToList();
        group.Options.Remove(option);
        foreach (var key in option.AlsoKeys.Prepend(option.Key).Concat(filled).Where(k => k.Length > 0))
            if (!group.IsLeftOut(key))
                group.LeftOut.Add(key);
        Forget(p => PackPlace.TryParse(p, out var g, out var o) && g == group.Id && o == option.Id);
        if (Selection is { Kind: TargetKind.Option } s && s.Option == PackPlace.Of(group.Id, option.Id))
            Selection = Target.ForPackGroup(group.Id);
        MarkDirty();
    }

    /// <summary>Takes out the groups a removed part had filled, where that leaves nothing in any of their options.</summary>
    private void DropEmptied(IEnumerable<Guid?> filled)
    {
        foreach (var id in filled.OfType<Guid>().Distinct().ToList())
            if (FindGroup(id) is { } group && VariantSlotsOf(group).Count == 0
                && !group.Options.Any(o => HasContents(PackPlace.Of(group.Id, o.Id))))
                RemoveGroup(group);
    }

    /// <summary>
    /// Takes a group out with its options, and what was set up to fill it: its variant textures go, and its variant models
    /// are emptied. A slot left as it was would only get a new group.
    /// </summary>
    public void RemoveGroup(PackGroup group)
    {
        Groups.Remove(group);
        Forget(p => PackPlace.TryParse(p, out var g, out _) && g == group.Id);
        foreach (var item in Items)
        {
            foreach (var model in item.Models.Where(m => m.VariantGroup == group.Id))
            {
                model.VariantGroup = null;
                if (model is not { UseVariants: true, UseDummy: false })
                    continue;
                model.UseVariants = false;
                model.SourcePath  = string.Empty;
                model.VariantPaths.Clear();
                model.VariantNames.Clear();
            }
            foreach (var material in item.Materials)
                foreach (var tex in material.Textures.Where(t => t.VariantGroup == group.Id).ToList())
                {
                    tex.VariantGroup = null;
                    if (tex is not { UseVariants: true, UseWhiteDummy: false, IsShared: false })
                        continue;
                    DyeableSetup.ReleaseIndex(material, tex);
                    material.Textures.Remove(tex);
                    ItemReindexed(item);
                }
        }
        if (Selection is { Kind: TargetKind.Group or TargetKind.Option } s
            && (s.Root == group.Id.ToString("D") || PackPlace.TryParse(s.Option, out var g, out _) && g == group.Id))
            Selection = null;
        MarkDirty();
    }

    /// <summary>
    /// Everything put into a place that is going away goes back with what it belongs to, and what the place changed
    /// goes with it: its own copies of a model or material, its texture changes and its own metadata rows. Read from
    /// the places as saved, since the place is already gone.
    /// </summary>
    private void Forget(Func<string?, bool> gone)
    {
        foreach (var item in Items)
            if (ForgetGone(item, gone))
                ItemReindexed(item);
    }

    /// <summary>A model or material selected by its position may have moved: the item is selected instead.</summary>
    public void ItemReindexed(PortItem item)
    {
        if (Selection is { Kind: TargetKind.Model or TargetKind.Material or TargetKind.Texture } picked && picked.Item == item.Key)
            Selection = new Target(TargetKind.Item, item.Key);
    }

    /// <summary>
    /// What of <paramref name="item"/> was put into places that went (<paramref name="gone"/>): the item, an original model or
    /// material, or a texture's file there comes back with what it belongs to; an option's copy, a texture change and own
    /// metadata rows there go. Back in its own place, the item's own part wins over a copy or change of it there, as keeping
    /// an option's files does on disk, and rows it had there fill in what it has none of. Parts in <paramref name="spared"/>
    /// are left as they are. True when a model or material was taken out.
    /// </summary>
    internal static bool ForgetGone(PortItem item, Func<string?, bool> gone, IReadOnlySet<object>? spared = null)
    {
        static bool same(string? a, string? b) => string.Equals(a ?? PackPlace.Default, b ?? PackPlace.Default, StringComparison.OrdinalIgnoreCase);
        if (gone(item.Meta.Option)) item.Meta.Option = null;
        var home = item.Meta.Option;
        item.Meta.InPlaces.RemoveAll(p => gone(p.Place));
        foreach (var rows in item.Meta.InPlaces.Where(p => same(p.Place, home)).ToList())
        {
            if (item.Meta.EqpEntry == null && rows.OwnEqp)
                item.Meta.TakeEqp(rows);
            foreach (var (race, id) in rows.EstByRace)
                item.Meta.EstByRace.TryAdd(race, id);
            item.Meta.InPlaces.Remove(rows);
        }

        int models = item.Models.Count, materials = item.Materials.Count;
        item.Models.RemoveAll(m => m.IsOptionCopy && gone(m.Option));
        foreach (var model in item.Models.Where(m => gone(m.Option))) model.Option = null;
        item.Models.RemoveAll(m => m.IsOptionCopy && m.Option != null && same(m.Option, home) && spared?.Contains(m) != true
                                   && item.Models.Exists(o => !o.IsOptionCopy && o.RaceGender == m.RaceGender && same(o.Option ?? home, home)));
        for (int i = item.Materials.Count - 1; i >= 0; i--)
        {
            var material = item.Materials[i];
            if (material.IsOptionCopy && (gone(material.Option)
                || material.Option != null && same(material.Option, home) && spared?.Contains(material) != true
                   && item.Materials.Exists(o => !o.IsOptionCopy && string.Equals(o.Name, material.Name, StringComparison.OrdinalIgnoreCase) && same(o.Option ?? home, home))))
                PortSession.TakeOutMaterial(item, i);
        }
        foreach (var material in item.Materials)
        {
            if (gone(material.Option)) material.Option = null;
            if (material.CopiedFrom != null && gone(material.CopiedFrom)) material.CopiedFrom = null;
            foreach (var tex in material.Textures)
            {
                if (gone(tex.Option)) tex.Option = null;
                var own = tex.Option ?? material.Option ?? home;
                tex.Changes.RemoveAll(c => gone(c.Place) || same(c.Place, own) && spared?.Contains(c) != true);
            }
        }
        foreach (var timeline in item.Animation?.Timelines ?? [])
            timeline.Changes.RemoveAll(c => gone(c.Place));
        JoinOwnAnimations(item);
        PromoteLoneCopies(item);
        return item.Models.Count != models || item.Materials.Count != materials;
    }

    // ── Variants ─────────────────────────────────────────────────────────────

    /// <summary>A slot's variant files and the name each gives its option (<see cref="VariantKeys"/>).</summary>
    private sealed record SlotVariants(List<string> Files, Dictionary<string, string> Keys)
    {
        /// <summary>The name of each of <see cref="Files"/>, in the same order.</summary>
        public List<string> InOrder { get; } = Files.Select(f => Keys[f]).ToList();
    }

    /// <summary>The variant files a slot was last seen to have, by the slot (refreshed by <see cref="RefreshVariantFiles"/>).</summary>
    private readonly Dictionary<object, SlotVariants> _variantFiles = new(ReferenceEqualityComparer.Instance);

    private static readonly IReadOnlyDictionary<string, string> NoKeys = new Dictionary<string, string>();

    /// <summary>The variant files of a slot as last read (images of a texture's folder, or a model's picked files).</summary>
    public IReadOnlyList<string> VariantFiles(object slot) => _variantFiles.TryGetValue(slot, out var variants) ? variants.Files : Array.Empty<string>();

    /// <summary>The name each of a slot's <see cref="VariantFiles"/> gives its option.</summary>
    public IReadOnlyDictionary<string, string> VariantKeysOf(object slot) => _variantFiles.TryGetValue(slot, out var variants) ? variants.Keys : NoKeys;

    /// <summary>The variant files of a slot that go into <paramref name="option"/>.</summary>
    private IEnumerable<string> FilesIn(PackGroup group, PackOption option, object slot)
    {
        if (!_variantFiles.TryGetValue(slot, out var variants))
            yield break;
        for (int i = 0; i < variants.Files.Count; i++)
            if (GoesInto(group, option, variants.InOrder[i]))
                yield return variants.Files[i];
    }

    /// <summary>Whether <see cref="OptionFor"/> gives <paramref name="option"/>. Asked for every option each frame, so the group is only searched for a name the option can take.</summary>
    private static bool GoesInto(PackGroup group, PackOption option, string key)
        => (option.Takes(key) || option.Key.Length == 0 && (key.Length == 0 || string.Equals(option.Name, key, StringComparison.OrdinalIgnoreCase)))
           && OptionFor(group, key) == option;

    /// <summary>A variant file's file name without extension, the name its option takes unless another file of its slot has it too.</summary>
    public static string VariantKey(string file) => Path.GetFileNameWithoutExtension(file);

    /// <summary>
    /// The name each variant file of a slot gives its option: its file name without extension. A file named like
    /// one before it but in another folder (a colour variant in a folder of its own, as Substance Painter exports
    /// them) takes the name of the folders that tell it apart instead ("Red"), so adding a file never renames another.
    /// A file among <paramref name="given"/> (the slot's names) keeps that name, so taking one away doesn't either.
    /// </summary>
    public static Dictionary<string, string> VariantKeys(IReadOnlyList<string> files, IReadOnlyList<VariantName>? given = null)
    {
        if (given is { Count: > 0 })
        {
            var kept = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in given)
                kept.TryAdd(name.File, name.Key);
            // Named files first: a new one is told apart from them.
            var named = VariantKeys(files.OrderBy(f => kept.ContainsKey(f) ? 0 : 1).ToList());
            var taken = files.Where(kept.ContainsKey).Select(f => kept[f]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (kept.TryGetValue(file, out var key))
                    named[file] = key;
                // A file that replaced another has that one's name: a new file called so takes its folder's.
                else if (taken.Contains(named[file]))
                    taken.Add(named[file] = Services.Project.ModPaste.UniqueName(taken, Path.GetFileName(Path.GetDirectoryName(file)) is { Length: > 0 } folder ? folder : named[file]));
            }
            return named;
        }

        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var named in files.GroupBy(VariantKey, StringComparer.OrdinalIgnoreCase))
        {
            var same = named.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var folders = same.Select(f => (Path.GetDirectoryName(f) ?? string.Empty).Split('\\', '/', StringSplitOptions.RemoveEmptyEntries)).ToList();
            int common = 0;
            while (folders.All(f => f.Length > common && string.Equals(f[common], folders[0][common], StringComparison.OrdinalIgnoreCase)))
                common++;
            for (int i = 0; i < same.Count; i++)
            {
                bool besideFirst = folders[i].SequenceEqual(folders[0], StringComparer.OrdinalIgnoreCase);
                var apart = string.Join(' ', folders[i].Skip(common));
                keys[same[i]] = besideFirst ? named.Key
                              : apart.Length > 0 ? apart
                              : folders[i].Length > 0 ? folders[i][^1] : named.Key;
            }
        }
        return keys;
    }

    /// <summary>
    /// What the options of files named alike in different folders are called: each file's own folder, with as many of the
    /// folders above it as it takes to tell them apart. Other files are not in it: they go by their file names. A file's
    /// key (<see cref="VariantKeys"/>) stays what it was, so naming an option never moves a file out of it.
    /// </summary>
    public static Dictionary<string, string> VariantFolders(IReadOnlyList<string> files)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var named in files.Distinct(StringComparer.OrdinalIgnoreCase).GroupBy(VariantKey, StringComparer.OrdinalIgnoreCase))
        {
            var folders = named.GroupBy(f => Path.GetDirectoryName(f) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Select(f => (Files: f.ToList(), Path: f.Key.Split('\\', '/', StringSplitOptions.RemoveEmptyEntries))).ToList();
            if (folders.Count < 2)
                continue;
            foreach (var folder in folders.Where(f => f.Path.Length > 0))
            {
                int depth = 1;
                while (depth < folder.Path.Length && folders.Exists(other => other.Path != folder.Path
                           && other.Path.TakeLast(depth).SequenceEqual(folder.Path.TakeLast(depth), StringComparer.OrdinalIgnoreCase)))
                    depth++;
                foreach (var file in folder.Files)
                    names[file] = string.Join(' ', folder.Path.TakeLast(depth));
            }
        }
        return names;
    }

    /// <summary>A slot's variant files as listed: each file name, with the name of its option where that isn't the file's own.</summary>
    public static List<string> VariantNames(IReadOnlyList<string> files, IReadOnlyList<VariantName>? given = null) => Listed(files, VariantKeys(files, given));

    /// <summary>The same, with the names the options have now.</summary>
    public List<string> VariantNames(object slot, IReadOnlyList<string> files) => Listed(files, VariantOptionNames(slot, files));

    private static List<string> Listed(IReadOnlyList<string> files, Dictionary<string, string> names)
        => files.Select(f => names.TryGetValue(f, out var name) && !string.Equals(name, VariantKey(f), StringComparison.OrdinalIgnoreCase)
            ? $"{Path.GetFileName(f)} ({name})" : Path.GetFileName(f)).ToList();

    /// <summary>The name of the option each of a slot's variant files goes into, or for one without an option its key.</summary>
    public Dictionary<string, string> VariantOptionNames(object slot, IReadOnlyList<string> files)
    {
        var names = VariantKeys(files, slot is RaceModelEntry model ? model.VariantNames : ((TextureSlot)slot).VariantNames);
        if (GroupOf(slot) is { } group)
            foreach (var (file, key) in names.ToList())
                if (OptionFor(group, key) is { } option)
                    names[file] = option.Name;
        return names;
    }

    /// <summary>
    /// The option of a group a variant file goes into, by the name it gives its option: the one made for that
    /// name, else one another option of that name was moved into, else one named so.
    /// </summary>
    public static PackOption? OptionFor(PackGroup group, string key)
        => group.Options.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.OrdinalIgnoreCase))
        ?? group.Options.FirstOrDefault(o => o.Takes(key))
        ?? group.Options.FirstOrDefault(o => o.Key.Length == 0 && string.Equals(o.Name, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Makes sure every slot of variants has a group, and each of its files an option in it (made for
    /// its file name, so renaming the option keeps it). Options are never taken out here: one whose
    /// file is gone stays until it is removed by hand. Returns whether anything changed.
    /// </summary>
    public bool SyncVariantGroups()
    {
        bool changed = false;
        RefreshVariantFiles();
        foreach (var item in Items)
        {
            foreach (var model in item.Models.Where(m => m.UseVariants && !m.UseDummy))
            {
                var variants = _variantFiles[model];
                if (variants.Files.Count < FilesForGroup(VariantGroupOf(model)))
                    continue;
                var group = EnsureGroup(model.VariantGroup, $"{item.Subject.DisplayName} · {model.RaceGender.DisplayName} model", g => model.VariantGroup = g);
                if (Fill(group, variants))
                    changed = true;
                KeepNames(model.VariantNames, variants);
            }

            foreach (var material in item.Materials)
            {
                foreach (var tex in material.Textures.Where(t => t.UseVariants && !t.UseWhiteDummy && !t.IsShared))
                {
                    var variants = _variantFiles[tex];
                    if (variants.Files.Count < FilesForGroup(VariantGroupOf(tex)))
                        continue;
                    var group = EnsureGroup(tex.VariantGroup, $"{material.Name} · {TextureTypeInfo.DisplayName(tex.Type)}", g => tex.VariantGroup = g);
                    if (Fill(group, variants))
                        changed = true;
                    KeepNames(tex.VariantNames, variants);
                }
            }
        }
        if (changed)
            MarkFollowUp();   // part of the edit that needs the group, if any; no Undo step of its own
        return changed;

        PackGroup EnsureGroup(Guid? id, string name, Action<Guid> link)
        {
            if (id is { } existing && FindGroup(existing) is { HasChoices: false } found)
                return found;
            var made = new PackGroup { Name = name };
            Groups.Add(made);
            link(made.Id);
            changed = true;
            return made;
        }

        // A file an open mod already has in an option stays there: it needs none made for it, and no name kept.
        bool Placed(string file) => _mod?.Read.VariantOptions.ContainsKey(file) == true;

        // Only a name worked out from the files beside it can change. A file that goes leaves its name, so it finds its option
        // when it is back; names are saved with the next edit.
        void KeepNames(List<VariantName> names, SlotVariants variants)
        {
            foreach (var file in variants.Files.GroupBy(VariantKey, StringComparer.OrdinalIgnoreCase)
                         .Where(same => same.Skip(1).Any() || !string.Equals(variants.Keys[same.First()], same.Key, StringComparison.OrdinalIgnoreCase)).SelectMany(same => same))
                if (!Placed(file) && !names.Exists(n => string.Equals(n.File, file, StringComparison.OrdinalIgnoreCase)))
                    names.Add(new VariantName { File = file, Key = variants.Keys[file] });
        }

        bool Fill(PackGroup group, SlotVariants variants)
        {
            bool added = false;
            var folders = VariantFolders(variants.Files);
            bool Taken(string name) => group.Options.Exists(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase));
            foreach (var file in variants.Files.Where(f => !Placed(f)))
            {
                // A file named like one in another folder, or like an option already there, takes its folder's name;
                // its option keeps the file's key, which is what the saves and checks look it up by.
                var key = variants.Keys[file];
                if (OptionFor(group, key) != null || group.IsLeftOut(key))
                    continue;
                var name = folders.GetValueOrDefault(file, key);
                // Another slot's file from a folder of that name has the option already: both go into it.
                if (folders.ContainsKey(file) && group.Options.Find(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)) is { } shared
                    && !variants.Files.Any(f => OptionFor(group, variants.Keys[f]) == shared))
                {
                    shared.AlsoKeys.Add(key);
                    added = true;
                    continue;
                }
                if (Taken(name))
                    name = key;
                if (Taken(name) && Path.GetFileName(Path.GetDirectoryName(file)) is { Length: > 0 } folder)
                    name = folder;
                if (group.Multi && group.Options.Count >= MaxMultiOptions)
                    break;
                group.Options.Add(new PackOption { Name = name, Key = key });
                added = true;
            }

            // The first of them was alone when its option was named after the file: beside others named by their folders it is too.
            foreach (var (file, folder) in folders)
                if (!Placed(file) && string.Equals(variants.Keys[file], VariantKey(file), StringComparison.OrdinalIgnoreCase)
                    && OptionFor(group, variants.Keys[file]) is { } option && option.Key == variants.Keys[file] && option.Name == option.Key && !Taken(folder)
                    && folders.Keys.Any(f => !string.Equals(f, file, StringComparison.OrdinalIgnoreCase) && NamedByFolder(f, VariantKey(file))))
                {
                    option.Name = folder;
                    added = true;
                }
            return added;

            bool NamedByFolder(string file, string name)
                => string.Equals(VariantKey(file), name, StringComparison.OrdinalIgnoreCase)
                   && Path.GetFileName(Path.GetDirectoryName(file)) is { Length: > 0 } own && variants.Keys[file].EndsWith(own, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The files a slot needs before a group is made for it. An open mod writes the group straight away and
    /// reads a group of one option back as a plain file, so there it waits for a second file.
    /// </summary>
    private int FilesForGroup(PackGroup? existing) => _mod != null && existing == null ? 2 : 1;

    /// <summary>
    /// What the mod window runs each time it checks the items again: groups for the edits not saved yet.
    /// Not after a read of the mod, whose slots already have the groups and options they were written in.
    /// </summary>
    public void SyncEditedVariants()
    {
        if (_dirty)
            SyncVariantGroups();
    }

    /// <summary>Reads every slot's variant files again (what <see cref="VariantFiles"/> answers), changing no group.</summary>
    public void RefreshVariantFiles()
    {
        _variantFiles.Clear();
        foreach (var item in Items)
        {
            foreach (var model in item.Models.Where(m => m.UseVariants && !m.UseDummy))
                Read(model, model.VariantPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList(), model.VariantNames);
            foreach (var tex in item.Materials.SelectMany(m => m.Textures).Where(t => t.UseVariants && !t.UseWhiteDummy && !t.IsShared))
                Read(tex, TextureSources.VariantImages(tex), tex.VariantNames);
        }

        void Read(object slot, List<string> files, List<VariantName> names) => _variantFiles[slot] = new(files, VariantKeys(files, names));
    }

    /// <summary>Lets a variant file left out of a group back in: it gets its option again.</summary>
    public void BringBack(PackGroup group, string key)
    {
        group.LeftOut.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        MarkDirty();
        SyncVariantGroups();
    }

    /// <summary>The group a slot of variants fills, if it has one.</summary>
    public PackGroup? VariantGroupOf(TextureSlot tex) => tex.VariantGroup is { } id ? FindGroup(id) : null;
    public PackGroup? VariantGroupOf(RaceModelEntry model) => model.VariantGroup is { } id ? FindGroup(id) : null;

    /// <summary>Points a slot of variants at another group (null: one of its own, made with the next refresh).</summary>
    public void SetVariantGroup(TextureSlot tex, Guid? group)        { tex.VariantGroup = group; MarkDirty(); SyncVariantGroups(); }
    public void SetVariantGroup(RaceModelEntry model, Guid? group)   { model.VariantGroup = group; MarkDirty(); SyncVariantGroups(); }

    // ── What is where ────────────────────────────────────────────────────────

    /// <summary>
    /// Everything put into a place: the items it holds, then each model, material or texture of
    /// another item put there on its own or changed there, then the variant files that go into it.
    /// </summary>
    public List<Placed> ContentsOf(string place)
    {
        var result = new List<Placed>();
        foreach (var item in Items)
        {
            var itemPlace = PlaceOf(item);
            if (itemPlace == place)
                result.Add(new Placed(PlacedKind.Item, item, item.Subject.DisplayName, $"{item.Subject.KindLabel} · {item.Subject.IdDisplay}",
                    new Target(TargetKind.Item, item.Key)));

            foreach (var timeline in item.Animation?.Timelines ?? [])
                foreach (var change in timeline.Changes.Where(c => c.HasFiles && Valid(c.Place) == place && place != itemPlace))
                    result.Add(new Placed(PlacedKind.Animation, item, timeline.Label, item.Subject.DisplayName,
                        new Target(TargetKind.Item, item.Key), change.PapSource.Length > 0 ? change.PapSource : change.TmbSource));

            for (int i = 0; i < item.Models.Count; i++)
            {
                var model = item.Models[i];
                if (model.UseVariants && !model.UseDummy)
                    continue;
                var modelPlace = PlaceOf(item, model);
                if (modelPlace == place && modelPlace != itemPlace)
                    result.Add(new Placed(PlacedKind.Model, item, $"{model.RaceGender.DisplayName} model", item.Subject.DisplayName,
                        new Target(TargetKind.Model, item.Key, i)));
            }

            for (int m = 0; m < item.Materials.Count; m++)
            {
                var material = item.Materials[m];
                var materialPlace = PlaceOf(item, material);
                if (materialPlace == place && materialPlace != itemPlace)
                    result.Add(new Placed(PlacedKind.Material, item, material.Name, item.Subject.DisplayName,
                        new Target(TargetKind.Material, item.Key, m)));
                for (int t = 0; t < material.Textures.Count; t++)
                {
                    var tex = material.Textures[t];
                    // A texture changed here: this place writes its own file for the slot.
                    foreach (var change in tex.Changes.Where(c => Valid(c.Place) == place))
                        result.Add(new Placed(PlacedKind.Texture, item, $"{material.Name} · {TextureTypeInfo.DisplayName(tex.Type)}", item.Subject.DisplayName,
                            new Target(TargetKind.Texture, item.Key, m, t), change.SourcePath));
                    if (tex.UseVariants && !tex.UseWhiteDummy || tex.IsShared)
                        continue;
                    var texPlace = PlaceOf(item, material, tex);
                    if (texPlace == place && texPlace != materialPlace)
                        result.Add(new Placed(PlacedKind.Texture, item, $"{material.Name} · {TextureTypeInfo.DisplayName(tex.Type)}", item.Subject.DisplayName,
                            new Target(TargetKind.Texture, item.Key, m, t)));
                }
            }
        }

        // Variant files go into the option made for their name.
        if (Find(place) is { } found)
        {
            foreach (var item in Items)
            {
                for (int i = 0; i < item.Models.Count; i++)
                {
                    var model = item.Models[i];
                    if (model.UseVariants && model.VariantGroup == found.Group.Id)
                        foreach (var file in FilesIn(found.Group, found.Option, model))
                            result.Add(new Placed(PlacedKind.Variant, item, $"{model.RaceGender.DisplayName} model", Path.GetFileName(file),
                                new Target(TargetKind.Model, item.Key, i), file));
                }
                for (int m = 0; m < item.Materials.Count; m++)
                {
                    var material = item.Materials[m];
                    for (int t = 0; t < material.Textures.Count; t++)
                    {
                        var tex = material.Textures[t];
                        if (tex.UseVariants && tex.VariantGroup == found.Group.Id)
                            foreach (var file in FilesIn(found.Group, found.Option, tex))
                                result.Add(new Placed(PlacedKind.Variant, item, $"{material.Name} · {TextureTypeInfo.DisplayName(tex.Type)}", Path.GetFileName(file),
                                    new Target(TargetKind.Texture, item.Key, m, t), file));
                    }
                }
            }
        }
        return result;
    }

    /// <summary>The slots of variants that fill a group, as targets with a label each.</summary>
    public List<(Target Target, string Label)> VariantSlotsOf(PackGroup group)
    {
        var result = new List<(Target, string)>();
        foreach (var item in Items)
        {
            for (int i = 0; i < item.Models.Count; i++)
                if (item.Models[i].UseVariants && item.Models[i].VariantGroup == group.Id)
                    result.Add((new Target(TargetKind.Model, item.Key, i), $"{item.Subject.DisplayName} · {item.Models[i].RaceGender.DisplayName} model"));
            for (int m = 0; m < item.Materials.Count; m++)
                for (int t = 0; t < item.Materials[m].Textures.Count; t++)
                    if (item.Materials[m].Textures[t] is { UseVariants: true } tex && tex.VariantGroup == group.Id)
                        result.Add((new Target(TargetKind.Texture, item.Key, m, t), $"{item.Materials[m].Name} · {TextureTypeInfo.DisplayName(tex.Type)}"));
        }
        return result;
    }
}
