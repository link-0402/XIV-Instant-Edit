using System.Collections.Immutable;
using InstantEdit.Ui.Timeline;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>An expression a face saved into a library can be used for: its timeline key, its name and the face its game timeline plays.</summary>
internal sealed record ExpressionChoice(string Key, string Name, string Motion);

/// <summary>
/// Use for: an expression emote's own timeline made to play a face saved into a library, kept and looping, as a new mod writes it.
/// The base is always the game's own timeline, so the mod is the same whatever other mods change that expression.
/// </summary>
internal static class ExpressionUse
{
    /// <summary>An expression's timeline file, as the game and mods name it.</summary>
    public static string GamePath(string key) => $"chara/action/{key}.tmb";

    /// <summary>
    /// The one face an expression's timeline plays (a C010 on the Expression lane playing a cfxf_ face; its blinks aside); null when it has
    /// none or several.
    /// </summary>
    public static TimelineEvent? SoleFace(TimelineDocument document)
    {
        var faces = document.Events.IsDefault ? [] : document.Events
            .Where(e => e.Magic == "C010" && e.Lane == TimelineLane.Expression && e.Path.StartsWith("cfxf_", StringComparison.Ordinal)).Take(2).ToArray();
        return faces.Length == 1 ? faces[0] : null;
    }

    /// <summary>An expression's timeline as an expression's own (<see cref="TimelineDocument.Expression"/>), at its header's length.</summary>
    private static TimelineDocument Read(TmbFile file) =>
        TimelineConvert.Read(file, TimelineDocument.ExpressionFrames(file.Length)) with { Expression = true };

    /// <summary>
    /// The game's timeline <paramref name="vanilla"/> of an expression with its one face playing <paramref name="motion"/> from the pack
    /// <paramref name="pack"/>, kept (<see cref="TimelineEdits.Keep"/>): a face that moves over its <paramref name="frames"/> loops for as long
    /// as the expression stays on, a still one holds. Everything else, the header too, stays as the game has it.
    /// </summary>
    public static byte[] Build(byte[] vanilla, string motion, string pack, int frames)
    {
        var document = Read(TmbFile.Parse(vanilla));
        var face = SoleFace(document) ?? throw new InvalidDataException("This expression doesn't play exactly one face.");
        var lengths = new Dictionary<string, int>(StringComparer.Ordinal) { [motion] = frames };
        var played = document with
        {
            Events = document.Events.Replace(face, face with { Path = motion, Pack = null }),
            FacePack = pack,
        };
        return TimelineConvert.Apply(vanilla, TimelineEdits.Keep(played, face.Key, true, lengths), lengths);
    }

    /// <summary>
    /// The <paramref name="expressions"/> Use for lists, in their order: those whose game timeline (<paramref name="vanilla"/>, by game path)
    /// plays exactly one face, each with that face. One the game has no timeline for is left out, and so is one whose timeline can't be read
    /// or parsed, which <paramref name="skipped"/> hears of (its key and why).
    /// </summary>
    public static ImmutableArray<ExpressionChoice> Choices(IEnumerable<(string Key, string Name)> expressions, Func<string, byte[]?> vanilla,
        Action<string, Exception>? skipped = null)
    {
        var choices = ImmutableArray.CreateBuilder<ExpressionChoice>();
        foreach (var (key, name) in expressions)
        {
            if (!AnimationDependencies.SafeGamePath(GamePath(key)))
                continue;
            try
            {
                if (vanilla(GamePath(key)) is { } bytes && SoleFace(Read(TmbFile.Parse(bytes))) is { } face)
                    choices.Add(new ExpressionChoice(key, name, face.Path));
            }
            catch (Exception e)
            {
                // A timeline this can't read isn't offered; the others still are.
                skipped?.Invoke(key, e);
            }
        }
        return choices.ToImmutable();
    }

    /// <summary>
    /// The expression Use for plays: the one chosen (<paramref name="key"/>), else the one whose game timeline plays the face the session opened
    /// (<paramref name="motion"/>), else the first; null when there is none.
    /// </summary>
    public static ExpressionChoice? Chosen(ImmutableArray<ExpressionChoice> choices, string? key, string? motion)
    {
        if (choices.IsDefaultOrEmpty)
            return null;
        return choices.FirstOrDefault(c => c.Key == key) ?? choices.FirstOrDefault(c => c.Motion == motion) ?? choices[0];
    }

    /// <summary>The name the new mod is given before it is made unique: the expression's, then the face's without cfxf_ ("Smile my_face").</summary>
    public static string ModName(string expression, string motion) =>
        $"{expression} {(motion.StartsWith("cfxf_", StringComparison.Ordinal) ? motion[5..] : motion)}";

    /// <summary>
    /// The face an expression's game timeline <paramref name="vanilla"/> plays (<see cref="SoleFace"/>): its motion, and the pack its event names,
    /// else the timeline's; null when it plays none or several.
    /// </summary>
    public static (string Motion, string? Pack)? PlayedFace(byte[] vanilla)
    {
        var document = Read(TmbFile.Parse(vanilla));
        return SoleFace(document) is { } face ? (face.Path, string.IsNullOrEmpty(face.Pack) ? document.FacePack : face.Pack) : null;
    }

    /// <summary>The always-loaded face file of <paramref name="race"/>'s face folder <paramref name="face"/>.</summary>
    public static string ResidentPath(ushort race, string face) => $"chara/human/c{race:D4}/animation/{face}/resident/face.pap";

    /// <summary>The pack a face file at <paramref name="gamePath"/> is (nonresident/emot/laugh.pap is emot/laugh); null for a resident face.pap.</summary>
    public static string? SourcePack(string gamePath)
    {
        var path = gamePath.Replace('\\', '/');
        var at = path.IndexOf("/nonresident/", StringComparison.OrdinalIgnoreCase);
        return at < 0 || !path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) ? null : path[(at + "/nonresident/".Length)..^".pap".Length];
    }

    /// <summary>
    /// The face folders a Use for mod gives the face: the saving character's (<paramref name="own"/>) first, always, then every face folder of
    /// every one of <paramref name="races"/> that a player face uses (<paramref name="playerFolders"/>, <see cref="LipSyncRaces.PlayerFace"/>: none
    /// while a race's are unknown) and the collection has (<paramref name="faceExists"/>, its resident face), each once, in race and folder order.
    /// </summary>
    public static ImmutableArray<(ushort Race, string Face)> Folders((ushort Race, string Face) own, IEnumerable<ushort> races,
        Func<ushort, IReadOnlySet<ushort>?> playerFolders, IReadOnlyList<string> faceFolders, Func<ushort, string, bool> faceExists)
    {
        var folders = ImmutableArray.CreateBuilder<(ushort Race, string Face)>();
        folders.Add(own);
        foreach (var race in races)
        {
            var players = playerFolders(race);
            foreach (var face in faceFolders)
                if (LipSyncRaces.PlayerFace(players, face) && faceExists(race, face) &&
                    !(race == own.Race && string.Equals(face, own.Face, StringComparison.OrdinalIgnoreCase)))
                    folders.Add((race, face));
        }
        return folders.ToImmutable();
    }

    /// <summary>
    /// One way a face folder gets the face (<see cref="FolderAttempts"/>): face <paramref name="Motion"/> in <paramref name="Path"/>, baked with the
    /// edit's layers or as it is; <paramref name="Fallback"/> when it is the expression's own face rather than the one the edit was made from;
    /// <paramref name="Transfer"/> when the saved face's motion is carried onto it, the game's own (<see cref="FaceTransfer"/>).
    /// </summary>
    internal sealed record FolderAttempt(string Path, string Motion, bool Bake, bool Fallback = false, bool Transfer = false);

    /// <summary>
    /// The ways a face folder other than the saving character's gets the face, tried in order until one works: for a face not
    /// <paramref name="edited"/> that differs from the game's face it was made from, its motion carried onto that face as the game has it there
    /// (<paramref name="transfer"/>); its own copy of the face the edit was made from (<paramref name="sourcePath"/>, <paramref name="editMotion"/>),
    /// baked with the edit's layers when the face was <paramref name="edited"/>; else the face the expression's game timeline plays there
    /// (<paramref name="expressionPath"/>, <paramref name="expressionMotion"/>) as it is, so the folder keeps a face. An own copy from the same mod
    /// or library as the saved face (<paramref name="ownFromSaved"/>) is that face made for the folder, so it goes before the carried one; the
    /// game's file or another mod's version there is not the saved face, so the carried one goes first. A path the folder has none of (null) is
    /// left out, and so is the expression's face when it is the copy as it is. None: the folder gets no file. Without <paramref name="fallback"/>
    /// (a library entry, which must be the saved face) the expression's own face is never tried, and a face not edited takes the folder's own
    /// copy only when it comes from where the saved face does (<paramref name="ownFromSaved"/>): another's version is another face.
    /// </summary>
    public static ImmutableArray<FolderAttempt> FolderAttempts(string? sourcePath, string editMotion, bool edited, string? expressionPath, string? expressionMotion,
        (string Path, string Motion)? transfer = null, bool ownFromSaved = false, bool fallback = true)
    {
        var attempts = ImmutableArray.CreateBuilder<FolderAttempt>(3);
        var carried = transfer is { } onto && !edited ? new FolderAttempt(onto.Path, onto.Motion, false, Transfer: true) : null;
        if (!fallback && !edited && !ownFromSaved)
            sourcePath = null;
        var ownFirst = ownFromSaved && sourcePath != null;
        if (carried != null && !ownFirst)
            attempts.Add(carried);
        if (sourcePath != null)
            attempts.Add(new FolderAttempt(sourcePath, editMotion, edited));
        if (carried != null && ownFirst)
            attempts.Add(carried);
        if (fallback && expressionPath != null && expressionMotion != null && !attempts.Contains(new FolderAttempt(expressionPath, expressionMotion, false)))
            attempts.Add(new FolderAttempt(expressionPath, expressionMotion, false, true));
        return attempts.ToImmutable();
    }

    /// <summary>What a Use for save says when some face folders play no face with its mod (<see cref="FacelessProblem"/>).</summary>
    public const string FacelessText = "Some races play no face with it.";

    /// <summary>
    /// Why some races play no face with a Use for mod, or null: <paramref name="none"/> face folders got no face, or one of
    /// <paramref name="races"/> was left out of <see cref="Folders"/> because its player faces are unknown (<paramref name="playerFolders"/> null,
    /// the sheets unreadable) while the game has face folders for it besides the saver's (<paramref name="hasOtherFaces"/>).
    /// </summary>
    public static string? FacelessProblem(int none, IEnumerable<ushort> races, Func<ushort, IReadOnlySet<ushort>?> playerFolders,
        Func<ushort, bool> hasOtherFaces) =>
        none > 0 || races.Any(race => playerFolders(race) == null && hasOtherFaces(race)) ? FacelessText : null;

    /// <summary>The game paths a Use for mod writes: the expression's timeline (<paramref name="key"/>), then <paramref name="pack"/> in each of <paramref name="folders"/>.</summary>
    public static ImmutableArray<string> Files(string key, string pack, IEnumerable<(ushort Race, string Face)> folders) =>
        [GamePath(key), .. folders.Select(folder => $"chara/human/c{folder.Race:D4}/animation/{folder.Face}/nonresident/{pack}.pap")];
}
