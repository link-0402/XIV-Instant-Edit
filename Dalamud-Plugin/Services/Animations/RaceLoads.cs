using InstantEdit.Models;
using InstantEdit.Studio.Models;

namespace InstantEdit.Services.Animations;

/// <summary>
/// A clip loaded as another race's (Load as different race): <paramref name="Race"/> the race chosen and <paramref name="Actor"/> the actor's own,
/// such as "c0201" and "c0801"; <paramref name="DonorPath"/> the file its motion and timeline were read from, null once a save wrote that motion
/// into the actor's file, which is then read as it is.
/// </summary>
internal sealed record LoadedAs(string Race, string Actor, string? DonorPath);

/// <summary>What loading a clip as another race reads: that race's file, or the actor's own with the note saying why.</summary>
internal readonly record struct RaceLoadPlan(string? DonorPath, string? Note);

/// <summary>
/// Loading a body clip from another race's file (Load as different race): which file that race plays for it, and when it can't. The motion is
/// rebuilt for the actor's race as a borrowed clip is (<see cref="AnimationBones.AutomaticRebuild"/>). No Dalamud dependencies.
/// </summary>
internal static class RaceLoads
{
    /// <summary>Why a save of another race's motion is refused without a rebuild for the actor's race.</summary>
    public const string NeedsRebuild = "Another race's motion saves only rebuilt for your character's race.";

    /// <summary>Why All races is off for another race's motion.</summary>
    public const string NoAllRaces = "Not available for another race's motion.";

    /// <summary>
    /// The races the actor of <paramref name="actor"/> (801 for c0801) can load as, in the game's order: every other playable race on its side
    /// of the Lalafell line, as the game's load table only lends within it. Every playable race while the actor's race is unknown.
    /// </summary>
    public static IEnumerable<ushort> Choices(ushort? actor) =>
        RaceInfo.PlayableCodes.Where(race => actor is not { } own || race != own && Lalafell(race) == Lalafell(own));

    private static bool Lalafell(ushort race) => race is 1101 or 1201;

    /// <summary>
    /// Which file <paramref name="race"/> plays for the clip at <paramref name="gamePath"/> (the file the actor plays, through the load table
    /// <paramref name="table"/>), or why the actor's own file is read: a face or expression, a file outside <c>bt_common</c>, one holding other
    /// animations, a race across the Lalafell line, or the same file. <paramref name="actor"/> is the actor's race, such as "c0801".
    /// </summary>
    public static RaceLoadPlan Plan(string gamePath, string? actor, ushort race, bool face, bool holdsOthers, PapLoadTable? table)
    {
        if (face) return new(null, "Face animations load only as their own race.");
        if (RaceFit.Code(actor) is not { } own) return new(null, "Your character's race is unknown.");
        if (own == race) return new(null, null);
        if (!Choices(own).Contains(race)) return new(null, "Lalafell and other races don't share motion.");
        if (!RaceCopies.InCommonFolder(gamePath)) return new(null, "Only unarmed emotes and idles load as another race.");
        if (holdsOthers) return new(null, "This file contains other animations.");
        if (table == null) return new(null, "The game's load table couldn't be read.");
        var path = table.Resolve($"chara/human/c{race:D4}/{gamePath.Split('/', 4)[3]}");
        return path == gamePath ? new(null, SameFile(race)) : new(path, null);
    }

    /// <summary>
    /// Whether the character shows <paramref name="source"/> only through a preview: another race's motion still read from that race's file,
    /// which the game doesn't play for the actor (Live plays over the actor's own file).
    /// </summary>
    public static bool NeedsPreview(AnimationTimelineSource source) => source.LoadedAs is { DonorPath: not null } && !source.Standalone;

    /// <summary>The note for a race that plays the actor's own file.</summary>
    public static string SameFile(ushort race) => $"{RaceInfo.NameOf(race)} plays the same file.";

    /// <summary>The note for another race's motion, fitted to the actor's race.</summary>
    public static string Fitted(ushort race, ushort actor) => $"{RaceInfo.NameOf(race)}'s motion, fitted to {RaceInfo.NameOf(actor)}.";

    /// <summary>The note for the actor's file holding another race's motion a save wrote into it.</summary>
    public static string Saved(ushort race) => $"{RaceInfo.NameOf(race)}'s motion, as saved.";

    /// <summary>The note when the collection gives no file at the path <paramref name="race"/> plays.</summary>
    public static string Missing(ushort race) => $"{RaceInfo.NameOf(race)} has no file for this animation.";

    /// <summary>The note when <paramref name="race"/>'s file can't stand in for the clip: it lacks it, holds others, names no race or can't be read.</summary>
    public static string Unusable(ushort race) => $"{RaceInfo.NameOf(race)}'s file can't be used for this animation.";

    /// <summary>The note when <paramref name="race"/>'s file couldn't be matched to a skeleton.</summary>
    public static string NoSkeleton(ushort race) => $"{RaceInfo.NameOf(race)}'s skeleton wasn't found.";

    /// <summary>
    /// The entry of <paramref name="pap"/>, another race's file, that stands in for the clip <paramref name="name"/> on binding <paramref name="binding"/>:
    /// the one of that name and binding, in a file holding no other animation and naming a playable race; null otherwise.
    /// </summary>
    public static int? DonorEntry(AnimationPap pap, string name, int binding)
    {
        if (pap.ModelType != 0 || !RaceInfo.IsPlayableCode(pap.ModelId) || AnimationEditService.HoldsOthers(pap, binding))
            return null;
        var found = pap.Entries.Select((entry, index) => (entry, index)).Where(e => e.entry.Name == name && e.entry.Binding == binding).ToArray();
        return found.Length == 1 ? found[0].index : null;
    }

    /// <summary>
    /// Whether the newest finished edit that wrote exactly the file at <paramref name="gamePath"/> (hash <paramref name="hash"/>) in
    /// <paramref name="collection"/> saved <paramref name="race"/>'s motion into it: the file is then read as saved, not from that race again.
    /// </summary>
    public static bool SavedAs(IEnumerable<AnimationEditJournal> recovery, Guid collection, bool startup, string gamePath, string hash, string race)
    {
        foreach (var journal in recovery)
            if (journal is { State: "Completed", Request: { Operation: AnimationOperation.EditTimeline, Timeline: { Face: null } edit } } &&
                journal.Request.Capture.CollectionId == collection && edit.Startup == startup &&
                journal.Files.Any(file => file.GamePath == gamePath && file.AfterHash == hash))
                return edit.AsRace == race;
        return false;
    }

    /// <summary>
    /// <paramref name="clip"/>, read from another race's file, with <paramref name="candidate"/> chosen as the skeleton it was made for. The
    /// choice stays on the open clip: the listener's choices are keyed by the actor's own clip, which this one shares, so one made there would
    /// put that race's skeleton on the actor's own file.
    /// </summary>
    public static AnimationClip Chosen(AnimationClip clip, SkeletonCandidate candidate)
    {
        if (clip.Resolution is not { } resolution || !resolution.Candidates.Contains(candidate))
            throw new InvalidOperationException("The available skeletons changed. Refresh the capture.");
        if (resolution.State == SkeletonResolutionState.Incompatible)
            throw new InvalidOperationException("Choose a compatible source skeleton before retargeting.");
        return clip with
        {
            Resolution = resolution with { State = SkeletonResolutionState.Matched, Selected = candidate, Reason = null }, LastOperationError = null,
        };
    }

    /// <summary>
    /// The race the actor's body clips are read as once kept edits (<paramref name="keptAsRace"/>, such as "c0201"; null for its own) come
    /// back: theirs for a body clip, so they land on the motion they were made on, and <paramref name="current"/> for a face or expression,
    /// which never loads as another race. Kept edits from before Load as different race have none: their own race, as they were made.
    /// </summary>
    public static ushort? RestoredRace(ushort? current, string? keptAsRace, bool body) => body ? RaceFit.Code(keptAsRace) : current;

    /// <summary>
    /// Whether the save row offers Keep its own and Repair onto for <paramref name="source"/>: not for another race's motion still read from
    /// its file, which saves only rebuilt for the actor's race (<see cref="SaveProblem"/>).
    /// </summary>
    public static bool OffersOwnSkeleton(AnimationTimelineSource source) => source.LoadedAs is not { DonorPath: not null };

    /// <summary>
    /// Why a save of <paramref name="source"/> with <paramref name="repairModel"/>, the race its bake rebuilds for, is refused: another race's motion
    /// still read from that race's file must be rebuilt for the actor's race, or the file would keep a motion built for another race than its header names.
    /// Null when it can be saved.
    /// </summary>
    public static string? SaveProblem(AnimationTimelineSource source, string? repairModel) =>
        source.LoadedAs is { DonorPath: not null, Actor: var actor } && !source.Standalone && source.FileModel != actor && repairModel != actor
            ? NeedsRebuild : null;
}
