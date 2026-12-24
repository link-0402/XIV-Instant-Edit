using InstantEdit.Services.Painter;

namespace InstantEdit.Services.Physics;

/// <summary> The five physics files a character loads, in the order the game holds them: body, face, hair, headgear and top. </summary>
internal enum PhysicsSlot
{
    Body,
    Face,
    Hair,
    Headgear,
    Top,
}

/// <summary> Where a hair physics save goes (<see cref="PhysicsSlots.HairSave"/>). </summary>
internal enum HairSaveTarget
{
    None,
    Owner,
    HairMod,
}

/// <summary>
/// The physics slots: their names and skeleton folders, each loaded file's game path from Penumbra's
/// resource tree, what the physics window's list says for a file, and the areas a file of each slot can
/// add. Pure, so it is tested without the game.
/// </summary>
internal static class PhysicsSlots
{
    public const int Count = 5;

    /// <summary> "Body", "Face", "Hair", "Headgear" or "Top". </summary>
    public static string Label(PhysicsSlot slot) => slot switch
    {
        PhysicsSlot.Body => "Body",
        PhysicsSlot.Face => "Face",
        PhysicsSlot.Hair => "Hair",
        PhysicsSlot.Headgear => "Headgear",
        _ => "Top",
    };

    /// <summary> The skeleton folder of the slot's files: "base", "face", "hair", "met" or "top". </summary>
    public static string Folder(PhysicsSlot slot) => slot switch
    {
        PhysicsSlot.Body => "base",
        PhysicsSlot.Face => "face",
        PhysicsSlot.Hair => "hair",
        PhysicsSlot.Headgear => "met",
        _ => "top",
    };

    /// <summary> The slot of a physics file's game path, by its skeleton folder; null for anything else. </summary>
    public static PhysicsSlot? SlotOf(string gamePath)
    {
        var path = PathRules.NormalizeGamePath(gamePath);
        if (!path.EndsWith(".phyb", StringComparison.OrdinalIgnoreCase))
            return null;
        foreach (var slot in Enum.GetValues<PhysicsSlot>())
            if (path.Contains($"/skeleton/{Folder(slot)}/", StringComparison.OrdinalIgnoreCase))
                return slot;
        return null;
    }

    /// <summary>
    /// The game path of the file a slot's handle loaded: the first of the slot's game paths that
    /// Penumbra's resource tree (file to the game paths it serves) lists for it, or the handle itself
    /// when it is a game path no mod replaces. Null when neither says.
    /// </summary>
    public static string? GamePath(PhysicsSlot slot, string handleFile, IReadOnlyDictionary<string, HashSet<string>>? tree)
    {
        var handle = PainterVisibility.NormalizePath(handleFile);
        if (handle.Length == 0)
            return null;
        if (tree is not null &&
            tree.Where(entry => PainterVisibility.NormalizePath(entry.Key) == handle)
                .SelectMany(entry => entry.Value).Select(PathRules.NormalizeGamePath).Where(path => SlotOf(path) == slot)
                .Order(StringComparer.Ordinal).FirstOrDefault() is { } listed)
            return listed;
        if (PreviewGamePath(slot, handleFile) is { } previewed)
            return previewed;
        var own = PathRules.NormalizeGamePath(handle);
        return !Path.IsPathRooted(handle) && SlotOf(own) == slot ? own : null;
    }

    /// <summary>
    /// The game path a physics preview file stands in for: the preview writes it at
    /// <c>&lt;cache&gt;/physics-preview/&lt;session&gt;/&lt;revision&gt;/&lt;game path&gt;</c>. Null for any other file or another slot's.
    /// </summary>
    public static string? PreviewGamePath(PhysicsSlot slot, string handleFile)
    {
        var path = PainterVisibility.NormalizePath(handleFile);
        var marker = $"/{PhysicsPreviewService.CacheFolder}/";
        var at = path.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return null;
        // Past the session and revision folders.
        var parts = path[(at + marker.Length)..].Split('/', 3);
        return parts.Length == 3 && SlotOf(parts[2]) == slot ? parts[2] : null;
    }

    /// <summary>
    /// The game path the last reading found for a slot, while the slot's handle still names the same file:
    /// Penumbra's tree lists no physics file for a moment after a redraw.
    /// </summary>
    public static string? PreviousGamePath(PhysicsSlot slot, string handleFile, PhysicsTarget? previous)
        => previous is not null && handleFile.Length > 0 && previous.Character.PhysicsFiles[(int)slot] == handleFile &&
           previous.File(slot).GamePath is { Length: > 0 } known
            ? known
            : null;

    private static readonly System.Text.RegularExpressions.Regex HairId =
        new("/skeleton/hair/h([0-9]{4})/", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether the hair export made the skeleton of the hair at <paramref name="gamePath"/>: a record with its skeleton ID
    /// (or moving from it) for the mod folder <paramref name="owner"/>, or with no folder. A hair your own physics mod
    /// replaces (<paramref name="mine"/>) no longer says which mod it is, so the ID alone counts.
    /// </summary>
    public static bool ManagedHair(IEnumerable<ManagedHairSkeleton> records, string owner, bool mine, string gamePath)
    {
        if (!mine && owner.Length == 0 || HairId.Match(PathRules.NormalizeGamePath(gamePath)) is not { Success: true } match)
            return false;
        var id = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return records.Any(record => (record.SkeletonId == id || record.MovingFrom?.Contains(id) == true) &&
                                     (mine || record.Folder is null || string.Equals(record.Folder, owner, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary> The bones every file but <paramref name="except"/>'s moves, from each slot's moved bones. </summary>
    public static IReadOnlySet<string> Elsewhere(IReadOnlyList<IReadOnlySet<string>> moved, PhysicsSlot except)
    {
        var bones = new HashSet<string>(StringComparer.Ordinal);
        for (var slot = 0; slot < moved.Count; slot++)
            if (slot != (int)except)
                bones.UnionWith(moved[slot]);
        return bones;
    }

    /// <summary>
    /// What a file's row says it comes from: the mod's name, "game file", "no physics file" or
    /// "Can't be read". While previewed it keeps the edited document's source.
    /// </summary>
    public static string RowSource(PhysicsLoadedFile file, PhysicsDocument? document)
    {
        if (file.Problem is not null)
            return "Can't be read";
        if (file.GamePath.Length == 0)
            return "no physics file";
        if (file.Preview)
            return document is { } edited && edited.Slot == file.Slot ? $"{edited.Source.Label} (preview)" : "the preview";
        return Path.IsPathFullyQualified(file.ResolvedPath) ? file.Label : "game file";
    }

    /// <summary>
    /// Whether a save can go into the mod a loaded file comes from: a file on disk in a mod that isn't one of the builder's own.
    /// The mod must also still map the file (<see cref="PenumbraMods.PhysicsModService.OwnerMaps"/>).
    /// </summary>
    public static bool CanSaveIntoOwner(PhysicsLoadedFile file)
        => !file.Mine && file.Owner.Length > 0 && Path.IsPathFullyQualified(file.ResolvedPath);

    /// <summary>
    /// Whether the file the character loads now is the one the save popup offered to save into: the same mod folder and
    /// the same file on disk, whatever the case and slashes.
    /// </summary>
    public static bool SameOwnerFile(PhysicsLoadedFile offered, PhysicsLoadedFile now)
        => string.Equals(offered.Owner, now.Owner, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(offered.ResolvedPath.Replace('/', '\\'), now.ResolvedPath.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the file a slot loads now is the one the open document came from (<paramref name="sourcePath"/>), whatever
    /// the case and slashes: only then can a save go into its mod. False when the document names no file.
    /// </summary>
    public static bool IsDocumentSource(PhysicsLoadedFile loaded, string sourcePath)
        => sourcePath.Length > 0 &&
           string.Equals(loaded.ResolvedPath.Replace('/', '\\'), sourcePath.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the character loads something else in the open document's slot than what the document came from or was saved into (another
    /// race, game path or file), so its tab reads it again. Behind a preview the file isn't known: only the race and game path count.
    /// </summary>
    public static bool LoadsAnother(PhysicsDocument document, PhysicsTarget target)
    {
        var loaded = target.File(document.Slot);
        if (document.Race != target.Character.Race ||
            !string.Equals(PathRules.NormalizeGamePath(loaded.GamePath), PathRules.NormalizeGamePath(document.GamePath), StringComparison.OrdinalIgnoreCase))
            return true;
        if (loaded.Preview)
            return false;
        // A document saved into a builder mod names that mod, not the file the save wrote.
        return document.Source.Mod.Length > 0
            ? !string.Equals(loaded.Mod, document.Source.Mod, StringComparison.OrdinalIgnoreCase)
            : !IsDocumentSource(loaded, document.Source.Path);
    }

    private static readonly System.Text.RegularExpressions.Regex HairModelPath =
        new("^chara/human/c[0-9]{4}/obj/hair/h[0-9]{4}/model/[^/]+\\.mdl$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The drawn hair model's file on disk in Penumbra's resource tree (file to the game paths it serves): the first file outside the
    /// game that serves a hair model's game path. Null for a hair the game draws itself. Its skeleton ID, which the physics file's path
    /// carries, may differ from the model's, so the model is found by its own path.
    /// </summary>
    public static string? HairModel(IReadOnlyDictionary<string, HashSet<string>>? tree)
        => tree?.Where(entry => Path.IsPathFullyQualified(entry.Key) && entry.Value.Any(path => HairModelPath.IsMatch(PathRules.NormalizeGamePath(path))))
            .Select(entry => entry.Key).Order(StringComparer.Ordinal).FirstOrDefault();

    /// <summary>
    /// Where a hair physics save goes: into the mod its file comes from when the document came from that file
    /// (<paramref name="documentSource"/>, <see cref="IsDocumentSource"/>), else, for the game's file or one of your builder mods', into
    /// the mod the hair model comes from (<see cref="PhysicsLoadedFile.HairMod"/>). Either mod must still map its file in an option
    /// (<paramref name="mapped"/>: the physics file for the first, the hair model for the second). Never into a builder mod of its own.
    /// </summary>
    public static HairSaveTarget HairSave(PhysicsLoadedFile hair, bool mapped, string documentSource)
        => hair.GamePath.Length == 0 || hair.Preview || hair.Problem is not null || !mapped ? HairSaveTarget.None
            : CanSaveIntoOwner(hair) ? IsDocumentSource(hair, documentSource) ? HairSaveTarget.Owner : HairSaveTarget.None
            : hair.HairMod is not null ? HairSaveTarget.HairMod
            : HairSaveTarget.None;

    /// <summary> Why a hair physics save has nowhere to go (<see cref="HairSave"/> gave none). </summary>
    public static string HairSaveProblem(PhysicsLoadedFile hair, bool mapped, string documentSource)
        => hair.GamePath.Length == 0 || hair.Preview || hair.Problem is not null ? "Read your character again."
            : CanSaveIntoOwner(hair) ? !mapped ? "Its mod doesn't use this file directly, so it can't be saved."
                : !IsDocumentSource(hair, documentSource) ? "Your hair loads another file now. Load it again to save."
                : ""
            : hair.HairMod is null ? "This hair isn't from a mod, so its physics can't be saved."
            : !mapped ? "No option in its mod uses this hair, so it can't be saved."
            : "";

    /// <summary> Whether the hair's mod a save found is the one the popup offered: the same mod folder and model file, whatever the case and slashes. </summary>
    public static bool SameHairMod(PhysicsHairMod offered, PhysicsHairMod now)
        => string.Equals(offered.Directory, now.Directory, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(offered.Model.Replace('/', '\\'), now.Model.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary> The name a slot's own mod gets first: "IE Physics" for the body, "IE Hair Physics" for the hair. </summary>
    public static string DefaultModName(PhysicsSlot slot)
        => slot == PhysicsSlot.Body ? PhysicsBuilderService.ModName : $"IE {Label(slot)} Physics";

    /// <summary> The slot's own-mod name, or with the first number from 2 on that isn't <paramref name="taken"/>. </summary>
    public static string FreeModName(PhysicsSlot slot, Func<string, bool> taken)
    {
        var stem = DefaultModName(slot);
        for (var number = 1; ; number++)
        {
            var name = number == 1 ? stem : $"{stem} ({number})";
            if (!taken(name))
                return name;
        }
    }

    /// <summary>
    /// The slot of a physics file an own mod maps (<paramref name="mappedGamePaths"/>) in another slot
    /// than <paramref name="gamePath"/>'s, or null: each own mod holds one slot's files.
    /// </summary>
    public static PhysicsSlot? HeldSlot(IEnumerable<string> mappedGamePaths, string gamePath)
    {
        var mine = SlotOf(gamePath);
        foreach (var path in mappedGamePaths)
            if (SlotOf(path) is { } slot && slot != mine)
                return slot;
        return null;
    }

    /// <summary>
    /// The areas a file of <paramref name="slot"/> can add. The body file can move any skeleton's bones;
    /// another file only those of its own skeleton, <paramref name="slotBones"/>.
    /// </summary>
    public static IReadOnlyList<PhysicsAreaKind> Addable(PhybFile file, PhysicsSlot slot, PhysicsSkeleton skeleton, IReadOnlySet<string> slotBones,
        IReadOnlySet<string> elsewhere)
    {
        var addable = PhysicsTemplates.Addable(file, skeleton, elsewhere);
        return slot == PhysicsSlot.Body
            ? addable
            : addable.Where(kind => PhysicsTemplates.Bones(kind, skeleton).All(bone => slotBones.Contains(bone.Name))).ToList();
    }
}
