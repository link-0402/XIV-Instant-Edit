using System.Collections.Immutable;
using System.Numerics;
using System.Text.RegularExpressions;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations;

/// <summary>
/// What a save of a bending prop on a game prop slot writes beside the animation: the slot's superset skeleton, its weapon.pap
/// with a clip per race, the item's model, materials and textures (<see cref="Files"/>), the material version folders that share
/// each material (<see cref="Aliases"/>), and the IMC edit that shows the slot's body (<see cref="Imc"/>).
/// </summary>
internal sealed record GearPropFiles(ImmutableDictionary<string, byte[]> Files, ImmutableDictionary<string, string> Aliases,
    ImmutableArray<ImcManipulation> Imc)
{
    public static readonly GearPropFiles None = new(ImmutableDictionary<string, byte[]>.Empty, ImmutableDictionary<string, string>.Empty, []);

    /// <summary> The files a preview's temporary mod holds: <see cref="Files"/>, and each alias with its target's bytes (that mod has no alias to follow). </summary>
    public ImmutableDictionary<string, byte[]> Flat => PropCopies.Flatten(new PropCopy(Files, Aliases, []));

    /// <summary> The meta a preview's temporary mod carries: <paramref name="placed"/>'s attach overrides and <see cref="Imc"/>, encoded; empty for neither. </summary>
    public string Manipulations(IReadOnlyList<AtchManipulation> placed) =>
        placed.Count == 0 && Imc.IsEmpty ? string.Empty : PenumbraMetaEncoder.Encode(placed, Imc);
}

/// <summary>
/// What a bending prop's view edits on (<see cref="AnimationEditService.PropViewAsync"/>): the prop's skeleton and bone layout, where
/// it hangs on its owner, and for As saved the saved clip of the clip's race decoded on that skeleton (<paramref name="AsSavedOffered"/>
/// when there is one).
/// </summary>
internal sealed record PropViewData(SkeletonDescription Skeleton, ImmutableArray<GearPropBone> Layout, PropAttach Attach, MotionClip? Saved,
    bool AsSavedOffered);

internal sealed partial class AnimationEditService
{
    /// <summary> The race a human animation path is for (101 for c0101); null for any other path. </summary>
    internal static ushort? RaceOfPath(string gamePath) =>
        HumanPath().Match(gamePath.Replace('\\', '/')) is { Success: true } match && ushort.TryParse(match.Groups[1].Value, out var race) ? race : null;

    /// <summary> The race a gear model was made for: the <c>cNNNN</c> its file name starts with; null when it names none. </summary>
    internal static ushort? ModelRace(string sourceModel) =>
        GearModelName().Match(sourceModel.Replace('\\', '/')) is { Success: true } match && ushort.TryParse(match.Groups[1].Value, out var race) ? race : null;

    private static string HumanSkeletonPath(ushort race) => $"chara/human/c{race:D4}/skeleton/base/b0001/skl_c{race:D4}b0001.sklb";

    /// <summary> The game prop slots <paramref name="doc"/> has a summon on, with or without a source. </summary>
    internal static ImmutableArray<GearPropSlot> SlotsHeld(TimelineDocument? doc) =>
        doc == null ? [] : [.. GearPropSlots.All.Where(slot => GearPropSlots.Holds(doc, slot))];

    /// <summary>
    /// The slots whose earlier files an In place save of <paramref name="saved"/> takes out: those the clip as <paramref name="opened"/>
    /// holds, but for one <paramref name="saved"/> still has a summon on without a source (its files couldn't be read back), which
    /// keeps its files and IMC edit as they are.
    /// </summary>
    internal static ImmutableArray<GearPropSlot> SlotsToDrop(TimelineDocument? opened, TimelineDocument saved) =>
        [.. SlotsHeld(opened).Where(slot => saved.Events.IsDefault || !saved.Events.Any(ev => ev.Source == null && SummonSlot(ev) == slot))];

    /// <summary>
    /// The slot files and IMC edits a preview of <paramref name="document"/> shows its bending props with, as a save would write them
    /// (<see cref="GearPropFilesAsync"/>), for one race: the one in <paramref name="built"/>'s path, from its bytes. None for a face,
    /// an expression or a document without a bending prop. <paramref name="previewFolder"/> is the workspace's own running preview
    /// session folder, if any: its files don't make a slot busy.
    /// </summary>
    internal Task<GearPropFiles> PreviewGearPropFilesAsync(AnimationTimelineSource source, TimelineDocument document, AnimationTimelineBuild built,
        string? previewFolder, CancellationToken token)
    {
        PropMotions.RequireWhole(document);
        if (source.Standalone || document.Face != null || document.Events.IsDefault || !document.Events.Any(e => e.Source?.Slot != null))
            return Task.FromResult(GearPropFiles.None);
        var racePaps = new Dictionary<ushort, (byte[] Pap, int Binding)>();
        if (RaceOfPath(built.GamePath) is { } race)
            racePaps[race] = (built.Bytes, new AnimationPap(built.Bytes).Entries[source.EntryIndex].Binding);
        return GearPropFilesAsync(source, document, AnimationDestination.NewMod, racePaps, token, preview: true, previewFolder);
    }

    /// <summary>
    /// The files and IMC edits saving <paramref name="document"/>'s bending props writes, one prop per slot. For each: the slot's game
    /// skeleton with the item's bones appended, resting as the model's own race has them (the race in its file name, from the
    /// collection; a source opened from disk keeps the rests of the mod's slot skeleton); the game's weapon.pap with one clip per race
    /// of <paramref name="racePaps"/> that has a row, each baked from that race's saved body clip on that race's skeleton from the
    /// collection, relative to its attach table's entry for the slot at State_2; the item's model, materials and textures; the IMC
    /// edit. A prop with motion of its own (<see cref="TimelineDocument.PropMotion"/>) gets each race's clip by
    /// <see cref="PropMotions.PlanRace"/>: baked from its base and layers, or its saved clip carried over as it is.
    /// The skeleton and the check run in one framework call, each race's clip in one of its own. A slot another mod now
    /// serves refuses the save; one the animation's mod serves only for an In place save of a clip opened with that slot.
    /// A <paramref name="preview"/> writes nothing to a mod: <paramref name="destination"/> is ignored, the animation's mod counts as
    /// its own as for In place, and neither the own mod's other options nor its kept race clips are looked at; a slot served from
    /// <paramref name="previewFolder"/> (the workspace's own running preview) is free.
    /// </summary>
    internal async Task<GearPropFiles> GearPropFilesAsync(AnimationTimelineSource source, TimelineDocument document, AnimationDestination destination,
        IReadOnlyDictionary<ushort, (byte[] Pap, int Binding)> racePaps, CancellationToken token, bool preview = false, string? previewFolder = null)
    {
        var props = document.Events.IsDefault ? [] : document.Events.Select(ev => ev.Source).OfType<TimelinePropSource>()
            .Where(prop => prop.Slot != null).DistinctBy(prop => prop.Slot).ToList();
        if (props.Count == 0)
            return GearPropFiles.None;
        native.EnsureAvailable();
        var collection = source.Capture.CollectionId;
        var opened = SlotsHeld(source.Document);
        var ownRoot = (preview || destination == AnimationDestination.InPlace) && AnimationResources.CanReplace(source.Resource) ? source.Resource.ModRoot : null;
        var files = ImmutableDictionary.CreateBuilder<string, byte[]>(StringComparer.Ordinal);
        var aliases = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        var imc = ImmutableArray.CreateBuilder<ImcManipulation>();
        foreach (var prop in props)
        {
            token.ThrowIfCancellationRequested();
            var slot = prop.Slot!;
            if (prop.ItemBones.IsEmpty) throw new InvalidDataException("This prop's model has no bones to bend. Pick it again.");
            var skeletonPath = GearPropSlots.SkeletonPath(slot.Set);
            // Free when the game's file plays, or the animation's own mod's for a clip opened with the slot (an earlier save of it).
            // The own mod mapping the slot for a clip opened without it, in any option, even one off: another clip of the mod holds it.
            var resolved = await animationMods.ResolveAnimationPathAsync(collection, skeletonPath);
            if (!preview && ownRoot != null && !opened.Contains(slot) && ModMetadata.ModMapsGamePath(ownRoot, skeletonPath))
                throw new InvalidOperationException("Another animation in this mod uses this prop's game slot.");
            if (GearPropSlots.Busy(resolved, skeletonPath, ownRoot, opened.Contains(slot), preview ? previewFolder : null))
                throw new InvalidOperationException(ownRoot == null && source.Resource.ModRoot is { } root &&
                    PathRules.IsPathWithin(resolved, root) ? "A prop that bends can only be saved again in place." : "Another mod uses this prop's game slot. Pick the prop again.");
            var slotSklb = await resources.ReadGameAsync(skeletonPath, token) ?? throw new InvalidDataException($"Game file not found: {skeletonPath}.");
            var slotPap = await resources.ReadGameAsync(GearPropSlots.PapPath(slot.Set), token)
                ?? throw new InvalidDataException($"Game file not found: {GearPropSlots.PapPath(slot.Set)}.");
            var (restSklb, restPath, superset) = await RestSkeletonAsync(collection, source, prop, resolved, skeletonPath, token);
            var races = new List<(ushort Race, string Clip, byte[] Sklb, byte[] Pap, int Binding, AtchEntry Attach)>();
            foreach (var (race, (pap, binding)) in racePaps.OrderBy(pair => pair.Key))
            {
                if (GearPropRows.For(race) is not { } row)
                    continue;
                var attach = AtchTableOf(race).Entry(slot.Code, 2)
                    ?? throw new InvalidDataException($"Attach table for c{race:D4} is missing {slot.Code} State_2.");
                races.Add((race, row.Clip, (await resources.ReadAsync(collection, HumanSkeletonPath(race), token)).Bytes, pap, binding, attach));
            }
            // Each Havok step is asked for from a pool thread, so it runs on a framework tick of its own even when this continues on
            // the framework thread (where RunOnFrameworkThread would run it inline, every race in one frame).
            // A prop with motion of its own (an entry) bakes on its skeleton as described; one without bakes as a copy, as before.
            var entry = PropMotions.Of(document, slot.Set);
            var (layout, sklb, skeleton) = await Task.Run(() => framework.RunOnFrameworkThread(() =>
            {
                var built = SupersetSkeleton(slotSklb, restSklb, restPath, superset, prop.ItemBones);
                return (built.Layout, built.Sklb, entry == null ? null : AnimationSkeleton.Inspect(built.Sklb));
            }), token);
            // As saved starts from the mod's clips as loaded with the timeline, never from what the collection serves now.
            var saved = entry?.Base == PropBase.AsSaved ? source.PropBases.GetValueOrDefault(slot.Set) : null;
            var savedClips = saved == null ? [] : new AnimationPap(saved.Pap).Entries.Skip(new AnimationPap(slotPap).Entries.Length).ToList();
            var savedNames = savedClips.Select(held => held.Name).ToList();
            var savedHavok = saved == null ? null : new AnimationPap(saved.Pap).Havok;
            var bones = layout.Select(bone => bone.Name).ToList();
            var anyActive = entry != null && PropMotions.AnyActive(entry);
            var clips = new List<(string Clip, byte[] Havok)>();
            var carried = new List<(string Clip, byte[] Havok, int Binding)>();
            foreach (var race in races)
            {
                token.ThrowIfCancellationRequested();
                Status = "Baking the prop for " + AnimationBones.RaceName($"c{race.Race:D4}");
                var plan = PropMotions.PlanRace(entry, saved, bones, race.Clip, savedNames, anyActive, sameLength: true);
                var savedBinding = savedClips.FirstOrDefault(held => held.Name == race.Clip)?.Binding ?? 0;
                // A saved clip is carried over only while it lasts as long as the body's: after a cut or a new length it is baked again.
                if (plan == PropRacePlan.Carry)
                    plan = PropMotions.PlanRace(entry, saved, bones, race.Clip, savedNames, anyActive, await Task.Run(() => framework.RunOnFrameworkThread(() =>
                        GearPropHavok.SameLength(savedHavok!, savedBinding, race.Pap, race.Binding)), token));
                if (plan == PropRacePlan.Carry)
                {
                    carried.Add((race.Clip, savedHavok!, savedBinding));
                    continue;
                }
                var fromSaved = plan == PropRacePlan.Bake && entry!.Base == PropBase.AsSaved;
                var bake = plan == PropRacePlan.Plain ? null
                    : new GearPropBake(plan == PropRacePlan.BakeAsFollows ? entry! with { Base = PropBase.Follows } : entry!, skeleton!, source.Clip.IsLoop,
                        fromSaved ? savedHavok : null, fromSaved ? savedBinding : 0);
                // One race a frame: a long clip for every race would stall the game in one.
                var clip = await Task.Run(() => framework.RunOnFrameworkThread(() => BakeChain(native, race.Sklb, race.Pap, race.Binding, layout, race.Attach, bake)), token);
                clips.Add((race.Clip, clip));
            }
            files[skeletonPath] = sklb;
            IReadOnlyList<(string Clip, byte[] Havok, int Binding)> kept = preview ? []
                : await KeptClipsAsync(collection, ownRoot, opened.Contains(slot), slot, slotPap, layout,
                    clips.Select(c => c.Clip).Concat(carried.Select(c => c.Clip)).ToHashSet(StringComparer.Ordinal), token);
            // A carried clip goes in with the kept ones, in a preview too.
            if (carried.Count > 0)
                kept = [.. carried, .. kept];
            // With no race to play a clip for, the game's weapon.pap stays.
            if (clips.Count + kept.Count > 0)
                files[GearPropSlots.PapPath(slot.Set)] = await Task.Run(() => framework.RunOnFrameworkThread(() =>
                {
                    var merged = GearPropHavok.Pap(slotPap, clips, new AnimationPap(slotPap).TimelineBytes(0), kept);
                    GearPropHavok.Check(merged, sklb, slotPap, slotSklb);
                    return merged;
                }), token);
            // The textures (several MB) are read off the framework thread.
            var copy = await Task.Run(() => PropCopies.Build(prop, path => data.GetFile(path)?.Data), token);
            foreach (var (path, bytes) in copy.Files)
                files[path] = bytes;
            foreach (var (alias, target) in copy.Aliases)
                aliases[alias] = target;
            imc.Add(GearPropSlots.ImcFor(slot));
        }
        return new GearPropFiles(files.ToImmutable(), aliases.ToImmutable(), imc.ToImmutable());
    }

    /// <summary>
    /// The skeleton file a bending prop's item bones rest as: the model's own race's; a source opened from disk names none, and keeps
    /// the rests of the mod's slot skeleton (<paramref name="resolved"/>, a superset already), or with the game's slot skeleton
    /// playing, those of the clip's race.
    /// </summary>
    private async Task<(byte[] Sklb, string Path, bool Superset)> RestSkeletonAsync(Guid collection, AnimationTimelineSource source,
        TimelinePropSource prop, string resolved, string skeletonPath, CancellationToken token)
    {
        if (ModelRace(prop.SourceModel) is { } modelRace)
            return ((await resources.ReadAsync(collection, HumanSkeletonPath(modelRace), token)).Bytes, HumanSkeletonPath(modelRace), false);
        if (!string.Equals(resolved.Replace('\\', '/'), skeletonPath, StringComparison.OrdinalIgnoreCase))
            return ((await resources.ReadAsync(collection, skeletonPath, token)).Bytes, skeletonPath, true);
        var own = HumanSkeletonPath(RaceOfPath(source.Resource.GamePath) ?? throw new InvalidDataException("This prop's model does not specify a race."));
        return ((await resources.ReadAsync(collection, own, token)).Bytes, own, false);
    }

    /// <summary>
    /// What a bending prop's view edits on, for the race of <paramref name="source"/>'s file: the prop's skeleton and layout as a
    /// save builds them (<see cref="GearPropFilesAsync"/>), where it hangs (the race's attach entry for the slot at State_2), and that
    /// race's saved clip decoded, when the mod's prop motion as loaded fits the skeleton and holds one. Reads only.
    /// </summary>
    /// <exception cref="InvalidDataException">The prop doesn't bend, or a file it needs can't be read as expected.</exception>
    internal async Task<PropViewData> PropViewAsync(AnimationTimelineSource source, TimelinePropSource prop, CancellationToken token)
    {
        var slot = prop.Slot ?? throw new InvalidDataException("This prop doesn't bend.");
        if (prop.ItemBones.IsEmpty) throw new InvalidDataException("This prop's model has no bones to bend. Pick it again.");
        native.EnsureAvailable();
        var collection = source.Capture.CollectionId;
        var skeletonPath = GearPropSlots.SkeletonPath(slot.Set);
        var resolved = await animationMods.ResolveAnimationPathAsync(collection, skeletonPath);
        var slotSklb = await resources.ReadGameAsync(skeletonPath, token) ?? throw new InvalidDataException($"Game file not found: {skeletonPath}.");
        var slotPap = await resources.ReadGameAsync(GearPropSlots.PapPath(slot.Set), token)
            ?? throw new InvalidDataException($"Game file not found: {GearPropSlots.PapPath(slot.Set)}.");
        var (restSklb, restPath, superset) = await RestSkeletonAsync(collection, source, prop, resolved, skeletonPath, token);
        var race = RaceOfPath(source.Resource.GamePath) ?? throw new InvalidDataException("This animation does not specify a race.");
        var attach = AtchTableOf(race).Entry(slot.Code, 2) ?? throw new InvalidDataException($"Attach table for c{race:D4} is missing {slot.Code} State_2.");
        var file = source.PropBases.GetValueOrDefault(slot.Set);
        var raceClip = GearPropRows.For(race)?.Clip;
        return await Task.Run(() => framework.RunOnFrameworkThread(() =>
        {
            var built = SupersetSkeleton(slotSklb, restSklb, restPath, superset, prop.ItemBones);
            var skeleton = AnimationSkeleton.Inspect(built.Sklb);
            MotionClip? saved = null;
            if (file != null && raceClip != null && file.Fits([.. built.Layout.Select(bone => bone.Name)]))
            {
                var pap = new AnimationPap(file.Pap);
                if (pap.Entries.Skip(new AnimationPap(slotPap).Entries.Length).FirstOrDefault(entry => entry.Name == raceClip) is { } held)
                    saved = GearPropHavok.SavedClip(skeleton, pap.Havok, held.Binding, source.Clip.IsLoop);
            }
            return new PropViewData(skeleton, built.Layout, GearPropHavok.Attach(attach, attach.Bone), saved, saved != null);
        }), token);
    }

    /// <summary>
    /// In place, for a clip opened with the slot: the clips of the mod's current slot weapon.pap for races this save doesn't bake
    /// (<paramref name="baked"/>), carried over so the race copies an earlier All races save left still play theirs
    /// (<see cref="GearPropRows.Kept"/>). None when the mod doesn't serve both slot files, or its slot skeleton's bones, in order,
    /// aren't the new layout's: the old clips would bind to bones that moved, so those races lose their clip.
    /// </summary>
    private async Task<IReadOnlyList<(string Clip, byte[] Havok, int Binding)>> KeptClipsAsync(Guid collection, string? ownRoot, bool opened,
        GearPropSlot slot, byte[] slotPap, ImmutableArray<GearPropBone> layout, IReadOnlySet<string> baked, CancellationToken token)
    {
        if (ownRoot == null || !opened)
            return [];
        var (papHeld, papBytes) = await resources.ReadAsync(collection, GearPropSlots.PapPath(slot.Set), token);
        var (sklbHeld, sklbBytes) = await resources.ReadAsync(collection, GearPropSlots.SkeletonPath(slot.Set), token);
        if (papHeld.ModRoot is not { } papRoot || !PathRules.SamePhysicalPath(papRoot, ownRoot) ||
            sklbHeld.ModRoot is not { } sklbRoot || !PathRules.SamePhysicalPath(sklbRoot, ownRoot))
            return [];
        var modBones = await Task.Run(() => framework.RunOnFrameworkThread(() => AnimationSkeleton.Inspect(sklbBytes).Bones.Select(bone => bone.Name).ToArray()), token);
        var current = new AnimationPap(papBytes);
        var kept = GearPropRows.Kept([.. current.Entries.Select(e => e.Name)], new AnimationPap(slotPap).Entries.Length, baked, modBones,
            [.. layout.Select(bone => bone.Name)]);
        return [.. kept.Select(i => (current.Entries[i].Name, current.Havok, (int)current.Entries[i].Binding))];
    }

    /// <summary>
    /// The layout and superset skeleton of a slot (framework thread). The item's bones hang as in <paramref name="restSklb"/>: a top-level
    /// bone rests at its model-space rest there, the others at their local rests; a <paramref name="superset"/> (the mod's slot skeleton)
    /// keeps the rests it holds, which are those already.
    /// </summary>
    private static (ImmutableArray<GearPropBone> Layout, byte[] Sklb) SupersetSkeleton(byte[] slotSklb, byte[] restSklb, string restPath,
        bool superset, ImmutableArray<string> itemBones)
    {
        var slotBones = AnimationSkeleton.Inspect(slotSklb).Bones;
        var rest = AnimationSkeleton.Inspect(restSklb).Bones;
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < rest.Length; i++)
            index.TryAdd(rest[i].Name, i);
        int Bone(string name) => index.TryGetValue(name, out var i) ? i : throw new InvalidDataException($"{restPath} is missing bone {name}.");
        var layout = GearPropBones.Layout([.. slotBones.Select(bone => (bone.Name, bone.Parent))], itemBones,
            bone => index.TryGetValue(bone, out var i) && rest[i].Parent >= 0 ? rest[rest[i].Parent].Name : null);
        return (layout, GearPropHavok.Skeleton(slotSklb, layout, bone => superset ? rest[Bone(bone)].Reference : ModelRest(rest, Bone(bone)),
            bone => rest[Bone(bone)].Reference));
    }

    /// <summary> A bone's rest in model space: its local rest under each parent's. </summary>
    private static BoneTransform ModelRest(ImmutableArray<SkeletonBone> bones, int bone)
    {
        var value = bones[bone].Reference;
        for (int parent = bones[bone].Parent, steps = 0; parent >= 0 && steps < bones.Length; parent = bones[parent].Parent, steps++)
        {
            var p = bones[parent].Reference;
            value = new BoneTransform(p.Position + Vector3.Transform(value.Position * p.Scale, p.Rotation),
                Quaternion.Normalize(p.Rotation * value.Rotation), p.Scale * value.Scale);
        }
        return value;
    }

    /// <summary>
    /// One race's chain clip (framework thread): <paramref name="bodyPap"/>'s binding sampled on the race's skeleton, with the prop's
    /// own motion when <paramref name="bake"/> gives it.
    /// </summary>
    private static unsafe byte[] BakeChain(AnimationNative native, byte[] raceSklb, byte[] bodyPap, int binding, ImmutableArray<GearPropBone> layout,
        AtchEntry attach, GearPropBake? bake = null)
    {
        using var doc = new AnimationNative.Document(AnimationPap.SkeletonHavok(raceSklb));
        if (doc.Container->Skeletons.Length == 0) throw new InvalidDataException("The race's skeleton file contains no skeleton.");
        return GearPropHavok.ChainClip(native, doc.Container->Skeletons[0].ptr, bodyPap, binding, layout, attach, attach.Bone, bake);
    }

    /// <summary> The game prop slot a summon is on, by its Model and Body; null for any other event. </summary>
    private static GearPropSlot? SummonSlot(TimelineEvent ev) =>
        ev.Magic == "C198" && ev.Values is { } values && values.GetValueOrDefault("Model") is var model and >= 0 and <= ushort.MaxValue &&
        values.GetValueOrDefault("Body") is var body and >= 0 and <= ushort.MaxValue
            ? GearPropSlots.Of((ushort)model, (ushort)body) : null;

    /// <summary>
    /// <paramref name="document"/>, read from <paramref name="resource"/>'s file, with a source on each summon on a game prop slot that has
    /// none, when the collection serves the slot's skeleton from that file's own mod (an earlier save wrote it): the mod's slot model and
    /// its files, and the bones its slot skeleton adds (<see cref="PropModelSources.SlotSource"/>). The document as read when they can't be read.
    /// </summary>
    private async Task<TimelineDocument> WithSlotSourcesAsync(Guid collection, TimelineDocument document, AnimationResource resource, CancellationToken token)
    {
        if (resource.ModRoot is not { } root || resource.ModDirectory is not { } directory || document.Events.IsDefault ||
            !document.Events.Any(ev => ev.Source == null && SummonSlot(ev) != null))
            return document;
        try
        {
            var settings = await animationMods.ModSettingsAsync(collection, directory);
            var effective = await Task.Run(() => PropModelSources.ModFiles(root, settings), token);
            var events = document.Events.ToBuilder();
            var rebuilt = new Dictionary<GearPropSlot, TimelinePropSource?>();
            for (var i = 0; i < events.Count; i++)
            {
                if (events[i].Source != null || SummonSlot(events[i]) is not { } slot)
                    continue;
                if (!rebuilt.TryGetValue(slot, out var found))
                    rebuilt[slot] = found = await SlotSourceAsync(collection, root, directory, resource.ModName ?? directory, slot, effective, token);
                if (found != null)
                    events[i] = events[i] with { Source = found };
            }
            return document with { Events = events.ToImmutable() };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.Warning(e, "Could not read the mod's game prop slot files.");
            return document;
        }
    }

    private async Task<TimelinePropSource?> SlotSourceAsync(Guid collection, string root, string directory, string name, GearPropSlot slot,
        IReadOnlyDictionary<string, string> effective, CancellationToken token)
    {
        var path = GearPropSlots.SkeletonPath(slot.Set);
        var (held, modSklb) = await resources.ReadAsync(collection, path, token);
        if (held.ModRoot is not { } heldRoot || !PathRules.SamePhysicalPath(heldRoot, root) || await resources.ReadGameAsync(path, token) is not { } gameSklb)
            return null;
        var (modBones, gameBones) = await framework.RunOnFrameworkThread(() =>
            (AnimationSkeleton.Inspect(modSklb).Bones.Select(bone => bone.Name).ToArray(), AnimationSkeleton.Inspect(gameSklb).Bones.Select(bone => bone.Name).ToArray()));
        return PropModelSources.SlotSource(directory, name, slot, effective, modBones, gameBones);
    }

    /// <summary>
    /// <paramref name="document"/>, read from <paramref name="resource"/>'s file, with each bending prop's motion as the file's mod
    /// holds it: for a summon with a slot source, when the collection serves both slot files from that mod and its weapon.pap holds a
    /// race's clip after the slot's own, the file is kept as the prop's As saved base. The prop starts on As saved only when one of
    /// those clips was saved with motion of its own; a plain copy's document stays as read and keeps following the character.
    /// No bases, and the document as read, when the files can't be read: the timeline must still open.
    /// </summary>
    private async Task<(TimelineDocument Document, ImmutableDictionary<ushort, PropBaseFile> Bases)> WithPropBasesAsync(Guid collection,
        TimelineDocument document, AnimationResource resource, CancellationToken token)
    {
        var none = ImmutableDictionary<ushort, PropBaseFile>.Empty;
        if (resource.ModRoot is not { } root || document.Events.IsDefault)
            return (document, none);
        var slots = document.Events.Select(ev => ev.Source?.Slot).OfType<GearPropSlot>().Distinct().ToList();
        if (slots.Count == 0)
            return (document, none);
        try
        {
            var bases = none.ToBuilder();
            foreach (var slot in slots)
            {
                var (papHeld, pap) = await resources.ReadAsync(collection, GearPropSlots.PapPath(slot.Set), token);
                var (sklbHeld, sklb) = await resources.ReadAsync(collection, GearPropSlots.SkeletonPath(slot.Set), token);
                if (papHeld.ModRoot is not { } papRoot || !PathRules.SamePhysicalPath(papRoot, root) ||
                    sklbHeld.ModRoot is not { } sklbRoot || !PathRules.SamePhysicalPath(sklbRoot, root) ||
                    await resources.ReadGameAsync(GearPropSlots.PapPath(slot.Set), token) is not { } slotPap)
                    continue;
                var rows = new AnimationPap(pap).Entries.Skip(new AnimationPap(slotPap).Entries.Length).Where(entry => GearPropRows.IsClip(entry.Name))
                    .Select(entry => (int)entry.Binding).ToList();
                if (rows.Count == 0)
                    continue;
                var (bones, animated) = await Task.Run(() => framework.RunOnFrameworkThread(() =>
                    (AnimationSkeleton.Inspect(sklb).Bones.Select(bone => bone.Name).ToImmutableArray(),
                     GearPropHavok.Animated(new AnimationPap(pap).Havok, rows).Contains(true))), token);
                bases[slot.Set] = new PropBaseFile(pap, AnimationPap.Hash(pap), bones, animated);
            }
            // Only once every slot was read: a failure part way leaves the document as it was.
            var read = bases.ToImmutable();
            foreach (var (set, file) in read)
                if (file.Animated)
                    document = PropMotions.SetBase(document, set, PropBase.AsSaved);
            return (document, read);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Warning(e, "Could not read the mod's prop motion.");
            return (document, none);
        }
    }

    [GeneratedRegex(@"^chara/human/c(\d{4})/", RegexOptions.IgnoreCase)]
    private static partial Regex HumanPath();

    [GeneratedRegex(@"/c(\d{4})[ae]\d{4}_[^/]*\.mdl$", RegexOptions.IgnoreCase)]
    private static partial Regex GearModelName();
}
