using System.Globalization;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// A face opened on its own (Edit face) and saved moving, and the expressions that play it on their own: /smile plays smile.pap's
/// cfxf_smile through facial/pose/smile, whose timeline times the face as a pose (0 to 1 over 150 frames), so the game held its first
/// frame. Retimed to play the face whole over its length (<see cref="TimelineConvert.RetimeFace"/>), the timeline goes into the saved
/// mod beside the face. Measured 2026-12-12: such a timeline plays a 168-frame face whole and still holds every other race's and face's
/// still smile.
/// </summary>
internal static class ExpressionRetime
{
    /// <summary>What a save does with an expression's timeline that plays the saved face.</summary>
    internal enum Route : byte
    {
        /// <summary>Nothing: it plays the face whole already, or untimed.</summary>
        None,

        /// <summary>Added beside the face, mapped only where the face's own file is: the game's own timeline, or for New option one of that mod's.</summary>
        Add,

        /// <summary>Written over like the face: in place, the mod's own that goes only with this face's file.</summary>
        Replace,

        /// <summary>Left as it is, and the save's message names it: another mod's.</summary>
        Skip,

        /// <summary>Left as it is, and the save's message names it: the mod saved into maps it in a way the save can't change safely.</summary>
        Keep,
    }

    /// <summary>The save message's note when which expressions play the face couldn't be read: none was changed.</summary>
    public const string UncheckedNote = " Its expressions' timelines couldn't be checked.";

    /// <summary>The race and face folder of a face file (chara/human/c0801/animation/f0002/...); null for any other path.</summary>
    public static TimelineCatalogKey? FolderOf(string facePath)
    {
        if (facePath.Replace('\\', '/').ToLowerInvariant().Split('/') is not ["chara", "human", var race, "animation", var face, _, ..] ||
            race.Length != 5 || race[0] != 'c' || !ushort.TryParse(race.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var code))
            return null;
        try { return new TimelineCatalogKey(code, face); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>
    /// Whether an expression's <paramref name="timeline"/> plays the face <paramref name="motion"/> from <paramref name="facePath"/>: its one
    /// face (<see cref="ExpressionUse.PlayedFace"/>) is that motion, and the file it plays it from in that face's folder
    /// (<see cref="TimelineFace.FacePath"/>, the folder's always-loaded motions <paramref name="resident"/>) is that file. A timeline that
    /// can't be read plays none.
    /// </summary>
    public static bool PlaysFace(byte[] timeline, string motion, string facePath, IReadOnlySet<string> resident)
    {
        if (FolderOf(facePath) is not { } folder)
            return false;
        (string Motion, string? Pack)? played;
        try { played = ExpressionUse.PlayedFace(timeline); }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
        return played is { } face && face.Motion == motion &&
               string.Equals(TimelineFace.FacePath(folder, face.Motion, face.Pack, resident), facePath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// <paramref name="timeline"/> retimed to play <paramref name="motion"/> whole over <paramref name="frames"/> (<see cref="TimelineConvert.RetimeFace"/>);
    /// the timeline itself when that changes nothing, or when it plays the motion more than once: a kept face's loop, whose plays Keep
    /// chains at the face's length, so retiming each play alone would overlap them.
    /// </summary>
    public static byte[] Retime(byte[] timeline, string motion, int frames) =>
        TmbFile.Parse(timeline).Entries.Count(e => e.Magic == "C010" && e.Text == motion) > 1 ? timeline : TimelineConvert.RetimeFace(timeline, motion, frames);

    /// <summary>
    /// What a save into <paramref name="destination"/> does with a timeline playing the saved face: one from another mod than the one saved
    /// into (<paramref name="destinationMod"/>: the face's own in place, the option's for New option, none for a new mod) is left as it is,
    /// changed or not (<see cref="Route.Skip"/>); else one the retime leaves as it is (<paramref name="changes"/> false) needs nothing. Else:
    /// <list type="bullet">
    /// <item>In place, the game's own is added beside the face, unless the mod maps that game path already, an off option too, or has a file
    /// at the path the save would add (<paramref name="mappedInMod"/>); the mod's own is written over when it can be (<paramref name="canReplace"/>)
    /// and no option maps that file without this face's file (<paramref name="sharedWithOtherFaces"/>).</item>
    /// <item>New option adds it to the new option, unless another option of the mod would play over it there (<paramref name="outranked"/>).</item>
    /// <item>A new mod adds the game's own.</item>
    /// </list>
    /// What the mod's options are in the way of is left as it is too (<see cref="Route.Keep"/>). A library save writes none.
    /// </summary>
    public static Route RouteOf(AnimationDestination destination, string? timelineMod, string? destinationMod, bool changes, bool canReplace = true,
        bool mappedInMod = false, bool sharedWithOtherFaces = false, bool outranked = false)
    {
        if (destination == AnimationDestination.Library)
            return Route.None;
        var own = timelineMod != null && destinationMod != null && string.Equals(timelineMod, destinationMod, StringComparison.OrdinalIgnoreCase);
        if (timelineMod != null && !own)
            return Route.Skip;
        if (!changes)
            return Route.None;
        return destination switch
        {
            AnimationDestination.InPlace when timelineMod == null => mappedInMod ? Route.Keep : Route.Add,
            AnimationDestination.InPlace => canReplace && !sharedWithOtherFaces ? Route.Replace : Route.Keep,
            AnimationDestination.NewOption => outranked ? Route.Keep : Route.Add,
            _ => timelineMod == null ? Route.Add : Route.Skip,
        };
    }

    /// <summary>
    /// The save message's note on the expressions left as they are, by name: those whose timeline comes from another mod
    /// (<paramref name="otherMod"/>, <see cref="Route.Skip"/>), then those the mod saved into keeps as it maps them (<paramref name="kept"/>,
    /// <see cref="Route.Keep"/>). Empty for none.
    /// </summary>
    public static string Note(IEnumerable<string> otherMod, IEnumerable<string> kept) =>
        Line(otherMod, "comes from another mod", "come from other mods") + Line(kept, "was left as this mod maps it", "were left as this mod maps them");

    private static string Line(IEnumerable<string> names, string one, string several)
    {
        var distinct = names.Distinct(StringComparer.Ordinal).ToList();
        return distinct.Count switch
        {
            0 => "",
            1 => $" {distinct[0]}'s timeline {one}.",
            _ => $" The timelines of {string.Join(", ", distinct.Take(distinct.Count - 1))} and {distinct[^1]} {several}.",
        };
    }
}
