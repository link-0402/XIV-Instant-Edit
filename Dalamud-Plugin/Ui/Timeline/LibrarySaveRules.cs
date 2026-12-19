using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The save row's Library choice for a face session, without ImGui: Save to's choices, the library chosen, the face's name
/// and why Save into a library waits.
/// </summary>
internal static class LibrarySaveRules
{
    private const string FacePrefix = "cfxf_";
    private static readonly AnimationDestination[] BodyDestinations = [AnimationDestination.NewMod, AnimationDestination.InPlace, AnimationDestination.NewOption];
    private static readonly AnimationDestination[] FaceDestinations =
        [AnimationDestination.NewMod, AnimationDestination.InPlace, AnimationDestination.NewOption, AnimationDestination.Library];

    /// <summary>The choices of Save to, in order: a face session also has Library.</summary>
    public static AnimationDestination[] Destinations(bool face) => face ? FaceDestinations : BodyDestinations;

    /// <summary>A choice's name under Save to.</summary>
    public static string Name(AnimationDestination place) => place switch
    {
        AnimationDestination.NewMod => "New mod",
        AnimationDestination.NewOption => "New option",
        AnimationDestination.Library => "Library",
        _ => "In place",
    };

    /// <summary>
    /// The library chosen, by mod folder: <paramref name="chosen"/> while it is one of <paramref name="directories"/>, or ""
    /// for New library; otherwise the first library, or New library when there are none.
    /// </summary>
    public static string Choice(IReadOnlyList<string> directories, string? chosen) =>
        chosen == "" || chosen != null && directories.Contains(chosen) ? chosen : directories.Count > 0 ? directories[0] : "";

    /// <summary>The Face name field's text for a face's motion: the motion without cfxf_.</summary>
    public static string Stem(string motion) => motion.StartsWith(FacePrefix, StringComparison.Ordinal) ? motion[FacePrefix.Length..] : motion;

    /// <summary>The motion a face name saves as, cfxf_ and the name; null unless it is a-z, 0-9 and _ within 31 bytes.</summary>
    public static string? Motion(string stem) => FaceLibraryMod.FaceName(stem) is { } motion && motion == FacePrefix + stem ? motion : null;

    /// <summary>
    /// Why the face can't be saved under <paramref name="stem"/>, or null. An edited face, or one under a new name, can't take
    /// the name of a face the game has (<paramref name="gameNames"/>, null while unknown): the pickers would leave it out.
    /// A face copied as it is keeps its own name (<paramref name="ownMotion"/>).
    /// </summary>
    public static string? FaceNameProblem(string stem, string ownMotion, bool edited, IReadOnlySet<string>? gameNames)
    {
        if (Motion(stem) is not { } motion) return "Use letters, numbers or _ in the face name.";
        if (!edited && motion == ownMotion) return null;
        if (gameNames == null) return "Reading the game's faces.";
        return gameNames.Contains(motion) ? $"The game has a face named {stem}. Choose another name." : null;
    }

    /// <summary>
    /// Why Save into a library waits, before what every save waits for: the session changed the expression's timeline too,
    /// which a library doesn't take; your libraries are being read; a new library's name (<paramref name="newLibraryProblem"/>);
    /// the face's name (<paramref name="faceProblem"/>). Null when it can save.
    /// </summary>
    public static string? Missing(bool timelineChanged, bool librariesRead, bool newLibrary, string? newLibraryProblem, string? faceProblem)
    {
        if (timelineChanged) return "A library only saves the face. Save the timeline changes first.";
        if (!librariesRead) return "Reading your libraries.";
        if (newLibrary && newLibraryProblem != null) return newLibraryProblem;
        return faceProblem;
    }

    /// <summary>
    /// Whether a library save goes Back and plays the face on the event Edit face opened it from: Use on this event ticked
    /// (<paramref name="useOnEvent"/>), the session still opened from that event (<paramref name="sameOrigin"/>), and Use for not
    /// cancelled (<see cref="FaceCopyOutcome.Cancelled"/>): then the face stays open, marked saved. Use for failing otherwise still goes.
    /// </summary>
    public static bool OnEvent(bool useOnEvent, bool sameOrigin, FaceCopyOutcome outcome) => useOnEvent && sameOrigin && !outcome.Cancelled;

    /// <summary>
    /// Save's tooltip for a library: an edited face is saved, an unedited one copied, into <paramref name="library"/> as <paramref name="motion"/>;
    /// with <paramref name="allRaces"/> for every race and face.
    /// </summary>
    public static string Tooltip(bool edited, string library, bool created, string motion, bool allRaces = false)
    {
        var into = created ? $"a new library, {library}," : library;
        var tip = edited ? $"Save the face into {into} as {motion}" : $"Copy the face into {into} as {motion}";
        return allRaces ? tip + ", for every race and face." : tip + ".";
    }

    /// <summary>A face session's All races tooltip, for every Save to choice.</summary>
    public const string FaceRacesTooltip = "Saves this face for every race and face.";

    /// <summary>
    /// Why a face session's All races is greyed, or null: the one All races tick works the same for every Save to choice, Library included, and
    /// only a face loaded as another race's (<paramref name="loadedAsOther"/>) can't take it (<see cref="RaceLoads.NoAllRaces"/>).
    /// </summary>
    public static string? FaceRacesWhy(bool loadedAsOther) => loadedAsOther ? RaceLoads.NoAllRaces : null;

    /// <summary>
    /// Whether a save writes something new, so "Nothing changed" doesn't hold it: an edit (<paramref name="dirty"/>), unsaved partner links,
    /// a repair, a body's All races copies no earlier save made (<paramref name="racesAddCopies"/>), or a face's All races on
    /// (<paramref name="faceRaces"/>), which gives the face as it is to every other race and face.
    /// </summary>
    public static bool HasChange(bool dirty, bool linksUnsaved, bool repair, bool racesAddCopies, bool faceRaces) =>
        dirty || linksUnsaved || repair || racesAddCopies || faceRaces;

    /// <summary>Whether All races shows its race list beside it: a body clip's where the row has room (<paramref name="showRaces"/>), never a face's.</summary>
    public static bool ShowsRaceList(bool face, bool showRaces) => showRaces && !face;

    /// <summary>
    /// What an All races library save adds to its message: how many other faces got the face (<paramref name="faces"/>, null without All
    /// races), and, when <paramref name="missing"/>, that some races got none.
    /// </summary>
    public static (string? Message, string? Problem) Races(int? faces, bool missing) => faces is not { } count ? (null, null)
        : (count switch { 0 => null, 1 => "Also saved for 1 other face.", _ => $"Also saved for {count} other faces." },
           missing ? "Some races got no face." : null);
}
