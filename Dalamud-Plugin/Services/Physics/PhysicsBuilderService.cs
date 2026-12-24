using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Previews;
using InstantEdit.Services.Skeletons;

namespace InstantEdit.Services.Physics;

/// <summary>
/// What a file the character's collection loads is, for display. <paramref name="Mod"/> is the folder of
/// the builder's mod it comes from, when <paramref name="Mine"/>; <paramref name="Owner"/> the folder of
/// any mod it lies in. <paramref name="Problem"/> says why it can't be read, and <paramref name="ManagedHair"/>
/// marks a hair whose skeleton the hair export made, so exporting it again writes this file. <paramref name="HairMod"/> is the
/// mod the drawn hair model comes from, for the hair's file only.
/// </summary>
internal sealed record PhysicsLoadedFile(string GamePath, string ResolvedPath, string Label, bool Mine, bool Preview, string Mod = "",
    PhysicsSlot Slot = PhysicsSlot.Body, string Owner = "", string? Problem = null, bool ManagedHair = false, PhysicsHairMod? HairMod = null);

/// <summary> The mod a drawn hair model comes from: its folder, its name and the model's file on disk. </summary>
internal sealed record PhysicsHairMod(string Directory, string Name, string Model);

/// <summary>
/// A mod the physics builder saved: its folder in Penumbra, its identifier, and the highest file number a save wrote into it, which
/// the next save numbers after even once that file is deleted (the game keeps a path's file once loaded). 0 for mods saved before it was kept.
/// </summary>
public sealed class PhysicsSavedMod
{
    public string Directory { get; set; } = "";
    public Guid Identifier { get; set; }
    public int LastNumber { get; set; }
}

/// <summary>
/// A finished save: the mod it went into, anything to report, your other builder mods it turned off and the
/// character as read just before saving. <paramref name="Edit"/> is what the save history row of a re-save into your own mod takes back.
/// </summary>
internal sealed record PhysicsSaveResult(string Directory, IReadOnlyList<string> Warnings, IReadOnlyList<string> TurnedOff, PhysicsTarget? Target = null,
    PhysicsOwnerEdit? Edit = null);

/// <summary>
/// The character the builder works for, and the files its collection loads for it: <paramref name="Files"/> are its
/// five physics files by <see cref="PhysicsSlot"/>, and <paramref name="Moved"/> the bones each of them moves, which
/// another file shouldn't move too.
/// </summary>
internal sealed record PhysicsTarget(PhysicsCharacter Character, Guid CollectionId, string CollectionName, IReadOnlyList<PhysicsLoadedFile> Files,
    PhysicsLoadedFile Skeleton, IReadOnlyList<IReadOnlySet<string>> Moved)
{
    public PhysicsLoadedFile File(PhysicsSlot slot) => Files[(int)slot];
}

/// <summary>
/// Your body as the game draws it, standing in the measuring pose, to fit physics to; what to know
/// about the measuring; and a line saying what shaped it. <see cref="Unshaped"/> is the same body in the
/// rest pose without Customize+, where physics places its shapes; null without a Customize+ profile.
/// <see cref="Plus"/> is that profile's bones. <see cref="Race"/> is the character's gender-race code, and <see cref="Shape"/>
/// the breasts and cheeks APE finds on the same models in the same pose; null when they couldn't be measured.
/// </summary>
internal sealed record PhysicsBodyMeasure(PhysicsBody Body, PhysicsSkeleton Skeleton, ushort Race, IReadOnlyList<string> Warnings, string Note = "",
    PhysicsBody? Unshaped = null, IReadOnlyDictionary<string, PhysicsPlusBone>? Plus = null, PhysicsBodyShape? Shape = null);

/// <summary>
/// The physics builder's game side: finds your character, its skeleton and the physics files its
/// collection loads for its body, face, hair, headgear and top; reads one of them to edit; previews a
/// document through a temporary mod; and saves it into a mod named as you like, enabled above every
/// other in your collection, so it can be changed again any time. Each name is a mod of its own, for
/// one slot's files, so you can keep several and switch between them in Penumbra.
/// In GPose it reads and measures your posed copy, the character you see; previews and saves still
/// redraw your own character, which Penumbra turns into a redraw of the posed copy (and of your
/// character once GPose ends).
/// </summary>
internal sealed class PhysicsBuilderService : IDisposable
{
    /// <summary> The name a save suggests first; later ones get a number. </summary>
    public const string ModName = "IE Physics";
    private const string ModDescription =
        "Physics created with XIV Instant Edit's physics editor. Open the editor to make changes.";

    private const long MaxModelBytes = 256L * 1024 * 1024;

    private readonly PenumbraIpc penumbra;
    private readonly PhysicsModService physicsMods;
    private readonly IDataManager data;
    private readonly IFramework framework;
    private readonly IObjectTable objects;
    private readonly IClientState clientState;
    private readonly ModelSkeletonResolver skeletons;
    private readonly HairSkeletonStore hairSkeletons;
    private readonly PhysicsCustomizePlus customizePlus;
    private readonly IPluginLog log;
    private readonly Configuration config;
    private readonly Action saveConfig;
    private readonly Func<string> cacheRoot;

    public PhysicsBuilderService(IDalamudPluginInterface pi, PenumbraIpc penumbra, PhysicsModService physicsMods, PreviewModWriter previewMods,
        IDataManager data, IFramework framework, IObjectTable objects, IClientState clientState, ModelSkeletonResolver skeletons,
        HairSkeletonStore hairSkeletons, IPluginLog log, Configuration config, Action saveConfig, string configDirectory, Func<string> cacheRoot)
    {
        this.penumbra = penumbra;
        this.physicsMods = physicsMods;
        this.data = data;
        this.framework = framework;
        this.objects = objects;
        this.clientState = clientState;
        this.skeletons = skeletons;
        this.hairSkeletons = hairSkeletons;
        customizePlus = new PhysicsCustomizePlus(pi, log);
        Openings = new BodyOpeningReader(penumbra, skeletons, customizePlus, framework, objects, clientState, data, log);
        this.log = log;
        this.config = config;
        this.saveConfig = saveConfig;
        this.cacheRoot = cacheRoot;
        Preview = new PhysicsPreviewService(penumbra, previewMods, framework, log, configDirectory, cacheRoot);
        if (config.PhysicsModDirectory.Length > 0 && config.PhysicsModIdentifier != Guid.Empty)
        {
            // The one mod from before saves were named.
            if (!config.PhysicsMods.Any(mod => mod.Identifier == config.PhysicsModIdentifier))
                config.PhysicsMods = [..config.PhysicsMods, new PhysicsSavedMod { Directory = config.PhysicsModDirectory, Identifier = config.PhysicsModIdentifier }];
            config.PhysicsModDirectory = string.Empty;
            config.PhysicsModIdentifier = Guid.Empty;
            saveConfig();
        }
    }

    public PhysicsPreviewService Preview { get; }

    /// <summary> The save history a save into another mod, or a re-save into your own, adds its row to; none without it. </summary>
    public Services.History.HistoryLog? History { get; set; }

    /// <summary>Reads a GPose actor's skin openings from its drawn body, for the Timeline's penetration layers.</summary>
    public BodyOpeningReader Openings { get; }

    /// <summary> A physics mod was saved before (it may since have been deleted in Penumbra). </summary>
    public bool HasMod => config.PhysicsMods.Count > 0;

    /// <summary> The folders of the mods the builder saved. </summary>
    public IReadOnlyList<string> ModDirectories => config.PhysicsMods.Select(mod => mod.Directory).ToList();

    /// <summary> The builder saved a mod in this folder. </summary>
    public bool IsMine(string directory) => config.PhysicsMods.Any(mod => string.Equals(mod.Directory, directory, StringComparison.OrdinalIgnoreCase));

    /// <summary> "IE Physics" for the body ("IE Hair Physics" for the hair), or with the first number none of your mods has yet: a name for a new mod. </summary>
    public string FreeModName(PhysicsSlot slot) => PhysicsSlots.FreeModName(slot, IsMine);

    /// <summary> The slot of the physics your mod <paramref name="name"/> holds when that isn't <paramref name="gamePath"/>'s; null for a name that isn't one of yours. Framework thread. </summary>
    public PhysicsSlot? HeldSlot(string name, string gamePath) => IsMine(name) ? HeldSlotIn(penumbra.GetModDirectory(), name, gamePath) : null;

    private PhysicsSlot? HeldSlotIn(string? root, string name, string gamePath)
    {
        if (string.IsNullOrWhiteSpace(root) || !ModPaths.IsSafeModName(name))
            return null;
        try
        {
            return PhysicsSlots.HeldSlot(PhysicsModService.MappedGamePaths(Path.Combine(root, name)), gamePath);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.Debug(e, "Could not read which physics {Name} holds.", name);
            return null;
        }
    }

    /// <summary> The folders of your physics mods that map <paramref name="gamePath"/>, which a save there turns off. Framework thread. </summary>
    public IReadOnlyList<string> ModsMapping(string gamePath)
    {
        var root = penumbra.GetModDirectory();
        if (string.IsNullOrWhiteSpace(root))
            return [];
        return ModDirectories.Where(directory => ModPaths.IsSafeModName(directory) && ModMetadata.ModMapsGamePath(Path.Combine(root, directory), gamePath))
            .ToList();
    }

    /// <summary> You're in GPose, where only posed characters can be made to walk or run. </summary>
    public bool Posing => clientState.IsGPosing;

    /// <summary> The posed copy of your character in GPose, or null outside GPose and when there's none. Framework thread only. </summary>
    public ushort? PosedActor()
    {
        if (!clientState.IsGPosing || objects.LocalPlayer is not ICharacter player || player.Address == 0)
            return null;
        var shown = PhysicsLiveReader.Shown(objects, player, posing: true);
        return shown.ObjectIndex >= Actors.YourCopy.First ? shown.ObjectIndex : null;
    }

    /// <summary>
    /// Reads the pose of the character the builder shows (your posed copy in GPose, else your
    /// character) into <paramref name="pose"/>, face, hair and gear bones included, since a physics
    /// file may name those; false when it can't be read. Framework thread only.
    /// </summary>
    public bool ReadShownPose(Animations.Preview.ActorPose pose)
    {
        if (objects.LocalPlayer is not ICharacter player || player.Address == 0)
            return false;
        var shown = PhysicsLiveReader.Shown(objects, player, clientState.IsGPosing);
        return shown.Address != 0 && pose.Read(shown.Address, allPartials: true);
    }

    private (ushort Actor, long Until, IReadOnlyDictionary<string, PhysicsPlusBone>? Bones) shownPlus;

    /// <summary> The Customize+ profile of the character the builder shows, read again each second; null without one. Framework thread only. </summary>
    public IReadOnlyDictionary<string, PhysicsPlusBone>? ShownPlus()
    {
        if (objects.LocalPlayer is not ICharacter player || player.Address == 0)
            return null;
        var actor = PhysicsLiveReader.Shown(objects, player, clientState.IsGPosing).ObjectIndex;
        var now = Environment.TickCount64;
        if (shownPlus.Actor != actor || now >= shownPlus.Until)
            shownPlus = (actor, now + 1000, customizePlus.Read(actor, out _, out _));
        return shownPlus.Bones;
    }

    /// <summary>
    /// Reads your character, its skeleton and the physics files it loads: each slot's game path from
    /// Penumbra's resource tree of the character drawn for you, what it is, and the bones it moves.
    /// The body's falls back to the race's body physics as your collection resolves it; a file the tree
    /// doesn't list yet keeps the game path <paramref name="previous"/> found for the same file.
    /// </summary>
    public async Task<PhysicsTarget> FindAsync(PhysicsTarget? previous = null)
    {
        var (character, problem) = await framework.RunOnFrameworkThread(() => PhysicsLiveReader.ReadLocalPlayer(objects, clientState.IsGPosing))
            .ConfigureAwait(false);
        if (character is null)
            throw new IOException(problem ?? "Couldn't read your character.");
        var collection = await penumbra.GetCollectionTargetAsync(character.ObjectIndex).ConfigureAwait(false)
            ?? throw new IOException("Your character's Penumbra collection is unavailable.");
        var tree = await penumbra.GetResourcePathsAsync((ushort)character.ShownObjectIndex).ConfigureAwait(false);
        // Right after a redraw the tree lists no physics file for about half a second: a file read before keeps its game path.
        string? GamePathOf(PhysicsSlot slot) => PhysicsSlots.GamePath(slot, character.PhysicsFiles[(int)slot], tree) ??
                                                PhysicsSlots.PreviousGamePath(slot, character.PhysicsFiles[(int)slot], previous);
        if (Enum.GetValues<PhysicsSlot>().Any(slot => slot != PhysicsSlot.Body && character.PhysicsFiles[(int)slot].Length > 0 && GamePathOf(slot) is null))
        {
            await Task.Delay(1000).ConfigureAwait(false);
            tree = await penumbra.GetResourcePathsAsync((ushort)character.ShownObjectIndex).ConfigureAwait(false);
        }
        var bodyPath = PhysicsSlots.GamePath(PhysicsSlot.Body, character.PhysicsFiles[0], tree) ?? PhysicsPaths.BodyPhysics(character.Race);
        var skeletonPath = PhysicsPaths.BodySkeleton(character.Race);
        var resolved = await penumbra.ResolveCollectionPathsAsync(collection.Id, [bodyPath, skeletonPath]).ConfigureAwait(false);
        await FollowModsAsync(lookAgain: false).ConfigureAwait(false);

        var files = new List<PhysicsLoadedFile>(PhysicsSlots.Count);
        var moved = new List<IReadOnlySet<string>>(PhysicsSlots.Count);
        foreach (var slot in Enum.GetValues<PhysicsSlot>())
        {
            var handle = character.PhysicsFiles[(int)slot];
            PhysicsLoadedFile file;
            if (slot == PhysicsSlot.Body)
                file = await DescribeAsync(bodyPath, resolved[0], PhysicsPaths.BodyPhysics).ConfigureAwait(false);
            else if (handle.Length == 0)
                file = new PhysicsLoadedFile("", "", "no physics file", false, false);
            else if (GamePathOf(slot) is not { } gamePath)
            {
                var actual = ActualPath(handle, tree);
                file = new PhysicsLoadedFile("", actual, Path.GetFileName(actual), false, false, Problem: "Penumbra doesn't list this file yet.");
            }
            else
                file = await DescribeAsync(gamePath, ActualPath(handle, tree), _ => string.Empty).ConfigureAwait(false);
            file = file with { Slot = slot };
            var bones = (IReadOnlySet<string>)new HashSet<string>(StringComparer.Ordinal);
            // A file on disk moves its bones even while its game path isn't known.
            if (file.GamePath.Length > 0 || Path.IsPathFullyQualified(file.ResolvedPath))
            {
                try
                {
                    bones = PhysicsTemplates.Moved(await ReadLoadedAsync(file).ConfigureAwait(false));
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                {
                    log.Warning(e, $"The physics file {file.ResolvedPath} can't be read.");
                    file = file with { Problem = e.Message };
                }
            }
            files.Add(file);
            moved.Add(bones);
        }
        if (files[(int)PhysicsSlot.Hair] is { GamePath.Length: > 0 } hair && ManagedHair(hair))
            files[(int)PhysicsSlot.Hair] = hair with { ManagedHair = true };
        if (files[(int)PhysicsSlot.Hair] is { GamePath.Length: > 0 } drawnHair)
            files[(int)PhysicsSlot.Hair] = drawnHair with { HairMod = await HairModAsync(tree).ConfigureAwait(false) };
        return new PhysicsTarget(character, collection.Id, collection.Name, files,
            await DescribeAsync(skeletonPath, resolved[1], PhysicsPaths.BodySkeleton).ConfigureAwait(false), moved);
    }

    /// <summary> The file behind a physics handle: the tree's path on disk for it, else the handle's own name. </summary>
    private static string ActualPath(string handle, IReadOnlyDictionary<string, HashSet<string>>? tree)
    {
        var normalized = Painter.PainterVisibility.NormalizePath(handle);
        if (tree?.Keys.Order(StringComparer.Ordinal).FirstOrDefault(key => Painter.PainterVisibility.NormalizePath(key) == normalized) is { } listed)
            return listed;
        // Penumbra marks some files it redirects with a prefix between two '|'.
        return handle.StartsWith('|') && handle.IndexOf('|', 1) is var end and > 0 ? handle[(end + 1)..] : handle;
    }

    /// <summary> The mod the drawn hair model comes from (<see cref="PhysicsSlots.HairModel"/>), or null for the game's hair or a builder mod's. </summary>
    private async Task<PhysicsHairMod?> HairModAsync(IReadOnlyDictionary<string, HashSet<string>>? tree)
    {
        if (PhysicsSlots.HairModel(tree) is not { } model || await physicsMods.ModOfFileAsync(model).ConfigureAwait(false) is not { } mod ||
            IsMine(mod.Directory))
            return null;
        return new PhysicsHairMod(mod.Directory, mod.Name, model);
    }

    /// <summary> Whether the hair export made this hair's skeleton (<see cref="PhysicsSlots.ManagedHair"/>). </summary>
    private bool ManagedHair(PhysicsLoadedFile hair)
    {
        if (!hair.Mine && hair.Owner.Length == 0)
            return false;
        try
        {
            return PhysicsSlots.ManagedHair(hairSkeletons.Load(), hair.Owner, hair.Mine, hair.GamePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Debug(e, "The hair skeleton records can't be read.");
            return false;
        }
    }

    private async Task<PhysicsLoadedFile> DescribeAsync(string gamePath, string? resolved, Func<ushort, string> racePath)
    {
        if (string.IsNullOrWhiteSpace(resolved) || !Path.IsPathFullyQualified(resolved))
            return new PhysicsLoadedFile(gamePath, string.IsNullOrWhiteSpace(resolved) ? gamePath : resolved,
                PhysicsPaths.GameFileLabel(gamePath, resolved, racePath), false, false);
        if (IsPreviewFile(resolved))
            return new PhysicsLoadedFile(gamePath, resolved, "the preview", false, true);
        var mod = await physicsMods.ModOfFileAsync(resolved).ConfigureAwait(false);
        if (mod is { } found && IsMine(found.Directory))
            return new PhysicsLoadedFile(gamePath, resolved, found.Name, true, false, found.Directory, Owner: found.Directory);
        return new PhysicsLoadedFile(gamePath, resolved, mod?.Name ?? Path.GetFileName(resolved), false, false, Owner: mod?.Directory ?? "");
    }

    /// <summary> A loaded file as the character's collection loads it: a mod's from disk, a game file (or the one a file swap names) from the game. </summary>
    private async Task<PhybFile> ReadLoadedAsync(PhysicsLoadedFile file)
    {
        if (Path.IsPathFullyQualified(file.ResolvedPath))
            return await ReadFileAsync(file.ResolvedPath).ConfigureAwait(false);
        var path = PathRules.NormalizeGamePath(file.ResolvedPath);
        var bytes = await Task.Run(() => data.GetFile(path)?.Data).ConfigureAwait(false)
            ?? throw new FileNotFoundException($"The game has no physics file at {path}.");
        return PhybFile.Parse(bytes);
    }

    private static bool IsPreviewFile(string path)
        => path.Replace('\\', '/').Contains($"/{PhysicsPreviewService.CacheFolder}/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A new document from one of the character's physics files: what its collection loads now, or with
    /// <see cref="PhysicsSourceKind.Vanilla"/> the game's own file at the same game path.
    /// </summary>
    public async Task<PhysicsDocument> LoadAsync(PhysicsTarget target, PhysicsSlot slot, PhysicsSourceKind kind = PhysicsSourceKind.Loaded)
    {
        var race = target.Character.Race;
        var loaded = target.File(slot);
        var gamePath = loaded.GamePath;
        if (gamePath.Length == 0 || kind != PhysicsSourceKind.Vanilla && loaded.Problem is not null)
            throw new IOException(loaded.Problem ?? "This slot has no physics file.");
        if (kind == PhysicsSourceKind.Vanilla)
        {
            var bytes = await Task.Run(() => data.GetFile(gamePath)?.Data).ConfigureAwait(false)
                ?? throw new FileNotFoundException($"The game has no physics file at {gamePath}.");
            return new PhysicsDocument(PhybFile.Parse(bytes), new PhysicsSource(kind, "The game's own file", gamePath), race, slot, gamePath);
        }
        if (loaded.Preview)
            throw new InvalidOperationException("Preview is active. Stop it before loading from your mods.");
        if (!Path.IsPathFullyQualified(loaded.ResolvedPath))
        {
            // A game file: the slot's own, or the one a file swap names.
            var swapped = PathRules.NormalizeGamePath(loaded.ResolvedPath);
            var bytes = await Task.Run(() => data.GetFile(swapped)?.Data).ConfigureAwait(false)
                ?? throw new FileNotFoundException($"The game has no physics file at {swapped}.");
            var label = loaded.Label;
            return new PhysicsDocument(PhybFile.Parse(bytes), new PhysicsSource(kind, char.ToUpperInvariant(label[0]) + label[1..], swapped), race,
                slot, gamePath);
        }
        // One of your own mods: saving suggests its name, so the changes go back into it.
        return new PhysicsDocument(await ReadFileAsync(loaded.ResolvedPath).ConfigureAwait(false),
            new PhysicsSource(loaded.Mine ? PhysicsSourceKind.Mine : kind, loaded.Label, loaded.ResolvedPath, loaded.Mod), race, slot, gamePath);
    }

    /// <summary>
    /// A new document from the slot the preview shows: reads the character again, ends the preview and loads the file behind it. Returns
    /// the character as read, without the preview.
    /// </summary>
    public async Task<(PhysicsTarget Target, PhysicsDocument Document)> ReloadAsync(PhysicsTarget target, PhysicsSlot slot, PhysicsSourceKind kind,
        CancellationToken token)
    {
        target = await FindAsync(target).ConfigureAwait(false);
        await StopPreviewAsync(target).ConfigureAwait(false);
        if (target.File(slot) is { Preview: true } shown)
        {
            var file = await UnpreviewedAsync(target, slot, shown.GamePath, token).ConfigureAwait(false) with { HairMod = shown.HairMod };
            file = file with { ManagedHair = slot == PhysicsSlot.Hair && ManagedHair(file) };
            target = target with { Files = [.. target.Files.Select(other => other.Slot == slot ? file : other)] };
        }
        return (target, await LoadAsync(target, slot, kind).ConfigureAwait(false));
    }

    private readonly Dictionary<ushort, PhybFile?> gameFiles = [];

    /// <summary>
    /// The game's own body physics for a race, which areas such as the skirt or tail are copied from;
    /// null when the game has none or it can't be read. Read once per race.
    /// </summary>
    public PhybFile? GameFile(ushort race)
    {
        lock (gameFiles)
        {
            if (gameFiles.TryGetValue(race, out var cached))
                return cached;
            PhybFile? file = null;
            try
            {
                if (data.GetFile(PhysicsPaths.BodyPhysics(race))?.Data is { } bytes)
                    file = PhybFile.Parse(bytes);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException)
            {
                log.Warning(e, $"The game's body physics for c{race:D4} can't be read.");
            }
            return gameFiles[race] = file;
        }
    }

    /// <summary> Reads and parses a physics file from disk. </summary>
    public static async Task<PhybFile> ReadFileAsync(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException($"{Path.GetFileName(path)} doesn't exist.");
        if (info.Length > PhybFile.MaxFileBytes)
            throw new InvalidDataException($"{Path.GetFileName(path)} is too large for a physics file.");
        var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        return PhybFile.Parse(bytes);
    }

    /// <summary>
    /// The file to preview or save, refused when the document has errors, was made for another race or
    /// is for a file the character no longer loads. Call it on the thread that edits the document; the
    /// tasks below only get the bytes.
    /// </summary>
    public static byte[] Prepare(PhysicsDocument document, PhysicsTarget target)
    {
        CheckLoaded(document, target);
        var errors = PhysicsValidation.Check(document.Output(), target.Character.Skeleton).Where(issue => issue.Level == PhysicsIssueLevel.Error).ToList();
        if (errors.Count > 0)
            throw new InvalidDataException(errors.Count == 1 ? $"Fix this first: {errors[0].Text}" : $"Fix {errors.Count} problems first, including: {errors[0].Text}");
        return document.OutputBytes();
    }

    /// <summary>
    /// Refuses a document made for another race, or for a file the character no longer loads. It reads only
    /// what a document never changes, so any thread may call it.
    /// </summary>
    public static void CheckLoaded(PhysicsDocument document, PhysicsTarget target)
    {
        if (document.Race != target.Character.Race)
            throw new InvalidOperationException($"This physics file is for c{document.Race:D4}, but your character is now c{target.Character.Race:D4}.");
        if (!string.Equals(PathRules.NormalizeGamePath(target.File(document.Slot).GamePath), PathRules.NormalizeGamePath(document.GamePath),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Your character no longer loads this file.");
    }

    /// <summary> Shows a prepared file as <paramref name="gamePath"/> on your character. Returns a warning, or null. </summary>
    public Task<string?> PreviewAsync(PhysicsTarget target, string gamePath, byte[] bytes, CancellationToken token)
        => Preview.ShowAsync(target.Character.ObjectIndex, gamePath, bytes, token);

    public Task StopPreviewAsync(PhysicsTarget? target) => Preview.StopAsync(target?.Character.ObjectIndex);

    /// <summary>
    /// Saves a prepared file of <paramref name="document"/> at its game path into the mod called
    /// <paramref name="name"/>: one the builder saved before gets the new file, any other name makes a
    /// new mod (a name another mod has, or one of yours holding another slot's physics, is refused).
    /// Turns your other builder mods for the same game path off in your collection, since they replace
    /// the same file at the same priority, ends the preview and redraws your character. Reads your
    /// character again first, and writes nothing when it no longer loads the document's file.
    /// A save into your mod that replaced its file adds a save history row (<see cref="PhysicsModService.ResaveEdit"/>) whose undo
    /// brings that version back from the copy kept in the cache; your other mods it turned off stay off. A new mod gets no row.
    /// </summary>
    public async Task<PhysicsSaveResult> SaveAsync(PhysicsTarget target, PhysicsDocument document, byte[] bytes, string name, CancellationToken token)
    {
        name = name.Trim();
        if (!ModPaths.IsSafeNewModName(name))
            throw new InvalidDataException($"\"{name}\" isn't a valid mod name.");
        // The character may have changed its hair or gear since it was read: saves go by what it loads now,
        // from Penumbra's tree alone (no previous reading), so a swap inside the tree's lag can't reuse an old path.
        target = await FindAsync().ConfigureAwait(false);
        CheckLoaded(document, target);
        await FollowModsAsync(lookAgain: true).ConfigureAwait(false);
        var gamePath = document.GamePath;
        var slot = PhysicsSlots.Label(document.Slot).ToLowerInvariant();
        if (IsMine(name) && HeldSlotIn(await framework.RunOnFrameworkThread(penumbra.GetModDirectory).ConfigureAwait(false), name, gamePath) is { } held)
            throw new InvalidDataException($"{name} already contains your {PhysicsSlots.Label(held).ToLowerInvariant()} physics. Choose another name.");
        var known = config.PhysicsMods.FirstOrDefault(mod => string.Equals(mod.Directory, name, StringComparison.OrdinalIgnoreCase));
        // Numbers climb past the highest this mod ever used, also when that file has since been deleted.
        var saved = await physicsMods.SavePhysicsModAsync(known?.Directory, known?.Identifier ?? Guid.Empty, name, ModDescription,
            gamePath, bytes, target.Character.ObjectIndex, token, KeepReplaced, known?.LastNumber ?? 0).ConfigureAwait(false);
        // The files are written: the row goes in before anything later can fail.
        var edit = PhysicsModService.ResaveEdit(saved, gamePath);
        if (edit != null)
            await AddHistoryAsync(edit, saved.Directory).ConfigureAwait(false);
        var number = PhysicsModService.FileNumber(ModFileKind.Physics, saved.RelativePath);
        var others = await framework.RunOnFrameworkThread(() =>
        {
            var mods = config.PhysicsMods.Where(mod => !string.Equals(mod.Directory, saved.Directory, StringComparison.OrdinalIgnoreCase) &&
                                                       mod.Identifier != saved.Identifier).ToList();
            var rest = mods.Select(mod => mod.Directory).ToList();
            mods.Add(new PhysicsSavedMod { Directory = saved.Directory, Identifier = saved.Identifier, LastNumber = number });
            config.PhysicsMods = mods;
            saveConfig();
            return rest;
        }).ConfigureAwait(false);
        var warnings = saved.Warnings.ToList();
        // The file is saved by now: a problem turning the others off is reported, and the preview
        // still ends so your character shows the saved mod.
        IReadOnlyList<string> turnedOff = [];
        try
        {
            turnedOff = await physicsMods.TurnOffPhysicsModsAsync(others, target.Character.ObjectIndex, gamePath).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or Dalamud.Plugin.Ipc.Exceptions.IpcError)
        {
            warnings.Add($"Your other {slot} physics mods are still enabled: {e.Message}");
        }
        try { await Preview.StopAsync(redrawObject: null).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            warnings.Add($"The preview is still active: {e.Message}");
        }
        if (await penumbra.RedrawObjectAsync(target.Character.ObjectIndex).ConfigureAwait(false) is { } redraw)
            warnings.Add(redraw);
        log.Information($"Saved {slot} physics for {gamePath} into {saved.Directory} ({saved.RelativePath}).");
        return new PhysicsSaveResult(saved.Directory, warnings, turnedOff, target, edit);
    }

    /// <summary>
    /// Copies the file a save into your own mod replaces into the cache's backup folder by its content (<see cref="Studio.Services.Backups.ModBackupStore.StoreCopy"/>),
    /// so the save's history row can bring it back. Null when it can't: the save goes ahead without a row.
    /// </summary>
    private ModFileBackup? KeepReplaced(string path)
    {
        try
        {
            if (Studio.Services.Backups.BackupFolder.TryResolve(cacheRoot, out var problem) is not { } root)
            {
                log.Warning($"The physics save gets no history row: {problem}");
                return null;
            }
            var hash = Studio.Services.Backups.ModBackupStore.StoreCopy(root, File.ReadAllBytes(path));
            return new ModFileBackup(hash, Path.Combine(root, Studio.Services.Backups.ModBackupStore.FolderName, hash));
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not keep a copy of {Path}, so the physics save gets no history row.", path);
            return null;
        }
    }

    /// <summary> The cache's backup folder as it is now, where a re-save's copy is looked for first; null when the cache can't be used. </summary>
    private string? CurrentBackupFolder()
    {
        try
        {
            return Studio.Services.Backups.BackupFolder.TryResolve(cacheRoot, out _) is { } root
                ? Path.Combine(root, Studio.Services.Backups.ModBackupStore.FolderName)
                : null;
        }
        catch (Exception e)
        {
            // The copy's recorded path is looked at still.
            log.Debug(e, "The cache folder can't be used to find the physics backup.");
            return null;
        }
    }

    /// <summary>
    /// Whether the mod a loaded file comes from still maps it at its game path in some option, so a save can go into it
    /// (<see cref="PhysicsSlots.CanSaveIntoOwner"/> first). Framework thread.
    /// </summary>
    public bool OwnerMaps(PhysicsLoadedFile file)
    {
        var root = penumbra.GetModDirectory();
        if (!PhysicsSlots.CanSaveIntoOwner(file) || string.IsNullOrWhiteSpace(root) || !ModPaths.IsSafeModName(file.Owner))
            return false;
        try
        {
            var folder = Path.Combine(Path.GetFullPath(root), file.Owner);
            var path = Path.GetFullPath(file.ResolvedPath);
            return ModPaths.IsPathWithin(path, folder) &&
                   PhysicsModService.OwnerMaps(folder, file.GamePath, Path.GetRelativePath(folder, path).Replace('\\', '/'));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.Debug(e, "Could not read which files {Owner} maps.", file.Owner);
            return false;
        }
    }

    /// <summary>
    /// Saves a prepared file of <paramref name="document"/> into the mod the character's file comes from, in place of that file in
    /// every option using it (<see cref="PhysicsModService.WriteIntoOwner"/>), ends the preview and redraws your character. Reads
    /// your character again first, and writes nothing when it no longer loads the document's file, loads it from another file or mod
    /// than <paramref name="offered"/> (what the save popup named), or the mod no longer maps it.
    /// The result's directory is that mod; the edit is what <see cref="UndoOwnerAsync"/> puts back.
    /// </summary>
    public async Task<(PhysicsSaveResult Result, PhysicsOwnerEdit Edit)> SaveIntoOwnerAsync(PhysicsTarget target, PhysicsDocument document, byte[] bytes,
        PhysicsLoadedFile offered, CancellationToken token)
    {
        target = await FindAsync().ConfigureAwait(false);
        CheckLoaded(document, target);
        var file = target.File(document.Slot);
        var stopped = false;
        PhysicsOwnerEdit edit;
        IReadOnlyList<string> saved;
        try
        {
            if (file.Preview)
            {
                // Your character draws the preview: without it, your collection loads the mod's file for the game path.
                await Preview.StopAsync(redrawObject: null).ConfigureAwait(false);
                stopped = true;
                file = await UnpreviewedAsync(target, document.Slot, document.GamePath, token).ConfigureAwait(false);
            }
            // Only into the mod and file the popup named: another option or mod above it may load something else now.
            if (!PhysicsSlots.CanSaveIntoOwner(file) || !PhysicsSlots.SameOwnerFile(offered, file))
                throw new InvalidOperationException("This mod changed. Read your character again.");
            (edit, saved) = await physicsMods.SaveIntoOwnerAsync(file.Owner, document.GamePath, file.ResolvedPath, bytes, token)
                .ConfigureAwait(false);
        }
        catch when (stopped)
        {
            await RedrawAfterPreviewAsync(target).ConfigureAwait(false);
            throw;
        }
        await AddHistoryAsync(edit, offered.Label).ConfigureAwait(false);
        var warnings = saved.ToList();
        await FinishOwnerSaveAsync(target, warnings).ConfigureAwait(false);
        log.Information($"Saved {PhysicsSlots.Label(document.Slot).ToLowerInvariant()} physics for {edit.GamePath} into {edit.ModDirectory} " +
                        $"({edit.OldRelative} to {edit.NewRelative}).");
        return (new PhysicsSaveResult(edit.ModDirectory, warnings, [], target), edit);
    }

    /// <summary>
    /// Saves a prepared hair file of <paramref name="document"/> into the mod the drawn hair model comes from, mapped in every option that
    /// maps the model (<see cref="PhysicsModService.WriteIntoHairMod"/>), for hair whose physics is the game's or one of your builder
    /// mods'. Turns your builder mods for the same game path off, since they sit above it, ends the preview and redraws your character.
    /// Reads your character again first, and writes nothing when the hair's physics now comes from another mod or its model from
    /// another mod or file than <paramref name="offered"/> (what the save popup named). <see cref="UndoOwnerAsync"/> takes it back.
    /// </summary>
    public async Task<(PhysicsSaveResult Result, PhysicsOwnerEdit Edit)> SaveIntoHairModAsync(PhysicsTarget target, PhysicsDocument document, byte[] bytes,
        PhysicsLoadedFile offered, CancellationToken token)
    {
        if (document.Slot != PhysicsSlot.Hair || offered.HairMod is not { } wanted)
            throw new InvalidOperationException("This mod changed. Read your character again.");
        target = await FindAsync().ConfigureAwait(false);
        CheckLoaded(document, target);
        await FollowModsAsync(lookAgain: true).ConfigureAwait(false);
        var file = target.File(PhysicsSlot.Hair);
        var stopped = false;
        PhysicsOwnerEdit edit;
        IReadOnlyList<string> saved;
        try
        {
            if (file.Preview)
            {
                await Preview.StopAsync(redrawObject: null).ConfigureAwait(false);
                stopped = true;
                file = await UnpreviewedAsync(target, document.Slot, document.GamePath, token).ConfigureAwait(false) with { HairMod = file.HairMod };
            }
            // The writer checks the mod still maps the model.
            if (PhysicsSlots.HairSave(file, mapped: true, documentSource: "") != HairSaveTarget.HairMod || !PhysicsSlots.SameHairMod(wanted, file.HairMod!))
                throw new InvalidOperationException("This mod changed. Read your character again.");
            (edit, saved) = await physicsMods.SaveIntoHairModAsync(wanted.Directory, document.GamePath, file.HairMod!.Model, bytes, token)
                .ConfigureAwait(false);
        }
        catch when (stopped)
        {
            await RedrawAfterPreviewAsync(target).ConfigureAwait(false);
            throw;
        }
        await AddHistoryAsync(edit, wanted.Name).ConfigureAwait(false);
        var warnings = saved.ToList();
        IReadOnlyList<string> turnedOff = [];
        try
        {
            turnedOff = await physicsMods.TurnOffPhysicsModsAsync(ModDirectories, target.Character.ObjectIndex, document.GamePath).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or Dalamud.Plugin.Ipc.Exceptions.IpcError)
        {
            warnings.Add($"Your other hair physics mods are still enabled: {e.Message}");
        }
        await FinishOwnerSaveAsync(target, warnings).ConfigureAwait(false);
        log.Information($"Saved hair physics for {edit.GamePath} into {edit.ModDirectory} ({edit.NewRelative}).");
        return (new PhysicsSaveResult(edit.ModDirectory, warnings, turnedOff, target), edit);
    }

    /// <summary>
    /// A slot's file as your collection loads it once the preview is gone. Retried because Penumbra may still resolve to the
    /// removed preview for a moment, as it lags after adding one.
    /// </summary>
    private async Task<PhysicsLoadedFile> UnpreviewedAsync(PhysicsTarget target, PhysicsSlot slot, string gamePath, CancellationToken token)
    {
        string? resolved = null;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            resolved = (await penumbra.ResolveCollectionPathsAsync(target.CollectionId, [gamePath]).ConfigureAwait(false))[0];
            if (resolved is null || !IsPreviewFile(resolved))
                break;
            await Task.Delay(100, token).ConfigureAwait(false);
        }
        if (resolved is not null && IsPreviewFile(resolved))
            throw new InvalidOperationException("This mod changed. Read your character again.");
        return await DescribeAsync(gamePath, resolved, _ => string.Empty).ConfigureAwait(false) with { Slot = slot };
    }

    /// <summary> The preview is gone, so your character is redrawn without it even though nothing was saved. </summary>
    private async Task RedrawAfterPreviewAsync(PhysicsTarget target)
    {
        try { await penumbra.RedrawObjectAsync(target.Character.ObjectIndex).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or InvalidOperationException or Dalamud.Plugin.Ipc.Exceptions.IpcError)
        {
            log.Warning(e, "Could not redraw your character after the preview ended.");
        }
    }

    /// <summary> Ends the preview and redraws your character after an into-mod save, adding any problem to <paramref name="warnings"/>. </summary>
    private async Task FinishOwnerSaveAsync(PhysicsTarget target, List<string> warnings)
    {
        try { await Preview.StopAsync(redrawObject: null).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            warnings.Add($"The preview is still active: {e.Message}");
        }
        if (await penumbra.RedrawObjectAsync(target.Character.ObjectIndex).ConfigureAwait(false) is { } redraw)
            warnings.Add(redraw);
    }

    /// <summary>
    /// Whether the mod the hair model comes from still maps the model in some option, so a save can add the physics there
    /// (<see cref="PhysicsModService.WriteIntoHairMod"/>). Framework thread.
    /// </summary>
    public bool HairModMaps(PhysicsLoadedFile file)
    {
        var root = penumbra.GetModDirectory();
        if (file.HairMod is not { } mod || string.IsNullOrWhiteSpace(root) || !ModPaths.IsSafeModName(mod.Directory))
            return false;
        try
        {
            var folder = Path.Combine(Path.GetFullPath(root), mod.Directory);
            var model = Path.GetFullPath(mod.Model);
            return ModPaths.IsPathWithin(model, folder) &&
                   PhysicsModService.HairMaps(folder, Path.GetRelativePath(folder, model));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.Debug(e, "Could not read which options of {Mod} use the hair.", mod.Directory);
            return false;
        }
    }

    /// <summary> The file an into-mod save wrote, on disk. Framework thread. </summary>
    public string OwnerFile(PhysicsOwnerEdit edit)
        => penumbra.GetModDirectory() is { Length: > 0 } root
            ? Path.Combine(root, edit.ModDirectory, edit.NewRelative.Replace('/', Path.DirectorySeparatorChar))
            : edit.NewRelative;

    /// <summary>
    /// Ends the preview, points the mod of an into-mod save back at its old file and redraws your character. Returns a warning, or null.
    /// The save's history row is marked undone.
    /// </summary>
    public async Task<string?> UndoOwnerAsync(PhysicsTarget target, PhysicsOwnerEdit edit)
    {
        var warnings = await UndoOwnerAsync(target.Character.ObjectIndex, edit).ConfigureAwait(false);
        // The redraw ends on the game thread: the log's write doesn't belong there.
        await FrameworkThread.LeaveFrameworkThread();
        MarkHistoryUndone(edit);
        return warnings.Count == 0 ? null : string.Join(" ", warnings);
    }

    /// <summary>
    /// The save history's undo of an into-mod save, or of a re-save into your own mod: as the window's Undo, redrawing your character
    /// (object 0, which Penumbra turns into the posed copy in GPose). The history marks its row itself. Returns the warnings.
    /// </summary>
    public Task<IReadOnlyList<string>> UndoOwnerFromHistoryAsync(PhysicsOwnerEdit edit) => UndoOwnerAsync(0, edit);

    /// <summary> Why <see cref="UndoOwnerFromHistoryAsync"/> would refuse now, or null. Writes nothing. </summary>
    public Task<string?> UndoOwnerRefusalAsync(PhysicsOwnerEdit edit) => physicsMods.UndoOwnerRefusalAsync(edit);

    /// <summary> Adds a save into another mod, or a re-save into your own, to the save history once its files are written. A history fault never fails the save. </summary>
    private async Task AddHistoryAsync(PhysicsOwnerEdit edit, string modName)
    {
        if (History is not { } history)
            return;
        try
        {
            var root = await framework.RunOnFrameworkThread(penumbra.GetModDirectory).ConfigureAwait(false);
            await FrameworkThread.LeaveFrameworkThread();
            if (string.IsNullOrWhiteSpace(root))
                return;
            root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            history.Add(Services.History.HistoryEntries.Physics(edit, root, modName, Services.History.HistoryImport.HashFile, DateTimeOffset.UtcNow));
        }
        catch (Exception e)
        {
            // The files are written by now: whatever went wrong here, the save stands.
            log.Warning(e, "Could not add the physics save to the save history.");
        }
    }

    /// <summary> The window's own Undo took the save back: its history row is undone too. A history fault never fails the undo. </summary>
    private void MarkHistoryUndone(PhysicsOwnerEdit edit)
    {
        if (History is not { } history)
            return;
        try { Services.History.HistoryUndoers.MarkPhysicsUndone(history, edit, DateTimeOffset.UtcNow); }
        catch (Exception e)
        {
            log.Warning(e, "Could not mark the physics save undone in the save history.");
        }
    }

    private async Task<IReadOnlyList<string>> UndoOwnerAsync(int objectIndex, PhysicsOwnerEdit edit)
    {
        var warnings = new List<string>();
        // As a save does: your character then shows the mod with its old file, not the preview.
        var previewed = Preview.Active;
        try { await Preview.StopAsync(redrawObject: null).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            warnings.Add($"The preview is still active: {e.Message}");
        }
        try
        {
            // The preview's stop may end on the game thread; making sure of the cache folder touches the disk.
            await FrameworkThread.LeaveFrameworkThread();
            warnings.AddRange(await physicsMods.UndoOwnerAsync(edit, edit.OldHash is null ? null : CurrentBackupFolder()).ConfigureAwait(false));
        }
        catch when (previewed)
        {
            // The preview is gone, so your character is redrawn without it even though nothing changed.
            try { await penumbra.RedrawObjectAsync(objectIndex).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or InvalidOperationException or Dalamud.Plugin.Ipc.Exceptions.IpcError)
            {
                log.Warning(e, "Could not redraw your character after the preview ended.");
            }
            throw;
        }
        if (await penumbra.RedrawObjectAsync(objectIndex).ConfigureAwait(false) is { } redraw)
            warnings.Add(redraw);
        log.Information($"Put {edit.OldRelative} back for {edit.GamePath} in {edit.ModDirectory}.");
        return warnings;
    }

    /// <summary>
    /// Measures your body as the game draws it: the models of your body, hands, legs and feet, read
    /// from the files your collection loads and reshaped for your race, standing in the skeleton's rest
    /// pose with your Customize+ profile and bust size (<see cref="PhysicsPose"/>). Your animation,
    /// physics and posing tools don't count, so measuring again gives the same body. Gear covering a
    /// slot is measured as it is, with a warning, since the fit is for bare skin. Accessory models weighted
    /// to a body area's bones are measured too, for that area only, like a member a body mod puts on a ring.
    /// Where the pose shapes both sides alike, each side's skin counts on both (<see cref="PhysicsBody.Symmetric"/>);
    /// a warning names the bones it shapes differently.
    /// </summary>
    public async Task<PhysicsBodyMeasure> MeasureBodyAsync(CancellationToken token)
    {
        var (capture, models, deformers, skeleton, rest, pose, plus, _, warnings, _) = await ReadMeasureAsync(face: false, token).ConfigureAwait(false);
        var look = capture.Customize;
        // Both sides measure alike where they're shaped alike, as one physics file fits both.
        IReadOnlyList<string> uneven = [];
        var measured = await Task.Run(() => PhysicsBody.Measure(models, rest, pose).Symmetric(rest, out uneven), token).ConfigureAwait(false);
        if (measured.MissingBones > 0)
            warnings.Add($"Your skeleton is missing {measured.MissingBones} bones used by your body models, so that skin was measured unposed.");
        if (uneven.Count > 0)
            warnings.Add($"{(plus is null ? "Your body is" : "Your Customize+ profile is")} shaped differently on the left and right at " +
                         $"{string.Join(", ", uneven.Select(bone => bone.EndsWith("_l", StringComparison.Ordinal) ? bone[..^2] : bone))}, so each side is fitted separately.");
        // Physics runs before Customize+, so tips, balls and skirt bone moves need the body without it too.
        var unshaped = plus is null ? null : await Task.Run(() => PhysicsBody.Measure(models, rest, rest).Symmetric(rest, out _), token).ConfigureAwait(false);
        var shaped = plus is null ? "your body mod" : "your body mod and Customize+ profile";
        var note = look.Female ? $"Measured standing still with {shaped}, bust size {look.BustSize}." : $"Measured standing still with {shaped}.";
        var race = capture.Character.Race;
        PhysicsBodyShape? shape = null;
        try { shape = await Task.Run(() => PhysicsBodyShape.Measure(models, skeleton, race, deformers, measured.Pose), token).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { log.Warning(e, "Could not measure the body's shape from its models."); }
        return new PhysicsBodyMeasure(measured, skeleton, race, warnings, note, unshaped, plus, shape);
    }

    /// <summary>
    /// Measures your body for a Fix clipping layer as <see cref="MeasureBodyAsync"/> does (your models, racial scaling, Customize+
    /// profile and bust, standing in the skeleton's rest pose), with your face's skin too, posed through the face skeleton's bones.
    /// Each side counts as drawn (not <see cref="PhysicsBody.Symmetric"/>), and gear counts as drawn, so nothing warns. Skin that swings
    /// away from its rest place is left out (<see cref="ClipCapture.LeaveOut"/>: skirts, and the hair, ears, earrings, tails and extra
    /// chains your loaded physics files move); physics-driven flesh such as breasts stays. Throws <see cref="IOException"/> with the problem.
    /// </summary>
    public Task<ClipBodyMeasure> MeasureClipBodyAsync(CancellationToken token) => MeasureClipBodyAsync(null, null, token);

    /// <summary>
    /// Measures GPose actor <paramref name="actor"/>'s body, a Fix clipping layer's partner, as <see cref="MeasureClipBodyAsync(CancellationToken)"/>
    /// does yours, with the Customize+ profile <paramref name="profile"/> when given (a spawned partner's). Its arms are only in the way, so
    /// they are read off their triangles as the rest is.
    /// </summary>
    public Task<ClipBodyMeasure> MeasureClipPartnerAsync(ushort actor, Guid? profile, CancellationToken token) => MeasureClipBodyAsync(actor, profile, token);

    private async Task<ClipBodyMeasure> MeasureClipBodyAsync(ushort? actor, Guid? profile, CancellationToken token)
    {
        try
        {
            var (capture, models, _, skeleton, rest, pose, plus, bust, _, face) = await ReadMeasureAsync(face: true, token, actor, profile).ConfigureAwait(false);
            var driven = await PhysicsDrivenBones.ReadAsync(penumbra, data, framework, log, (ushort)capture.ObjectIndex, token).ConfigureAwait(false)
                         ?? [];
            var left = ClipCapture.LeftOut(skeleton.Names, driven).Keys.ToHashSet(StringComparer.Ordinal);
            var body = await Task.Run(() => ClipCapture.From(PhysicsBody.Measure(models, rest, pose), skeleton, plus, bust, left, arms: actor != null), token).ConfigureAwait(false);
            return new ClipBodyMeasure(body, face);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException)
        {
            throw new IOException(e.Message, e);
        }
    }

    /// <summary>
    /// What a measure of your body reads before it poses the skin: your drawn character, its models read from the files your
    /// collection loads with their racial deformers, the skeleton with its rest places and the measuring pose (<see cref="PhysicsPose.Reference"/>),
    /// your Customize+ profile, the bust's scale and what to know so far. With <paramref name="face"/>, also your face model and the
    /// face skeleton's bones, chained onto the body's j_kao, in both poses. Throws <see cref="IOException"/> when there is no body to measure.
    /// With <paramref name="actor"/>, that GPose actor's instead, with the profile <paramref name="spawned"/> when given; a body model of
    /// theirs Penumbra doesn't list yet is asked for again (<see cref="PhysicsDrawnFiles.ResolveAsync"/>), and one that stays unlisted or can't
    /// be read throws.
    /// </summary>
    private async Task<MeasureInputs> ReadMeasureAsync(bool face, CancellationToken token, ushort? actor = null, Guid? spawned = null)
    {
        var (capture, resolved, plus, plusInstalled, plusProblem) = await framework.RunOnFrameworkThread(() =>
        {
            var (body, problem) = PhysicsLiveReader.ReadBody(objects, clientState.IsGPosing, actor, facts: true);
            if (body is null)
                throw new IOException(problem ?? (actor is null ? "Couldn't read your character." : "Couldn't read the partner."));
            // Without the actor ReadBody reads your own character instead: that is another body.
            if (actor is not null && body.ObjectIndex != actor)
                throw new IOException("The partner isn't visible.");
            // Penumbra's resource tree and Customize+ read the character, so they have to run here.
            var paths = penumbra.GetResourcePaths((ushort)body.ObjectIndex);
            bool installed;
            string? why;
            var profile = spawned is { } id ? customizePlus.Read(id, out installed, out why)
                : customizePlus.Read((ushort)body.Character.ObjectIndex, out installed, out why);
            return (body, paths, profile, installed, why);
        }).ConfigureAwait(false);
        if (capture.Models.Count == 0)
            throw new IOException($"{(actor is null ? "Your character" : "The partner")} has no visible body right now.");
        // A partner is often measured right after its spawn or redraw, before Penumbra lists every model: a body part missing would leave a hole
        // nobody is told of, so it is asked for again, and the measure fails when it never comes or can't be read. Your own warns instead.
        IReadOnlyDictionary<string, HashSet<string>>? listed = resolved;
        (string Actual, string GamePath)?[] files;
        if (actor is { } partner)
            (files, listed) = await PhysicsDrawnFiles.ResolveAsync(capture.Models, resolved,
                async () => await penumbra.GetResourcePathsAsync(partner).ConfigureAwait(false), "the partner", token).ConfigureAwait(false);
        else
            files = [.. capture.Models.Select(model => PhysicsPaths.ResolveDrawn(resolved, model.File, model.Slot))];

        var warnings = new List<string>();
        if (plusProblem is not null)
            warnings.Add($"Measured without Customize+: {plusProblem}.");
        else if (plus is null && plusInstalled)
            warnings.Add("Customize+ reported no profile for your character (temporary profiles can't be read), so your body was measured without it.");
        var (scaling, problem) = await skeletons.RacialScalingAsync(capture.ObjectIndex, capture.Address, token).ConfigureAwait(false);
        if (scaling is null && problem is not null)
            warnings.Add($"Measured without racial scaling: {problem}.");
        var models = new List<PhysicsBodyModel>();
        foreach (var (drawn, file) in capture.Models.Zip(files))
        {
            var slot = PhysicsPaths.SlotName(drawn.Slot);
            var accessory = PhysicsPaths.IsAccessory(drawn.Slot);
            if (file is not var (actual, gamePath))
            {
                warnings.Add($"Penumbra doesn't list your {slot} model, so it wasn't measured. Redraw your character and try again.");
                continue;
            }
            // Accessories are gear by nature: they count only where they move with a body area.
            if (!accessory && !PhysicsPaths.IsBareBody(gamePath))
                warnings.Add($"You're wearing {slot} gear, so the fit measured the gear, not your skin.");
            var bytes = actor is null ? await Task.Run(() => ReadModel(actual), token).ConfigureAwait(false)
                : await PhysicsDrawnFiles.ReadAsync(drawn, () => ReadModel(actual), "the partner", token).ConfigureAwait(false);
            if (bytes is null)
            {
                warnings.Add($"Your {slot} model couldn't be read, so it wasn't measured.");
                continue;
            }
            // A quick look first: an accessory weighted to no body area's bone (or the helper bones under one), like an earring, has nothing to measure.
            // Read as the measure reads it, so one that passes here measures too.
            if (accessory)
            {
                try
                {
                    var shapes = drawn.Shapes != 0;
                    if (!await Task.Run(() => ModelMeshReader.Read(bytes, shapes: shapes, skin: true).Bones
                            .Any(bone => PhysicsFit.PartBone(bone, capture.Character.Skeleton) != null), token).ConfigureAwait(false))
                        continue;
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException)
                {
                    warnings.Add($"Your {slot} model couldn't be read, so it wasn't measured.");
                    continue;
                }
            }
            RacialDeformer? deformer = null;
            var madeFor = gamePath.Length > 0 ? gamePath : Path.GetFileName(actual);
            try { deformer = scaling?.For(madeFor)?.Deformer; }
            catch (InvalidDataException e) { warnings.Add($"Your {slot} model was measured without racial scaling: {e.Message}"); }
            models.Add(new PhysicsBodyModel(slot, bytes, deformer, drawn.Attributes, drawn.Shapes, accessory ? slot : null, madeFor));
        }
        if (models.Count == 0)
            throw new IOException(actor is null ? "Couldn't read any of your body models." : "Couldn't read any of the partner's body models.");
        // The face's skin, not hair or a hat: no face read only leaves it out.
        var faceMeasured = false;
        if (face && FaceModel(capture.Heads, listed) is var (drawnFace, actualFace, faceGamePath))
        {
            var faceBytes = await Task.Run(() => ReadModel(actualFace), token).ConfigureAwait(false);
            // Read as the measure reads it, so a face that can't be read doesn't stop the body's measure.
            var readable = false;
            if (faceBytes is not null)
                try
                {
                    var shapes = drawnFace.Shapes != 0;
                    readable = await Task.Run(() => ModelMeshReader.Read(faceBytes, shapes: shapes, skin: true).Bones.Count > 0, token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException)
                {
                    log.Debug(e, "Could not read the face model {Path} to measure the body.", actualFace);
                }
            if (readable)
            {
                RacialDeformer? deformer = null;
                try { deformer = scaling?.For(faceGamePath)?.Deformer; }
                catch (InvalidDataException e) { warnings.Add($"Your face model was measured without racial scaling: {e.Message}"); }
                models.Add(new PhysicsBodyModel("face", faceBytes!, deformer, drawnFace.Attributes, drawnFace.Shapes));
                faceMeasured = true;
            }
            else
                warnings.Add("Your face model couldn't be read, so it wasn't measured.");
        }
        else if (face)
            warnings.Add("Your face model wasn't found, so it wasn't measured.");

        var skeleton = capture.Character.Skeleton;
        var rest = PhysicsBody.RestPose(skeleton);
        if (face)
            AddRest(rest, skeleton, capture.Character.PartialBones[(int)PhysicsSlot.Face]);
        var look = capture.Customize;
        // The game's own bust ranges: a mod that changes racial bust scaling isn't read, so the window asks to remove those.
        var bust = await Task.Run(() => data.GetFile(PhysicsPose.CharaMakeFile)?.Data is { } cmp
            ? PhysicsPose.Bust(cmp, look.Clan, look.Female, look.BodyType, look.BustSize)
            : Vector3.One, token).ConfigureAwait(false);
        // With the face, its bones are shaped too: a Customize+ change to the head carries to them.
        var pose = PhysicsPose.Reference(skeleton, plus, bust, face ? rest : null);
        return new MeasureInputs(capture, models, scaling?.Deformers, skeleton, rest, pose, plus, bust, warnings, faceMeasured);
    }

    /// <summary>
    /// What <see cref="ReadMeasureAsync"/> read; <paramref name="Face"/> when the face model is among the models, and
    /// <paramref name="Deformers"/> the <c>human.pbd</c> the character is drawn with.
    /// </summary>
    private sealed record MeasureInputs(PhysicsBodyCapture Capture, List<PhysicsBodyModel> Models, byte[]? Deformers, PhysicsSkeleton Skeleton,
        Dictionary<string, PhysicsFrame> Rest, Dictionary<string, PhysicsFrame> Pose, IReadOnlyDictionary<string, PhysicsPlusBone>? Plus, Vector3 Bust,
        List<string> Warnings, bool Face);

    /// <summary>
    /// The face among the drawn models past the gear slots (<see cref="PhysicsBodyCapture.Heads"/>): the first whose file serves a
    /// face model's game path (<c>chara/human/c????/obj/face/</c>) in Penumbra's resolved paths, with that file and path. A game file
    /// Penumbra doesn't list is its own game path. Null without a face.
    /// </summary>
    private static (PhysicsDrawnModel Drawn, string Actual, string GamePath)? FaceModel(IReadOnlyList<PhysicsDrawnModel> heads,
        IReadOnlyDictionary<string, HashSet<string>>? resolved)
    {
        foreach (var drawn in heads)
        {
            var listed = false;
            if (resolved is not null)
                foreach (var (actual, gamePaths) in resolved.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    if (!actual.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) || Painter.PainterVisibility.NormalizePath(actual) != drawn.File)
                        continue;
                    listed = true;
                    if (gamePaths.Select(PathRules.NormalizeGamePath).Where(NeckSeam.NeckSeamAnalyzer.IsFaceModel).Order(StringComparer.Ordinal).FirstOrDefault()
                        is { } gamePath)
                        return (drawn, actual, gamePath);
                }
            if (!listed && !Path.IsPathRooted(drawn.File) && NeckSeam.NeckSeamAnalyzer.IsFaceModel(drawn.File))
                return (drawn, drawn.File, PathRules.NormalizeGamePath(drawn.File));
        }
        return null;
    }

    /// <summary>
    /// Adds to <paramref name="frames"/> the rest places in model space of <paramref name="bones"/>, bones of the character's other
    /// skeletons: each from its parent's place, as <see cref="PhysicsBody.RestPose"/> places the body's, up to a bone already
    /// there. A bone the body has too, like the face skeleton's j_kao, keeps the body's place, so the face chains onto the body.
    /// </summary>
    private static void AddRest(Dictionary<string, PhysicsFrame> frames, PhysicsSkeleton skeleton, IEnumerable<string> bones)
    {
        foreach (var bone in bones)
            Resolve(bone, 0);

        PhysicsFrame? Resolve(string name, int depth)
        {
            if (frames.TryGetValue(name, out var known))
                return known;
            if (depth >= 512 || skeleton.Rest(name) is not { } bone)
                return null;
            var rotation = Quaternion.Normalize(bone.Rotation);
            // Havok's composition: the parent turns and moves the child; rest poses have no scale.
            var frame = bone.Parent.Length > 0 && bone.Parent != name && Resolve(bone.Parent, depth + 1) is { } up
                ? PhysicsFrame.Rest(up.Position + Vector3.Transform(bone.Position, up.Rotation), Quaternion.Normalize(up.Rotation * rotation))
                : PhysicsFrame.Rest(bone.Position, rotation);
            frames[name] = frame;
            return frame;
        }
    }

    /// <summary>
    /// Whether your character, or in GPose the GPose character at <paramref name="actor"/> (a partner), can bend its fingertips:
    /// its live skeleton holds each hand's tip bones and a drawn model holding that hand's bones is weighted to them. A failure to
    /// read is in <see cref="HandTipFacts.Problem"/>; this never throws.
    /// </summary>
    public async Task<HandTipFacts> ReadHandTipsAsync(ushort? actor, CancellationToken token)
    {
        try
        {
            var (capture, resolved) = await framework.RunOnFrameworkThread(() =>
            {
                var (body, problem) = PhysicsLiveReader.ReadBody(objects, clientState.IsGPosing, actor);
                if (body is null)
                    throw new IOException(problem ?? "Couldn't read your character.");
                return (body, penumbra.GetResourcePaths((ushort)body.ObjectIndex));
            }).ConfigureAwait(false);
            var live = capture.Pose.Keys.ToList();
            var meshLeft = false;
            var meshRight = false;
            // The hand models without tip weights, for the line to name.
            var bareLeft = new List<string>();
            var bareRight = new List<string>();
            // A ring or bracelet weighted to the fingers isn't the hand.
            foreach (var drawn in capture.Models.Where(model => !PhysicsPaths.IsAccessory(model.Slot)))
            {
                if (PhysicsPaths.ResolveDrawn(resolved, drawn.File, drawn.Slot) is not var (actual, gamePath))
                    continue;
                var bytes = await Task.Run(() => ReadModel(actual), token).ConfigureAwait(false);
                if (bytes is null)
                    continue;
                var mesh = await Task.Run(() => ModelMeshReader.Read(bytes, skin: true), token).ConfigureAwait(false);
                var name = Path.GetFileName(gamePath.Length > 0 ? gamePath : actual);
                if (mesh.Bones.Contains("j_hito_a_l"))
                {
                    if (HandTipCheck.MeshWeighted(mesh, MotionSide.Left))
                        meshLeft = true;
                    else
                        bareLeft.Add(name);
                }
                if (mesh.Bones.Contains("j_hito_a_r"))
                {
                    if (HandTipCheck.MeshWeighted(mesh, MotionSide.Right))
                        meshRight = true;
                    else
                        bareRight.Add(name);
                }
            }
            return new HandTipFacts(HandTipCheck.SkeletonHas(live, MotionSide.Left), HandTipCheck.SkeletonHas(live, MotionSide.Right), meshLeft, meshRight, null,
                HandTipCheck.Models(bareLeft), HandTipCheck.Models(bareRight));
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or NotSupportedException or Dalamud.Plugin.Ipc.Exceptions.IpcError)
        {
            return new HandTipFacts(false, false, false, false, e.Message);
        }
    }

    private byte[]? ReadModel(string actual) => ReadModel(data, log, actual);

    /// <summary>
    /// The bytes of a drawn model's file <paramref name="actual"/>: a mod's file on disk up to the largest model read, or the game file
    /// Penumbra redirects to; null, logged, when it can't be read. Opens it for reading only.
    /// </summary>
    internal static byte[]? ReadModel(IDataManager data, IPluginLog log, string actual)
    {
        try
        {
            if (Path.IsPathFullyQualified(actual))
            {
                var info = new FileInfo(actual);
                return info.Exists && info.Length is > 0 and <= MaxModelBytes ? File.ReadAllBytes(info.FullName) : null;
            }
            // The file Penumbra redirects to, which a file swap makes another game file than the slot's own path.
            return data.GetFile(PathRules.NormalizeGamePath(actual))?.Data;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            log.Debug(e, "Could not read {Path} to measure the body.", actual);
            return null;
        }
    }

    // The mods a look for their renamed folder last found nothing for.
    private readonly HashSet<(string Directory, Guid Identifier)> lostMods = [];

    /// <summary>
    /// Follows your physics mods when they were renamed in Penumbra: finds the folder with each one's
    /// identifier and remembers it, so saves keep going into it. Unless <paramref name="lookAgain"/>, a
    /// mod that's gone is only looked for once, so reading your character again stays quick.
    /// </summary>
    private async Task FollowModsAsync(bool lookAgain)
    {
        var moved = new List<(PhysicsSavedMod Mod, string Folder)>();
        foreach (var mod in config.PhysicsMods)
        {
            var known = (mod.Directory, mod.Identifier);
            lock (lostMods)
                if (!lookAgain && lostMods.Contains(known))
                    continue;
            var found = await physicsMods.FindPhysicsModAsync(known.Directory, known.Identifier).ConfigureAwait(false);
            lock (lostMods)
                if (found is null)
                    lostMods.Add(known);
                else
                    lostMods.Remove(known);
            if (found is not null && found != known.Directory)
                moved.Add((mod, found));
        }
        if (moved.Count == 0)
            return;
        await framework.RunOnFrameworkThread(() =>
        {
            // A save in the meantime may have replaced the list; only mods still in it move.
            var mods = config.PhysicsMods.Select(mod => moved.FirstOrDefault(pair => ReferenceEquals(pair.Mod, mod)) is { Mod: not null } pair
                ? new PhysicsSavedMod { Directory = pair.Folder, Identifier = mod.Identifier, LastNumber = mod.LastNumber }
                : mod).ToList();
            config.PhysicsMods = mods;
            saveConfig();
        }).ConfigureAwait(false);
        foreach (var (mod, folder) in moved)
            log.Information($"Your physics mod was renamed from {mod.Directory} to {folder}.");
    }

    public void Dispose() => Preview.Dispose();
}
