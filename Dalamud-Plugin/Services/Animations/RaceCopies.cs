using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Studio.Models;

namespace InstantEdit.Services.Animations;

/// <summary>What an All races save does with one file the races load.</summary>
internal enum RaceFileAction
{
    /// <summary>The file being edited.</summary>
    Edited,
    /// <summary>Gets a copy of the edit, built for its race.</summary>
    Rebuild,
    /// <summary>A file the edited option maps where something else plays: left as it is.</summary>
    Kept,
    /// <summary>Its race has no skeleton to build on.</summary>
    Skipped,
}

/// <summary>
/// Where the collection gives a path from (null: nowhere); whether the edited file's own option maps the path (<paramref name="OptionMaps"/>),
/// and whether the collection gives it from a file that option maps it to (<paramref name="OptionGives"/>). The mod's other options don't count.
/// </summary>
/// <summary>
/// The edited file's own result rebuilt for a copy's race (<paramref name="Clip"/>, local transforms on the copy's standard), and the
/// <paramref name="Bones"/> a copy takes from it (<see cref="RaceCopies.KeptBones"/>).
/// </summary>
internal sealed record KeptMotion(MotionClip Clip, ImmutableArray<string> Bones);

internal readonly record struct RaceFileSource(AnimationResource? Collection, bool OptionMaps = false, bool OptionGives = false);

/// <summary>
/// One file of an All races save: its path, the race its path names, the races that load it and what the save does.
/// <paramref name="Target"/> is the standard it is built on, null when it stays on its own skeleton;
/// <paramref name="BonesLeftOut"/> counts the moved bones that standard lacks; <paramref name="InEditedMod"/> says the collection gives the path from the edited mod;
/// <paramref name="OldCopy"/> says it gives a copy an earlier All races save made.
/// </summary>
internal sealed record RaceFile(string GamePath, ushort Race, ImmutableArray<ushort> PlayedBy, RaceFileAction Action,
    StandardSkeleton? Target = null, int BonesLeftOut = 0, bool InEditedMod = false, bool OldCopy = false);

/// <summary>The files of an All races save, the edited one first.</summary>
internal sealed record RaceCopyPlan(ImmutableArray<RaceFile> Files);

/// <summary>
/// Saving an edit for every race: one copy per distinct file the races load, each built for the race in its path,
/// as the game's own files are. No Dalamud dependencies.
/// </summary>
internal static class RaceCopies
{
    /// <summary>Where the copies live in a mod. A later save tells a copy from the mod's own file by it.</summary>
    public const string Folder = AnimationCommitService.AddedFolder + "races/";

    /// <summary>The races a save makes copies for: every playable one but Lalafell, whose files stay as the game gives them.</summary>
    public static readonly IReadOnlyList<ushort> Races = [.. RaceInfo.PlayableCodes.Where(race => race is not (1101 or 1201))];

    /// <summary>
    /// Why this clip can't be saved for every race, or null when it can: the plain reason for the greyed switch.
    /// Only <c>bt_common</c> files: in weapon folders a race's request can move to another folder, so a copy could change another animation.
    /// A face session's All races is its own (every face folder, see <see cref="Timeline.ExpressionUse.Folders"/>): it never asks here.
    /// </summary>
    public static string? Unavailable(string gamePath, bool holdsOthers, bool newMotion, PapLoadTable? table, IEnumerable<ushort> races)
    {
        if (!InCommonFolder(gamePath)) return "Only available for unarmed emotes and idles.";
        if (holdsOthers) return "This file contains other animations.";
        if (newMotion) return "Motion from Blender can't be rebuilt for other races yet.";
        if (table == null) return "The game's load table couldn't be read.";
        return table.Files(gamePath, races).Length <= 1 ? "Every race already uses this file." : null;
    }

    /// <summary>The save row's count beside the switch.</summary>
    public static string CountLabel(RaceCopyPlan plan) => plan.Files.Length == 1 ? "1 file" : $"{plan.Files.Length} files";

    /// <summary>The switch's tooltip: what it does, then one line per file, named by its path's race.</summary>
    public static IEnumerable<string> TooltipLines(RaceCopyPlan? plan)
    {
        yield return "Saves a copy for each file the races use.";
        foreach (var file in plan?.Files ?? [])
            yield return $"{RaceInfo.NameOf(file.Race)}: {FileLine(file)}";
    }

    /// <summary><paramref name="plan"/> without the copies for the <paramref name="skipped"/> races, whose files stay as the game gives them.</summary>
    public static RaceCopyPlan Without(RaceCopyPlan plan, IReadOnlySet<ushort>? skipped) =>
        skipped is not { Count: > 0 } ? plan : new([.. plan.Files.Where(file => file.Action != RaceFileAction.Rebuild || !skipped.Contains(file.Race))]);

    /// <summary>Whether a save of <paramref name="plan"/> adds a copy the collection doesn't give from an earlier All races save yet.</summary>
    public static bool AddsCopies(RaceCopyPlan plan) => plan.Files.Any(file => file.Action == RaceFileAction.Rebuild && !file.OldCopy);

    /// <summary>Whether leaving <paramref name="file"/>'s race out keeps the copy an earlier save made for it, with that save's edit.</summary>
    public static bool KeepsOldCopy(RaceFile file) => file.Action == RaceFileAction.Rebuild && file.OldCopy;

    /// <summary>What a save does with <paramref name="file"/> once its race is left out, for a tooltip.</summary>
    public static string SkippedLine(RaceFile file) =>
        KeepsOldCopy(file) ? "Excluded. The copy from an earlier save stays unchanged." : "Excluded. Continues using its current file.";

    /// <summary>The other races that play <paramref name="file"/>, by name.</summary>
    public static string[] AlsoPlayedBy(RaceFile file) => [.. file.PlayedBy.Where(race => race != file.Race).Select(RaceInfo.NameOf)];

    /// <summary>A race picker row: its path's race, and how many other races play the same file.</summary>
    public static string PickLabel(RaceFile file) =>
        AlsoPlayedBy(file).Length is var count and > 0 ? $"{RaceInfo.NameOf(file.Race)} +{count}" : RaceInfo.NameOf(file.Race);

    /// <summary>A race picker row's tooltip: every other race that plays the file, one per line, then what the save does with it.</summary>
    public static string PickTooltip(RaceFile file, bool on)
    {
        var also = AlsoPlayedBy(file);
        var what = on ? FileLine(file, others: false) : SkippedLine(file);
        return also.Length == 0 ? what : string.Join("\n", ["Also used by:", .. also, "", what]);
    }

    /// <summary>What a save does with <paramref name="file"/>, for a tooltip; <paramref name="others"/> adds who else plays it.</summary>
    public static string FileLine(RaceFile file, bool others = true)
    {
        var also = others ? AlsoPlayedBy(file) : [];
        var othersText = also.Length == 0 ? "" : also.Length <= 3 ? $" Also used by {string.Join(", ", also)}." : $" Also used by {string.Join(", ", also[..3])} and {also.Length - 3} more.";
        var left = file.BonesLeftOut switch { 0 => "", 1 => " 1 bone left out.", var count => $" {count} bones left out." };
        return file.Action switch
        {
            RaceFileAction.Edited => "Your edit." + othersText + left,
            RaceFileAction.Rebuild => "Rebuilt." + othersText + left,
            RaceFileAction.Kept => "Not used by this option; kept unchanged.",
            _ => "Skeleton not found; skipped.",
        };
    }

    /// <summary>Whether <paramref name="gamePath"/> is a human PAP in a set's <c>bt_common</c> folder.</summary>
    public static bool InCommonFolder(string gamePath) =>
        gamePath.Split('/') is ["chara", "human", ['c', ..], "animation", ['a', ..], "bt_common", _, ..] &&
        gamePath.EndsWith(".pap", StringComparison.Ordinal);

    /// <summary>
    /// What a save does with each of <paramref name="files"/> (<see cref="PapLoadTable.Files"/>). <paramref name="fileModel"/> is the race the
    /// edited file's header names, such as "c0101"; a file of that race stays on its own skeleton unless <paramref name="repair"/> moves it.
    /// <paramref name="kept"/> are the bones the edit moves. A path nothing provides and the edited file's option doesn't map is left out: no race plays it.
    /// </summary>
    public static RaceCopyPlan Plan(IEnumerable<(string Path, ImmutableArray<ushort> PlayedBy)> files, AnimationResource edited, string? fileModel,
        Func<string, RaceFileSource> source, Func<ushort, ImmutableArray<StandardSkeleton>> standards, IReadOnlyCollection<string> kept, SkeletonStandard? repair)
    {
        var all = files.ToArray();
        var editedFile = all.FirstOrDefault(file => file.Path == edited.GamePath);
        var rows = new List<RaceFile> { Row(edited.GamePath, editedFile.PlayedBy.IsDefault ? [] : editedFile.PlayedBy, RaceFileAction.Edited, edited.ModDirectory != null) };
        foreach (var (path, playedBy) in all)
        {
            if (path == edited.GamePath)
                continue;
            var given = source(path);
            if (Classify(given) is { } action)
            {
                var inMod = given.OptionGives;
                rows.Add(Row(path, playedBy, action, inMod) with { OldCopy = inMod && IsCopy(given.Collection!.RelativePath) });
            }
        }
        return new([.. rows]);

        RaceFile Row(string path, ImmutableArray<ushort> playedBy, RaceFileAction action, bool inMod)
        {
            var race = RaceOf(path);
            if (action == RaceFileAction.Kept || repair == null && Model(race) == fileModel)
                return new(path, race, playedBy, action, InEditedMod: inMod);
            var (target, leftOut) = PickStandard(standards(race), kept, repair);
            return target == null && action == RaceFileAction.Rebuild
                ? new(path, race, playedBy, RaceFileAction.Skipped, InEditedMod: inMod)
                : new(path, race, playedBy, action, target, leftOut, inMod);
        }
    }

    private static string Model(ushort race) => $"c{race:D4}";

    /// <summary>The paths the save writes a copy of the edit to.</summary>
    public static ImmutableArray<string> CopyPaths(RaceCopyPlan plan) =>
        [.. plan.Files.Where(file => file.Action == RaceFileAction.Rebuild).Select(file => file.GamePath)];

    /// <summary>
    /// The paths besides the edited one a save must read and recheck: in place the copies that take over a path the mod maps,
    /// which go through its rename and undo; in a new mod the mod's own files that come along unchanged.
    /// </summary>
    public static ImmutableArray<string> ManifestPaths(RaceCopyPlan plan, AnimationDestination destination) =>
        [.. plan.Files.Where(file => file.InEditedMod && (AnimationBakeRules.IsCopy(destination)
            ? file.Action == RaceFileAction.Kept : file.Action == RaceFileAction.Rebuild)).Select(file => file.GamePath)];

    /// <summary>
    /// <paramref name="request"/> as it bakes <paramref name="file"/>: for its race on its standard, with the layers that standard can hold.
    /// A file on its own skeleton is baked as the request says, with nothing to rebuild. A copy always names its race, also the header's own:
    /// without one the header would take the race of the skeleton the clip plays on, the character's (see <see cref="AnimationBakeRules.RepairedModel"/>).
    /// <paramref name="editedOn"/> is the skeleton the layers were made on and <paramref name="blendHint"/> the clip's (see <see cref="LayersFor"/>).
    /// </summary>
    public static AnimationBakeRequest CopyRequest(AnimationBakeRequest request, RaceFile file, SkeletonDescription? editedOn = null, sbyte blendHint = 0)
    {
        if (file.Target is not { } target)
            return request with { RepairTarget = null, RepairModel = null, RepairSkeleton = null };
        return request with
        {
            RepairTarget = target.Standard, RepairModel = Model(file.Race), RepairSkeleton = target.Skeleton,
            Timeline = request.Timeline! with { Motion = LayersFor(request.Timeline.Motion, target.Skeleton, editedOn, blendHint) },
        };
    }

    /// <summary>Whether the edited file at <paramref name="gamePath"/> names another human race in its header than its path: an All races save builds it for its path's.</summary>
    public static bool HeaderDiffers(string gamePath, string? fileModel) => fileModel != null && Model(RaceOf(gamePath)) != fileModel;

    /// <summary>
    /// Whether an All races save builds the edited file as a copy for its path's race, instead of as the Skeleton choice says: its header names
    /// another race, or a repair would go onto the standard of the race of <paramref name="skeletonModel"/>, the character's, rather than its path's.
    /// </summary>
    public static bool EditedRebuilds(RaceFile edited, SkeletonStandard? repair, string? fileModel, string? skeletonModel) =>
        edited.Target != null && (repair != null ? skeletonModel != Model(edited.Race) : HeaderDiffers(edited.GamePath, fileModel));

    /// <summary>
    /// The bones a copy has to hold: the clip's own (<paramref name="kept"/>) and those the turned-on <paramref name="layers"/> name, so a standard is
    /// picked that holds an edit on a bone the clip doesn't move, less the bones left out (<paramref name="excluded"/>).
    /// </summary>
    public static ImmutableArray<string> MovedBones(IEnumerable<string> kept, IEnumerable<MotionLayer> layers, IEnumerable<string> excluded)
    {
        var bones = new HashSet<string>(kept, StringComparer.Ordinal);
        foreach (var layer in layers.Where(layer => layer.Enabled))
        {
            bones.UnionWith(layer.Bones);
            bones.UnionWith(layer.Keys.SelectMany(key => key.Bones.Keys));
            bones.UnionWith(layer.Pins.Select(pin => pin.Bone));
            if (layer.Link is { } link)
                bones.Add(link.Bone);
            // A penetration moves the shaft and its held feet, or the opening's sides.
            if (layer.Penetration is { Role: PenetrationRole.Giving } giving)
            {
                bones.UnionWith(MotionPenetrations.ShaftBones);
                bones.UnionWith(giving.Holds);
            }
            else if (layer.Penetration is { } receiving)
            {
                var (left, right) = MotionPenetrations.Sides(receiving.Target);
                bones.Add(left);
                bones.Add(right);
            }
            // An impact jiggles its areas' bones.
            if (layer.Impact is { } impact)
                foreach (var area in MotionImpacts.AreaList.Where(area => (impact.Areas & MotionImpacts.Flag(area)) != 0))
                    bones.UnionWith(BodyJiggleBones.Bones(area));
            // A jiggle bounces its ticked parts' bones, which it doesn't list.
            if (layer.Jiggle is { } jiggle)
                foreach (var part in jiggle.Parts)
                    if (part is { On: true, Strength: > 0 })
                        bones.UnionWith(BodyJiggleBones.Bones(part.Area));
        }
        bones.ExceptWith(excluded);
        return [.. bones.Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The bones a copy on <paramref name="skeleton"/> takes from the edited file's own result, rebuilt for its race the way the game converts
    /// a clip, instead of solving their layers again: every bone a penetration layer writes (<see cref="MotionPenetrations.Moved"/>), the
    /// shaft and with Follow the hips and the legs holding the feet, or the opening and its sides. The partner track a copy's layers run
    /// against was placed for the edited body, so solved again on another race's body the shaft curls toward a spot its hips no longer face
    /// (measured 2026-12-03), and Follow moves the hips by a reach measured on the wrong body (user ruling 2026-12-03: keep them too).
    /// The bones an impact layer jiggles too (<see cref="MotionImpacts.Moved"/>): its hits were found on the edited body's skin and its
    /// partner's, and its sounds placed on them, so solved again on another body they could land elsewhere. A layer the skeleton can't
    /// hold adds none.
    /// </summary>
    public static ImmutableArray<string> KeptBones(IEnumerable<MotionLayer> layers, SkeletonDescription skeleton)
    {
        var bones = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var layer in layers.Where(layer => layer.Enabled))
        {
            if (MotionImpacts.MayChange(layer))
                bones.UnionWith(MotionImpacts.Moved(skeleton, layer).Select(bone => skeleton.Bones[bone].Name));
            else if (MotionPenetrations.MayChange(layer))
            {
                try { bones.UnionWith(MotionPenetrations.Moved(skeleton, layer).Select(bone => skeleton.Bones[bone].Name)); }
                catch (InvalidDataException) { }
            }
        }
        return [.. bones];
    }

    /// <summary>
    /// What a save's message adds for the races (model codes, <paramref name="models"/>) whose copy couldn't keep the edited
    /// penetration, or the impact jiggle, and solved it again; empty for none. It names what <paramref name="layers"/> (the edit's)
    /// had to keep; the penetration without them.
    /// </summary>
    public static string UnkeptNote(IEnumerable<string> models, IEnumerable<MotionLayer>? layers = null)
    {
        if (models.Distinct(StringComparer.Ordinal).Select(AnimationBones.RaceName).ToArray() is not { Length: > 0 } races)
            return "";
        var on = layers?.Where(layer => layer.Enabled).ToArray();
        var penetration = on == null || on.Any(MotionPenetrations.MayChange);
        var impact = on?.Any(MotionImpacts.MayChange) == true;
        var what = penetration && impact ? "the penetration and impact jiggle" : impact ? "the impact jiggle" : "the penetration";
        return $" Couldn't keep {what} for {string.Join(", ", races)}.";
    }

    /// <summary>
    /// Sets each of <paramref name="kept"/>'s bones on every sample of <paramref name="clip"/> to its motion in the kept clip at that
    /// sample's frame, the two samples around it blended. A bone either skeleton lacks stays as it is.
    /// </summary>
    public static void Keep(MotionClip clip, KeptMotion kept)
    {
        var to = MotionEvaluator.Index(clip.Skeleton);
        var from = MotionEvaluator.Index(kept.Clip.Skeleton);
        var source = kept.Clip;
        foreach (var name in kept.Bones)
        {
            if (!to.TryGetValue(name, out var b) || !from.TryGetValue(name, out var k))
                continue;
            for (var f = 0; f < clip.Samples; f++)
            {
                var frame = clip.Frame(f);
                var at = source.Duration <= 0 || !float.IsFinite(frame) ? 0 : Math.Clamp(frame / TimelineDocument.Fps / source.Duration, 0, 1) * (source.Samples - 1);
                var low = Math.Min((int)at, source.Samples - 1);
                var high = Math.Min(low + 1, source.Samples - 1);
                var t = at - low;
                clip.Set(f, b, high == low || t <= 0 ? source.Get(low, k) : MotionEvaluator.Lerp(source.Get(low, k), source.Get(high, k), t));
            }
        }
    }

    /// <summary>
    /// What a save does with a path other than the edited one; null leaves it out. A file the edited option gives, its own or a copy,
    /// is rebuilt over: every race of a role plays the same edit, fitted to its body. Per option: a file another option of the mod
    /// gives (another role's) is treated like another mod's, so the edited option gets a copy beside it. A path the option maps
    /// that something else gives stays: no race plays the option's file there.
    /// </summary>
    internal static RaceFileAction? Classify(RaceFileSource source)
    {
        if (source.Collection == null)
            return source.OptionMaps ? RaceFileAction.Kept : null;
        if (source.OptionGives)
            return RaceFileAction.Rebuild;
        return source.OptionMaps ? RaceFileAction.Kept : RaceFileAction.Rebuild;
    }

    /// <summary>Whether a mod-relative file is a copy an earlier All races save made.</summary>
    public static bool IsCopy(string? relativePath) =>
        relativePath?.Replace('\\', '/').StartsWith(Folder, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// The standard a race's copy is built on: <paramref name="repair"/> or the largest it has below that; without a repair the
    /// smallest holding every bone in <paramref name="kept"/>, else its largest. With how many of those bones it lacks. Null without any standard.
    /// </summary>
    public static (StandardSkeleton? Target, int BonesLeftOut) PickStandard(ImmutableArray<StandardSkeleton> standards, IReadOnlyCollection<string> kept, SkeletonStandard? repair)
    {
        var ordered = standards.OrderBy(standard => standard.Standard).ToArray();
        if (ordered.Length == 0)
            return (null, 0);
        var target = repair is { } wanted
            ? ordered.LastOrDefault(standard => standard.Standard <= wanted) ?? ordered[0]
            : ordered.FirstOrDefault(standard => Lacking(standard, kept) == 0) ?? ordered[^1];
        return (target, Lacking(target, kept));
    }

    private static int Lacking(StandardSkeleton standard, IReadOnlyCollection<string> bones)
    {
        var have = standard.Skeleton.Bones.Select(bone => bone.Name).ToHashSet(StringComparer.Ordinal);
        return bones.Count(bone => !have.Contains(bone));
    }

    /// <summary>
    /// <paramref name="layers"/> as a copy on <paramref name="skeleton"/> applies them: without the bones it lacks, and without a layer
    /// left with none of the bones it named (an empty list would mean every bone) or one the skeleton still can't hold. The positions
    /// a pose layer's keys and a loop fix's poses put bones at are the body's they were made on, <paramref name="editedOn"/>'s: they
    /// become this one's as the clip's own do (<see cref="AnimationRetarget.ConvertPosition"/>). Null leaves them. An additive clip
    /// (<paramref name="blendHint"/> not 0) is laid on the copy's rest instead (<see cref="AnimationRetarget.Transfer"/>), so the poses and
    /// copied motions played in its place are too, turns included: kept, one made at the clip's own pose would turn a bone by what the rests differ.
    /// A bone this body hangs from another one is laid on its rest in every clip (<see cref="AnimationRetarget.Rehang"/>), as the clip's own is.
    /// </summary>
    public static ImmutableArray<MotionLayer> LayersFor(IEnumerable<MotionLayer> layers, SkeletonDescription skeleton, SkeletonDescription? editedOn = null,
        sbyte blendHint = 0)
    {
        var additive = blendHint != 0;
        var have = skeleton.Bones.Select(bone => bone.Name).ToHashSet(StringComparer.Ordinal);
        var rests = Rests(editedOn, skeleton, additive);
        var result = ImmutableArray.CreateBuilder<MotionLayer>();
        foreach (var layer in layers)
        {
            var bones = layer.Bones.Where(have.Contains).ToImmutableArray();
            var pins = layer.Pins.Where(pin => have.Contains(pin.Bone) && (MotionPins.OwnRelativeTo(pin) is not { } riding || have.Contains(riding)) &&
                (pin.Top == null || have.Contains(pin.Top))).ToImmutableArray();
            var keys = layer.Keys.Where(key => key.Bones.IsEmpty || key.Bones.Keys.Any(have.Contains)).Select(key => key with
            {
                Bones = (layer.Kind == MotionLayerKind.Pose ? Placed(key.Bones, key.Moved, rests, additive) : key.Bones).RemoveRange(key.Bones.Keys.Where(name => !have.Contains(name))),
                Moved = key.Moved.Where(have.Contains).ToImmutableArray(),
            }).ToImmutableArray();
            if (bones.IsEmpty && !layer.Bones.IsEmpty || pins.IsEmpty && !layer.Pins.IsEmpty || keys.IsEmpty && !layer.Keys.IsEmpty)
                continue;
            var kept = layer with { Bones = bones, Pins = pins, Keys = keys };
            if (kept.Fix is { LoopFirst: { } first, LoopSecond: { } second } fix)
                kept = kept with { Fix = fix with { LoopFirst = Placed(first, first.Keys, rests, additive), LoopSecond = Placed(second, second.Keys, rests, additive) } };
            if (kept.Copy is { } copy)
                kept = kept with { Copy = Laid(copy, rests, additive) };
            try { MotionEvaluator.CheckBones([kept], skeleton); }
            catch (InvalidDataException) { continue; }
            result.Add(kept);
        }
        return result.ToImmutable();
    }

    /// <summary>
    /// The rests, on each body, of the bones both have and rest at another place or, <paramref name="additive"/>, otherwise differently, with how
    /// far an additive clip's moves are stretched (<see cref="AnimationRetarget.PlacementScale"/>) and, for a bone the two hang from
    /// different ones, how its move goes over; none without <paramref name="from"/>.
    /// </summary>
    private static Dictionary<string, Rest> Rests(SkeletonDescription? from, SkeletonDescription to, bool additive)
    {
        var rests = new Dictionary<string, Rest>(StringComparer.Ordinal);
        if (from == null)
            return rests;
        var (index, onto) = (MotionEvaluator.Index(from), MotionEvaluator.Index(to));
        for (var b = 0; b < to.Bones.Length; b++)
        {
            var bone = to.Bones[b];
            if (!index.TryGetValue(bone.Name, out var at))
                continue;
            var own = from.Bones[at];
            AnimationRetarget.Rehang? hung = Above(from, at, onto) == Above(to, b, index) ? null
                : AnimationRetarget.Rehang.Between(from, at, own.Parent, to, b, bone.Parent);
            if (hung != null || (additive ? own.Reference != bone.Reference : own.Reference.Position != bone.Reference.Position))
                rests[bone.Name] = new(own.Reference, bone.Reference,
                    AnimationRetarget.PlacementScale(own.Parent < 0 || from.Bones[own.Parent].Parent < 0, own.Reference, bone.Reference), hung);
        }
        return rests;

        // The nearest bone above that the other body has too.
        static string? Above(SkeletonDescription skeleton, int bone, IReadOnlyDictionary<string, int> other)
        {
            var parent = skeleton.Bones[bone].Parent;
            while (parent >= 0 && !other.ContainsKey(skeleton.Bones[parent].Name))
                parent = skeleton.Bones[parent].Parent;
            return parent < 0 ? null : skeleton.Bones[parent].Name;
        }
    }

    private readonly record struct Rest(BoneTransform From, BoneTransform To, float Scale, AnimationRetarget.Rehang? Hung)
    {
        /// <summary><paramref name="value"/>'s move off this body's rest, laid on the other's.</summary>
        public BoneTransform Lay(BoneTransform value) => Hung is { } hung ? hung.Lay(value, From, To) : AnimationRetarget.Transfer(value, From, To, Scale);
    }

    /// <summary>
    /// <paramref name="pose"/> with the positions of <paramref name="moved"/> on the other body of <paramref name="rests"/>; turns and scales stay,
    /// but <paramref name="additive"/> those of every bone, and always those of a bone hung from another one, are laid on that body's rest too.
    /// </summary>
    private static ImmutableDictionary<string, BoneTransform> Placed(ImmutableDictionary<string, BoneTransform> pose, IEnumerable<string> moved,
        Dictionary<string, Rest> rests, bool additive)
    {
        var places = moved.ToHashSet(StringComparer.Ordinal);
        return pose.SetItems(pose.Where(pair => rests.TryGetValue(pair.Key, out var rest) && (additive || rest.Hung != null || places.Contains(pair.Key))).Select(pair =>
        {
            var (value, rest) = (pair.Value, rests[pair.Key]);
            var laid = additive || rest.Hung != null ? rest.Lay(value)
                : value with { Position = AnimationRetarget.ConvertPosition(value.Position, rest.From.Position, rest.To.Position) };
            return KeyValuePair.Create(pair.Key, places.Contains(pair.Key) ? laid : laid with { Position = value.Position });
        }));
    }

    /// <summary>
    /// A copied motion laid on the other body's rest (<see cref="LayersFor"/>): every bone's for an <paramref name="additive"/> clip, else only
    /// those hung from another bone; its scales stay.
    /// </summary>
    private static MotionCopy Laid(MotionCopy copy, Dictionary<string, Rest> rests, bool additive)
    {
        return copy with
        {
            Rotations = Each(copy.Rotations, 4, (v, rest) =>
            {
                var turn = rest.Lay(rest.From with { Rotation = new Quaternion(v[0], v[1], v[2], v[3]) }).Rotation;
                return [turn.X, turn.Y, turn.Z, turn.W];
            }),
            Positions = Each(copy.Positions, 3, (v, rest) =>
            {
                var place = rest.Lay(rest.From with { Position = new Vector3(v[0], v[1], v[2]) }).Position;
                return [place.X, place.Y, place.Z];
            }),
        };

        ImmutableDictionary<string, ImmutableArray<float>> Each(ImmutableDictionary<string, ImmutableArray<float>> tracks, int stride,
            Func<float[], Rest, float[]> lay) =>
            tracks.SetItems(tracks.Where(pair => rests.TryGetValue(pair.Key, out var rest) && (additive || rest.Hung != null)).Select(pair => KeyValuePair.Create(pair.Key,
                pair.Value.Chunk(stride).SelectMany(v => lay(v, rests[pair.Key])).ToImmutableArray())));
    }

    /// <summary>The race a human path names.</summary>
    public static ushort RaceOf(string path) =>
        path.Split('/') is [_, _, ['c', .. var code], ..] && ushort.TryParse(code, out var race)
            ? race : throw new InvalidDataException($"No race code found in {path}.");
}
