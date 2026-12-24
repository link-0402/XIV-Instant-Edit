using InstantEdit.Models;
using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

/// <summary> Every tour, built over the plugin's seams. Dalamud-free. One partial per tour. </summary>
internal static partial class TourCatalog
{
    /// <summary> The needs in the order the Tours window lists them. </summary>
    public static readonly TourNeeds[] NeedOrder = [TourNeeds.Blender, TourNeeds.GPose];

    /// <summary> The Tours window's headings. </summary>
    public const string GeneralGroup = "General";
    public const string AnimationGroup = "Animation";
    public const string PhysicsGroupName = "Physics";

    /// <summary> Every tour in the Tours window's order: each group together. </summary>
    public static IReadOnlyList<TourDefinition> Build(TourSeams seams)
        =>
        [
            Basics(seams), Texture(seams), Blender(seams), Material(seams), BuildMod(seams), Quick(seams), History(seams),
            Animation(seams), Cuts(seams), Bones(seams), Pose(seams), Events(seams), Loops(seams), Partners(seams),
            PhysicsSimple(seams), Physics(seams), PhysicsFitting(seams), PhysicsPoints(seams),
        ];

    public static TourDefinition? Find(IReadOnlyList<TourDefinition> tours, string key)
        => tours.FirstOrDefault(tour => tour.Key == key);

    public static bool NeedMet(TourNeeds need, TourSeams seams) => need switch
    {
        TourNeeds.Blender => seams.BlenderOnline(),
        TourNeeds.GPose => seams.IsGPosing(),
        _ => true,
    };

    /// <summary> A need's label in the Tours window, met or not. </summary>
    public static string NeedText(TourNeeds need, bool met) => need switch
    {
        TourNeeds.Blender => met ? "Blender" : "Blender offline",
        TourNeeds.GPose => met ? "GPose" : "Enter GPose",
        _ => string.Empty,
    };

    /// <summary> Shows a main window tab, opening the window first. </summary>
    private static Action ShowMain(TourSeams seams, MainTab tab) => () =>
    {
        seams.OpenMainWindow();
        seams.ShowTab(tab);
    };

    /// <summary> Shows On Screen listing only <paramref name="kind"/>, where the tours that edit pick a row of your gear. </summary>
    private static Action ShowOnScreen(TourSeams seams, ResourceKinds kind) => () =>
    {
        ShowMain(seams, MainTab.OnScreen)();
        seams.ShowOnly(kind);
    };

    /// <summary> Waits for Penumbra on the main window's dot, with <paramref name="tab"/> open. </summary>
    private static TourStep PenumbraGate(TourSeams s, MainTab tab) =>
        new(TourTargetIds.MainDotPenumbra, "Start Penumbra", "The tour goes on once Penumbra is running.", TourStepKind.Gate)
        {
            NoSkip = true,
            Extra = true,
            Prepare = ShowMain(s, tab),
            Arm = () => s.PenumbraAvailable,
            Waiting = "Waiting for Penumbra",
            Met = "Penumbra is running",
        };

    /// <summary> A step's lost entry that never changes. </summary>
    private static Func<TourLost?> Lost(string text, string? target = null, Action? show = null)
    {
        var lost = new TourLost(text, target, show);
        return () => lost;
    }

    /// <summary>
    /// The lost entry of a step that waits on the row the tours picked on your gear (<see cref="TourPicks"/>): Include vanilla while
    /// it's off, else the list, where <paramref name="kind"/> ("texture") names the rows.
    /// </summary>
    private static Func<TourLost?> RowLost(TourSeams s, string kind)
    {
        var tick = new TourLost($"Tick Include vanilla to list the game's own {kind}s.", TourTargetIds.OnScreenVanilla);
        var find = new TourLost($"Open Gear to see your {kind}s.", TourTargetIds.OnScreenList);
        return () => s.IncludeVanilla() ? find : tick;
    }

    /// <summary>
    /// Asks for Include vanilla while no row <paramref name="row"/> marks shows. Passed by with it ticked already, where the row's own step
    /// says what to do; ticked in the step, it calls <paramref name="ticked"/>.
    /// </summary>
    private static TourStep VanillaStep(TourSeams s, string row, Action ticked, Action prepare)
    {
        var asked = false;
        return new(OnScreenVanilla, "Include vanilla", "Tick Include vanilla to see the game's own files.", TourStepKind.YourTurn)
        {
            NoSkip = true,
            Extra = true,
            YourTurnLabel = "Tick Include vanilla",
            Prepare = prepare,
            Warning = () => s.OnScreenReading() ? "Reading what you're wearing." : null,
            SkipIf = () =>
            {
                if (s.Marked(row))
                    return true;
                if (!s.IncludeVanilla())
                    return false;
                if (asked)
                    ticked();
                asked = false;
                return true;
            },
            Arm = () =>
            {
                asked = true;
                return () => false;
            },
        };
    }

    /// <summary> The name a tour's save gives its new mod: the tour's title and the second, so each run makes its own mod. </summary>
    public static string NewModName(string title, DateTime at)
        => $"{title} {at.ToString("yyyy-MM-dd HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>
    /// A name field's text once a tour fills it: the tour's name when the field is empty, still holds the name it offered, or holds a
    /// name a tour made (an earlier run's, whose mod exists now); else the user's own.
    /// </summary>
    public static string Prefill(string current, string offered, string tourName)
        => string.IsNullOrWhiteSpace(current) || string.Equals(current, offered, StringComparison.Ordinal) || IsTourName(current) ? tourName : current;

    /// <summary> The titles of the tours whose save names a new mod, and the ones they had before. </summary>
    private static readonly string[] SavingTitles =
    [
        TextureTitle, MaterialTitle, AnimationTitle, PoseTitle, PoseOldTitle, BuildTitle, CutsTitle, BonesTitle, EventsTitle, LoopsTitle, PartnersTitle,
        PhysicsSimpleTitle, PhysicsTitle, PhysicsOldTitle,
    ];

    // What NewModName puts after the title; names made before the seconds were added end at the minute.
    private static readonly System.Text.RegularExpressions.Regex TourStamp =
        new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}-[0-9]{2}(-[0-9]{2})?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary> A name a tour made: a tour's title, then the date and time <see cref="NewModName"/> puts after it. </summary>
    public static bool IsTourName(string name)
        => SavingTitles.Any(title => name.Length > title.Length + 1 && name.StartsWith(title + " ", StringComparison.Ordinal)
                                     && TourStamp.IsMatch(name[(title.Length + 1)..]));

    /// <summary> An export result that made a new mod: a game model's first export. </summary>
    public static bool IsNewModCode(ResultCode code)
        => code is ResultCode.VanillaModCreated or ResultCode.VanillaModCreatedWithWarnings;
}
