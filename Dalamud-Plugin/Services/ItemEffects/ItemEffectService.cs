using System.Globalization;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;
using Lumina.Excel.Sheets;
using PenumbraApiEc = Penumbra.Api.Enums.PenumbraApiEc;
using GameCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace InstantEdit.Services.ItemEffects;

/// <summary>
/// The item's IMC rows and the effect file it shows now (null without one, or when it can't be read), read from effect id
/// <paramref name="EffectId"/> (0 without one).
/// </summary>
internal sealed record ItemEffectState(ItemEffectRows Rows, byte[]? Effect, byte EffectId = 0);

/// <summary>
/// An effect the editor offers: from an effect library (<paramref name="LibraryRoot"/> and <paramref name="LibraryFile"/> set),
/// else a file the game has at <paramref name="GamePath"/>. <paramref name="Group"/> is the list it shows under.
/// </summary>
internal sealed record ItemEffectChoice(string Group, string Label, string GamePath, string? LibraryName = null, string? LibraryRoot = null,
    string? LibraryFile = null);

/// <summary>A sound the editor offers for an effect: a sound library's file (<paramref name="File"/>, its full path) or a game sound.</summary>
internal sealed record ItemEffectSoundChoice(string Group, string Label, string GamePath, string? File = null);

/// <summary>A chosen effect's file and the files it needs that the game lacks, by game path.</summary>
internal sealed record ItemEffectSource(byte[] Effect, IReadOnlyDictionary<string, byte[]> Files);

/// <summary>
/// The item effect editor's game side: what an item shows now (through the character's collection, or a mod's own files), the
/// effects it can take, the live preview (a temporary mod at the top of the character's collection, then a redraw: a gear effect
/// only changes when the item loads again), and the saves into a mod or a new mod.
/// </summary>
internal sealed class ItemEffectService : IDisposable
{
    public const string Tag = "XIV Instant Edit item effect preview";
    public const string CacheFolder = "item-effect-preview";
    public const string LibraryGroup = "Effect libraries";
    public const string ItemGroup = "Item effects";
    public const string GameGroup = "Game effects";
    public const string SoundLibraryGroup = "Sound libraries";
    public const string GameSoundGroup = "Game sounds";
    private const int Priority = int.MaxValue;
    // The game sounds listed are those of the emotes for any race; the default one's catalog stands for all.
    private static readonly TimelineCatalogKey GameSoundKey = new(101, "f0001");
    private static readonly TimeSpan StaleAge = TimeSpan.FromHours(24);

    private readonly PenumbraIpc penumbra;
    private readonly PreviewModWriter previewMods;
    private readonly ModActivation activation;
    private readonly ModBackupStore backups;
    private readonly IDataManager data;
    private readonly IFramework framework;
    private readonly IObjectTable objects;
    private readonly IPluginLog log;
    private readonly GameSoundPlayer sounds;
    private readonly MediaTools mediaTools;
    private readonly TimelineCatalog gameSounds;
    private readonly object templateLock = new();
    private byte[]? scdTemplate;
    private TimelineCatalogData? gameSoundData;
    private IReadOnlyList<ItemEffectSoundChoice> gameSoundList = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> playsSound = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim exportGate;
    private readonly Func<string> cacheRoot;
    private readonly Func<string?> author;
    private readonly Func<IReadOnlyList<TimelineLibrarySetting>> libraries;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object sync = new();
    private readonly Task startup;
    private Task<IReadOnlyList<ItemEffectChoice>>? gameChoices;
    private (Guid Collection, int ObjectIndex, string Folder)? shown;
    private int revision;
    private volatile bool disposed;

    public ItemEffectService(PenumbraIpc penumbra, PreviewModWriter previewMods, ModActivation activation, ModBackupStore backups, IDataManager data,
        IFramework framework, IObjectTable objects, IPluginLog log, GameSoundPlayer sounds, MediaTools mediaTools, TimelineCatalog gameSounds,
        SemaphoreSlim exportGate, Func<string> cacheRoot, Func<string?> author, Func<IReadOnlyList<TimelineLibrarySetting>> libraries)
    {
        this.mediaTools = mediaTools;
        this.gameSounds = gameSounds;
        this.penumbra = penumbra;
        this.previewMods = previewMods;
        this.activation = activation;
        this.backups = backups;
        this.data = data;
        this.framework = framework;
        this.objects = objects;
        this.log = log;
        this.sounds = sounds;
        this.exportGate = exportGate;
        this.cacheRoot = cacheRoot;
        this.author = author;
        this.libraries = libraries;
        startup = Task.Run(CleanUpLeftoversAsync);
    }

    /// <summary>A preview is shown.</summary>
    public bool Previewing { get { lock (sync) return shown != null; } }

    public bool Busy => gate.CurrentCount == 0;

    // ── Reading ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The item as the character at <paramref name="objectIndex"/> shows it: the IMC file and edits of its collection, and the effect
    /// file the drawn variant's effect id loads there (the first id when that variant has none). Read without a preview shown (it
    /// would answer with the preview's edits).
    /// </summary>
    /// <exception cref="IOException">The collection or the IMC file can't be read; the message is for the user.</exception>
    public async Task<ItemEffectState> ReadWornAsync(int objectIndex, ItemEffectTarget target)
    {
        var collection = await penumbra.GetCollectionTargetAsync(objectIndex).ConfigureAwait(false)
            ?? throw new IOException("Your character's Penumbra collection is unavailable.");
        var (meta, variant) = await framework.RunOnFrameworkThread(() => (penumbra.GetMetaManipulations(objectIndex), WornVariantOnFramework(objectIndex, target)))
            .ConfigureAwait(false);
        var imcFile = (await penumbra.ResolveCollectionPathsAsync(collection.Id, [target.ImcPath]).ConfigureAwait(false))[0] ?? target.ImcPath;
        await FrameworkThread.LeaveFrameworkThread();
        var overrides = string.IsNullOrEmpty(meta) ? [] : AnimationMetadata.Decode(meta).ToList();
        var rows = (Read(imcFile) is { } imc ? ItemEffectRows.From(target, imc, overrides) : null)
            ?? throw new IOException("The item's IMC file can't be read.");
        var id = rows.Rows.FirstOrDefault(row => row.Variant == variant)?.Entry.VfxId is > 0 and var worn ? worn : rows.Ids.FirstOrDefault();
        byte[]? effect = null;
        if (id > 0)
        {
            var path = target.EffectPath(id);
            var file = (await penumbra.ResolveCollectionPathsAsync(collection.Id, [path]).ConfigureAwait(false))[0] ?? path;
            await FrameworkThread.LeaveFrameworkThread();
            effect = Read(file);
        }
        return new ItemEffectState(rows, effect, id);
    }

    /// <summary>The item as the mod at <paramref name="modFolder"/> makes it: the game's IMC file under the mod's IMC edits, and its effect file.</summary>
    /// <exception cref="IOException">The mod or the IMC file can't be read; the message is for the user.</exception>
    public ItemEffectState ReadMod(string modFolder, ItemEffectTarget target, OptionRef option)
    {
        PenumbraModMeta meta;
        try
        {
            lock (global::InstantEdit.Studio.Services.Project.ModFiles.Gate)
                meta = PenumbraModMeta.Load(modFolder);
        }
        catch (Exception e) when (e is InvalidDataException or Newtonsoft.Json.JsonException)
        {
            throw new IOException("The mod's meta.json can't be read.");
        }
        var imc = Read(ItemEffectModWrite.MappedFile(modFolder, meta, option, target.ImcPath) ?? target.ImcPath);
        var rows = (imc != null ? ItemEffectRows.From(target, imc, ItemEffectModWrite.Overrides(meta, option)) : null)
            ?? throw new IOException("The item's IMC file can't be read.");
        var id = rows.Ids.FirstOrDefault();
        var effect = id == 0 ? null : Read(ItemEffectModWrite.MappedFile(modFolder, meta, option, target.EffectPath(id)) ?? target.EffectPath(id));
        return new ItemEffectState(rows, effect, id);
    }

    /// <summary>The game's IMC file for the item, which a save into a mod works the mod's rows out from.</summary>
    /// <exception cref="IOException">The game has none; the message is for the user.</exception>
    public byte[] GameImc(ItemEffectTarget target) => Read(target.ImcPath) ?? throw new IOException("The game's IMC file for the item can't be read.");

    /// <summary>Whether the character at <paramref name="objectIndex"/> has the item's set drawn in its slot. Framework thread.</summary>
    public bool WearsOnFramework(int objectIndex, ItemEffectTarget target) => WornVariantOnFramework(objectIndex, target) != null;

    /// <summary>The variant of the item the character at <paramref name="objectIndex"/> draws, or null when it doesn't. Framework thread.</summary>
    private unsafe byte? WornVariantOnFramework(int objectIndex, ItemEffectTarget target)
    {
        if (objectIndex < 0 || objectIndex >= objects.Length || objects[objectIndex] is not { Address: not 0 } actor)
            return null;
        var drawObject = ((GameCharacter*)actor.Address)->GetCharacterBase();
        if (drawObject == null || drawObject->GetModelType() != CharacterBase.ModelType.Human)
            return null;
        var slot = (int)target.Slot;
        var models = ((Human*)drawObject)->EquipmentModels;
        return slot < models.Length && models[slot].Id == target.Set ? models[slot].Variant : null;
    }

    /// <summary>A mod file (a full path) or a game file's bytes; null when there is none or it can't be read.</summary>
    private byte[]? Read(string file)
    {
        try
        {
            if (Path.IsPathRooted(file))
                return File.Exists(file) ? File.ReadAllBytes(file) : null;
            return data.FileExists(file) ? data.GetFile(file)?.Data : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            log.Debug(e, "The item effect editor couldn't read {File}.", file);
            return null;
        }
    }

    /// <summary>Whether the game has <paramref name="gamePath"/>.</summary>
    public bool GameHas(string gamePath) => data.FileExists(gamePath);

    // ── Effects to choose from ───────────────────────────────────────────────

    /// <summary>
    /// The effects the editor offers: the effect libraries' (read again on every call), then the game's gear effects by item name
    /// and its common effects (read once). Off the framework thread.
    /// </summary>
    public async Task<IReadOnlyList<ItemEffectChoice>> ChoicesAsync()
    {
        var wanted = libraries().Where(library => library.Effects).ToList();
        if (gameChoices is { IsFaulted: true } or { IsCanceled: true })
            gameChoices = null;
        var game = await (gameChoices ??= Task.Run(ReadGameChoices)).ConfigureAwait(false);
        var root = await framework.RunOnFrameworkThread(penumbra.GetModDirectory).ConfigureAwait(false);
        await FrameworkThread.LeaveFrameworkThread();
        var found = new List<ItemEffectChoice>();
        if (!string.IsNullOrWhiteSpace(root))
            foreach (var library in wanted)
            {
                var modRoot = Path.Combine(root, library.ModDirectory);
                if (!Directory.Exists(modRoot))
                    continue;
                try
                {
                    foreach (var (gamePath, file) in TimelineCatalogBuilder.ModFiles(modRoot).OrderBy(file => file.Key, StringComparer.OrdinalIgnoreCase))
                        if (gamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
                            found.Add(new ItemEffectChoice(LibraryGroup, $"{Path.GetFileNameWithoutExtension(gamePath)} ({library.Name})", gamePath,
                                library.Name, modRoot, file));
                }
                catch (Exception e)
                {
                    log.Debug(e, "The item effect editor couldn't read the effect library {Library}.", library.ModDirectory);
                }
            }
        return [.. found, .. game];
    }

    private IReadOnlyList<ItemEffectChoice> ReadGameChoices()
    {
        var choices = new List<ItemEffectChoice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var imcs = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var item in data.GetExcelSheet<Item>())
            {
                if (item.ModelMain == 0 || item.EquipSlotCategory.RowId == 0 || !item.EquipSlotCategory.IsValid)
                    continue;
                var slots = item.EquipSlotCategory.Value;
                ItemEffectSlot? slot = slots.Head == 1 ? ItemEffectSlot.Head : slots.Body == 1 ? ItemEffectSlot.Body
                    : slots.Gloves == 1 ? ItemEffectSlot.Hands : slots.Legs == 1 ? ItemEffectSlot.Legs : slots.Feet == 1 ? ItemEffectSlot.Feet
                    : slots.Ears == 1 ? ItemEffectSlot.Ears : slots.Neck == 1 ? ItemEffectSlot.Neck : slots.Wrists == 1 ? ItemEffectSlot.Wrists
                    : slots.FingerR == 1 ? ItemEffectSlot.RFinger : slots.FingerL == 1 ? ItemEffectSlot.LFinger : null;
                if (slot is not { } kind)
                    continue;
                var target = new ItemEffectTarget((ushort)item.ModelMain, kind);
                if (!imcs.TryGetValue(target.ImcPath, out var imc))
                    imcs[target.ImcPath] = imc = data.FileExists(target.ImcPath) ? data.GetFile(target.ImcPath)?.Data : null;
                if (imc == null || ImcReader.Parse(imc) is not { } parsed || parsed.Entry(target.Part, (byte)(item.ModelMain >> 16)) is not { VfxId: > 0 } entry)
                    continue;
                var path = target.EffectPath(entry.VfxId);
                var name = item.Name.ExtractText();
                if (name.Length > 0 && data.FileExists(path) && seen.Add(path))
                    choices.Add(new ItemEffectChoice(ItemGroup, name, path));
            }
            choices.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
            foreach (var location in data.GetExcelSheet<VFX>().Select(v => v.Location.ExtractText()).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal)
                         .Order(StringComparer.OrdinalIgnoreCase))
            {
                var path = $"vfx/common/eff/{location}.avfx";
                if (seen.Add(path))
                    choices.Add(new ItemEffectChoice(GameGroup, location, path));
            }
        }
        catch (Exception e)
        {
            log.Warning(e, "The item effect editor couldn't list the game's effects.");
        }
        return choices;
    }

    /// <summary>Which of <paramref name="choices"/> play a sound (their effect file names one), each file read once. Off the framework thread.</summary>
    public Task<IReadOnlySet<ItemEffectChoice>> WithSoundAsync(IReadOnlyList<ItemEffectChoice> choices) => Task.Run(() =>
    {
        var found = new HashSet<ItemEffectChoice>();
        foreach (var choice in choices)
        {
            var key = choice.LibraryFile ?? choice.GamePath;
            if (!playsSound.TryGetValue(key, out var plays))
            {
                try { plays = Read(key) is { } bytes && ItemEffectFile.Sounds(bytes).Count > 0; }
                catch (Exception e)
                {
                    log.Debug(e, "The item effect editor couldn't read the sounds of {Effect}.", key);
                    plays = false;
                }
                playsSound[key] = plays;
            }
            if (plays)
                found.Add(choice);
        }
        return (IReadOnlySet<ItemEffectChoice>)found;
    });

    /// <summary>
    /// The file of <paramref name="choice"/>, with a library effect's textures and sounds the game lacks. Off the framework thread.
    /// </summary>
    /// <exception cref="InvalidDataException">It can't be read; the message is for the user.</exception>
    public ItemEffectSource ReadChoice(ItemEffectChoice choice)
    {
        if (choice is { LibraryRoot: { } root, LibraryFile: { } file })
        {
            var import = TimelineLibraryCopies.Read(new LibrarySource(choice.GamePath, TimelineAddKind.Effect, choice.LibraryName ?? choice.Label,
                choice.LibraryName ?? choice.Label, root, file, null), GameHas);
            return new ItemEffectSource(import.Files[import.GamePath],
                import.Files.Where(entry => !string.Equals(entry.Key, import.GamePath, StringComparison.OrdinalIgnoreCase))
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase));
        }
        return new ItemEffectSource(Read(choice.GamePath) ?? throw new InvalidDataException($"{Path.GetFileName(choice.GamePath)} can't be read."),
            new Dictionary<string, byte[]>());
    }

    /// <summary>
    /// An effect file on disk, refused when it names a texture or sound the game lacks (a file from disk brings no other files).
    /// </summary>
    /// <exception cref="InvalidDataException">It can't be read or names a missing file; the message is for the user.</exception>
    public ItemEffectSource ReadFile(string path)
    {
        var name = Path.GetFileName(path);
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new InvalidDataException($"{name} can't be read."); }
        AnimationVfxPaths paths;
        try { paths = AnimationDependencies.ReadVfxPaths(bytes); }
        catch (InvalidDataException) { throw new InvalidDataException($"{name} is not a readable effect file."); }
        if (paths.Textures.Concat(paths.Sounds).FirstOrDefault(dependency => !GameHas(dependency)) is { } missing)
            throw new InvalidDataException($"{name} needs {Path.GetFileName(missing)}, which the game doesn't have. Use an effect library.");
        return new ItemEffectSource(bytes, new Dictionary<string, byte[]>());
    }

    /// <summary>
    /// <paramref name="choice"/> as the effect of an item's set-up in the Mod Browser: a library effect as its file, with the files
    /// it needs that the game lacks where the library has them; a game effect by its path. Off the framework thread.
    /// </summary>
    /// <exception cref="InvalidDataException">As <see cref="ReadChoice"/>.</exception>
    public Studio.Models.ItemEffectSetup SetupOf(ItemEffectChoice choice)
    {
        var source = ReadChoice(choice);
        if (choice is not { LibraryRoot: { } root, LibraryFile: { } file })
            return new Studio.Models.ItemEffectSetup { GamePath = choice.GamePath, Label = choice.Label };
        var setup = new Studio.Models.ItemEffectSetup { File = file, Label = choice.Label };
        var beside = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(file));
        foreach (var dependency in source.Files.Keys)
            if (ModMetadata.MappedFileBeside(root, choice.GamePath, beside, dependency) is { } relative)
                setup.Files[dependency] = Path.Combine(root, relative);
        return setup;
    }

    /// <summary>An effect file on disk as the effect of an item's set-up, with the refusals of <see cref="ReadFile"/>.</summary>
    /// <exception cref="InvalidDataException">As <see cref="ReadFile"/>.</exception>
    public Studio.Models.ItemEffectSetup SetupOfFile(string path)
    {
        ReadFile(path);
        return new Studio.Models.ItemEffectSetup { File = path };
    }

    // ── Sound ────────────────────────────────────────────────────────────────

    /// <summary>Why the movement sound can't be played, or null when it can.</summary>
    public string? SoundProblem(byte sound) => sounds.Problem ?? (GameHas(ItemEffectPlan.SoundPath(sound)) ? null : "The game has no sound for this number.");

    public Task PlaySoundAsync(byte sound) => sounds.PlayGamePathAsync(ItemEffectPlan.SoundPath(sound));

    // ── Effect sounds ────────────────────────────────────────────────────────

    /// <summary>Plays sound bytes in game, for the effect sounds' controls.</summary>
    public GameSoundPlayer SoundPlayer => sounds;

    /// <summary>
    /// The sound file at <paramref name="gamePath"/> as the character at <paramref name="objectIndex"/> hears it (through its
    /// collection, as <see cref="ReadWornAsync"/> reads the item), or with <paramref name="modFolder"/> as that mod's
    /// <paramref name="option"/> maps it (as <see cref="ReadMod"/> does); else the game's. Off the framework thread.
    /// </summary>
    /// <exception cref="IOException">It can't be read; the message is for the user.</exception>
    public async Task<byte[]> ReadSoundAsync(int objectIndex, string? modFolder, OptionRef option, string gamePath)
    {
        string file;
        if (modFolder != null)
        {
            PenumbraModMeta meta;
            try
            {
                lock (global::InstantEdit.Studio.Services.Project.ModFiles.Gate)
                    meta = PenumbraModMeta.Load(modFolder);
            }
            catch (Exception e) when (e is InvalidDataException or Newtonsoft.Json.JsonException)
            {
                throw new IOException("The mod's meta.json can't be read.");
            }
            file = ItemEffectModWrite.MappedFile(modFolder, meta, option, gamePath) ?? gamePath;
        }
        else
        {
            var collection = await penumbra.GetCollectionTargetAsync(objectIndex).ConfigureAwait(false)
                ?? throw new IOException("Your character's Penumbra collection is unavailable.");
            file = (await penumbra.ResolveCollectionPathsAsync(collection.Id, [gamePath]).ConfigureAwait(false))[0] ?? gamePath;
            await FrameworkThread.LeaveFrameworkThread();
        }
        return Read(file) ?? throw new IOException("The file is missing or can't be opened.");
    }

    /// <summary>The sounds of the libraries ticked for sounds in Settings (read again on every call). Off the framework thread.</summary>
    public async Task<IReadOnlyList<ItemEffectSoundChoice>> LibrarySoundsAsync()
    {
        var wanted = libraries().Where(library => library.Sounds).ToList();
        var root = await framework.RunOnFrameworkThread(penumbra.GetModDirectory).ConfigureAwait(false);
        await FrameworkThread.LeaveFrameworkThread();
        var found = new List<ItemEffectSoundChoice>();
        if (string.IsNullOrWhiteSpace(root))
            return found;
        foreach (var library in wanted)
        {
            var modRoot = Path.Combine(root, library.ModDirectory);
            if (!Directory.Exists(modRoot))
                continue;
            try
            {
                foreach (var (gamePath, file) in TimelineCatalogBuilder.ModFiles(modRoot).OrderBy(file => file.Key, StringComparer.OrdinalIgnoreCase))
                    if (gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
                        found.Add(new ItemEffectSoundChoice(SoundLibraryGroup, $"{Path.GetFileNameWithoutExtension(gamePath)} ({library.Name})", gamePath, file));
            }
            catch (Exception e)
            {
                log.Debug(e, "The item effect editor couldn't read the sound library {Library}.", library.ModDirectory);
            }
        }
        return found;
    }

    /// <summary>The game's sounds (the emotes'), built in the background on the first ask; Loading until they are ready.</summary>
    public (IReadOnlyList<ItemEffectSoundChoice> Sounds, bool Loading) GameSounds()
    {
        gameSounds.Request(GameSoundKey);
        var data = gameSounds.Data;
        if (!ReferenceEquals(data, gameSoundData))
        {
            gameSoundData = data;
            gameSoundList = [.. data.Sounds.Select(sound => new ItemEffectSoundChoice(GameSoundGroup, sound.Label, sound.Path))];
        }
        return (gameSoundList, gameSounds.State is TimelineCatalogState.Idle or TimelineCatalogState.Loading);
    }

    /// <summary>The sound of <paramref name="choice"/>: a library's file copied under its own path, a game sound as it is.</summary>
    /// <exception cref="InvalidDataException">The library's file can't be read; the message is for the user.</exception>
    public ItemEffectSound ReadSoundChoice(ItemEffectSoundChoice choice)
    {
        if (choice.File is not { } file)
            return new ItemEffectSound(choice.Label, choice.GamePath, null);
        byte[] bytes;
        try { bytes = File.ReadAllBytes(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new InvalidDataException($"{Path.GetFileName(file)} can't be read."); }
        CheckScd(bytes, Path.GetFileName(file));
        return new ItemEffectSound(choice.Label, TimelineImports.SoundPath(Path.GetFileName(choice.GamePath), bytes), bytes);
    }

    /// <summary>Whether <paramref name="file"/> needs the sound tools, which aren't downloaded yet.</summary>
    public bool NeedsTools(string file) => AudioImport.NeedsConverter(Path.GetExtension(file)) && !mediaTools.Installed;

    /// <summary>A sound file as a sound for an effect: an .scd as it is, other audio converted. Off the framework thread.</summary>
    /// <exception cref="InvalidDataException">It can't be read or converted; the message is for the user.</exception>
    public ItemEffectSound ImportSoundFile(string file, CancellationToken token)
    {
        var import = TimelineImports.Sound(file, 1f, (path, volume) => AudioImport.FromFile(path, ScdTemplate(), volume, mediaTools.FfmpegPath, token),
            bytes => ScdFile.TrySeconds(bytes), bytes => CheckScd(bytes, Path.GetFileName(file)));
        return new ItemEffectSound(Path.GetFileName(file), import.GamePath, import.Files[import.GamePath]);
    }

    /// <summary>Downloads the sound tools (reporting <paramref name="phase"/>), then imports <paramref name="file"/>.</summary>
    public async Task<ItemEffectSound> ImportSoundFileWithToolsAsync(string file, Action<string> phase, CancellationToken token)
    {
        await mediaTools.InstallAsync(new Reporter<MediaToolsProgress>(progress => phase(ToolsPhase(progress))), token).ConfigureAwait(false);
        phase("Converting");
        return ImportSoundFile(file, token);
    }

    /// <summary>The link's audio as a sound for an effect, downloading the sound tools first when missing.</summary>
    public async Task<ItemEffectSound> ImportLinkAsync(LinkRequest request, Action<string> phase, CancellationToken token)
    {
        if (!mediaTools.Installed)
            await mediaTools.InstallAsync(new Reporter<MediaToolsProgress>(progress => phase(ToolsPhase(progress))), token).ConfigureAwait(false);
        return await LinkAudioImport.RunAsync(mediaTools, request, path => ImportSoundFile(path, token), new Reporter<LinkImportProgress>(progress => phase(progress.Text)),
            token, message => log.Debug(message)).ConfigureAwait(false);
    }

    /// <summary>Whether the sound tools are downloaded.</summary>
    public bool ToolsInstalled => mediaTools.Installed;

    private static string ToolsPhase(MediaToolsProgress progress)
        => progress.Fraction is { } done ? string.Create(CultureInfo.InvariantCulture, $"Downloading tools {done * 100:0}%") : "Downloading tools";

    private static void CheckScd(byte[] bytes, string name)
    {
        if (!TimelineImports.IsScd(bytes))
            throw new InvalidDataException($"{name} is not an SCD sound file.");
        if (ScdFile.Info(bytes).SoundCount == 0)
            throw new InvalidDataException($"{name} has no sounds.");
    }

    /// <summary>The vanilla sound .wav and .ogg imports are built on, read once from game data.</summary>
    private byte[] ScdTemplate()
    {
        lock (templateLock)
        {
            if (scdTemplate != null)
                return scdTemplate;
            var template = data.GetFile(ScdBuilder.TemplatePath)?.Data
                ?? throw new InvalidDataException("Couldn't read the game's template sound, so .wav and .ogg files can't be imported. You can still import .scd files.");
            try { ScdBuilder.CheckTemplate(template); }
            catch (InvalidDataException) { throw new InvalidDataException("The game's template sound changed, so .wav and .ogg files can't be imported. You can still import .scd files."); }
            return scdTemplate = template;
        }
    }

    private sealed class Reporter<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    // ── Preview ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Shows <paramref name="write"/> on the character at <paramref name="objectIndex"/>: its files and IMC edits as a temporary mod
    /// at the top of its collection, in a new folder each time (the game never reads a path it already loaded again), then a redraw.
    /// Returns the redraw's error, or null.
    /// </summary>
    public Task<string?> ShowAsync(int objectIndex, ItemEffectWrite write) => Task.Run(async () =>
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await startup.ConfigureAwait(false);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!penumbra.Available)
                throw new IOException("Penumbra is not available.");
            var collection = await penumbra.TemporaryModCollectionAsync(objectIndex).ConfigureAwait(false)
                ?? throw new IOException("The character's Penumbra collection is unavailable.");
            var root = Path.Combine(Path.GetFullPath(cacheRoot()), CacheFolder);
            var modRoot = await previewMods.PreviewModRootAsync().ConfigureAwait(false);
            await FrameworkThread.LeaveFrameworkThread();
            if (!string.IsNullOrWhiteSpace(modRoot) && (PathRules.IsPathWithin(root, modRoot) || PathRules.IsPathWithin(modRoot, root)))
                throw new IOException("The cache folder is inside Penumbra's mod folder. Choose another one in Settings.");
            TextureFiles.EnsureLocalPath(root);

            (Guid Collection, int ObjectIndex, string Folder)? old;
            lock (sync) old = shown;
            if (old is { } last && last.Collection != collection.Id)
            {
                var removed = await penumbra.RemoveTemporaryModAsync(Tag, last.Collection, Priority).ConfigureAwait(false);
                if (!removed.Gone)
                    throw new IOException(removed.Error ?? "Penumbra could not remove the previous preview.");
                lock (sync) shown = null;
                await penumbra.RedrawObjectAsync(last.ObjectIndex).ConfigureAwait(false);
                await FrameworkThread.LeaveFrameworkThread();
                TryDelete(last.Folder);
                old = null;
            }
            var folder = Path.Combine(root, Guid.NewGuid().ToString("N")[..16]);
            try
            {
                var redirects = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (gamePath, bytes) in write.Files)
                {
                    var normalized = PathRules.NormalizeGamePath(gamePath).ToLowerInvariant();
                    var file = Path.GetFullPath(Path.Combine(folder, normalized.Replace('/', Path.DirectorySeparatorChar)));
                    if (!AnimationDependencies.SafeGamePath(normalized) || !PathRules.IsPathWithin(file, folder) || file.Length > 2047)
                        throw new InvalidDataException("The preview folder path is too long. Choose a shorter cache folder in Settings.");
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    await File.WriteAllBytesAsync(file, bytes).ConfigureAwait(false);
                    redirects[normalized] = file;
                }
                var manipulations = write.Imc.Count == 0 ? string.Empty : PenumbraMetaEncoder.Encode([], write.Imc);
                var added = await framework.RunOnFrameworkThread(() =>
                    penumbra.AddTemporaryModOnFramework(Tag, collection.Id, redirects, manipulations, Priority)).ConfigureAwait(false);
                if (added != PenumbraApiEc.Success)
                    throw new IOException($"Penumbra could not add the preview ({added}).");
            }
            catch
            {
                // The last preview (same tag and priority) is still what Penumbra holds; only the new folder goes.
                TryDelete(folder);
                throw;
            }
            lock (sync) shown = (collection.Id, objectIndex, folder);
            if (old is { } previous && !PathRules.SamePhysicalPath(previous.Folder, folder))
                TryDelete(previous.Folder);
            revision++;
            return await penumbra.RedrawObjectAsync(objectIndex).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    });

    /// <summary>Removes the preview; with <paramref name="redraw"/>, redraws the character it was shown on.</summary>
    public Task StopAsync(bool redraw) => disposed ? Task.CompletedTask : Task.Run(async () =>
    {
        await startup.ConfigureAwait(false);
        await gate.WaitAsync().ConfigureAwait(false);
        try { await StopLockedAsync(redraw).ConfigureAwait(false); }
        finally { gate.Release(); }
    });

    private async Task StopLockedAsync(bool? redraw)
    {
        (Guid Collection, int ObjectIndex, string Folder)? current;
        lock (sync) current = shown;
        if (current is not { } last)
            return;
        var removed = await penumbra.RemoveTemporaryModAsync(Tag, last.Collection, Priority).ConfigureAwait(false);
        if (!removed.Gone)
            throw new IOException(removed.Error ?? "Penumbra could not remove the preview.");
        lock (sync) shown = null;
        if (redraw == true)
            await penumbra.RedrawObjectAsync(last.ObjectIndex).ConfigureAwait(false);
        TryDelete(last.Folder);
    }

    /// <summary>Removes a preview a crash or reload left in Penumbra, and preview folders a day old.</summary>
    private async Task CleanUpLeftoversAsync()
    {
        try
        {
            var removed = await penumbra.RemoveTemporaryModEverywhereAsync(Tag, Priority).ConfigureAwait(false);
            if (!removed.Gone)
                log.Warning($"Could not remove the last item effect preview from Penumbra: {removed.Error}");
            await FrameworkThread.LeaveFrameworkThread();
            var root = Path.Combine(Path.GetFullPath(cacheRoot()), CacheFolder);
            if (!Directory.Exists(root))
                return;
            foreach (var folder in Directory.EnumerateDirectories(root))
                if (Directory.GetLastWriteTimeUtc(folder) < DateTime.UtcNow - StaleAge)
                    TryDelete(folder);
        }
        catch (Exception e)
        {
            log.Debug(e, "Could not clean up the last item effect preview.");
        }
    }

    /// <summary>Deletes a preview folder, best effort; one the game still reads stays for the next cleanup.</summary>
    private void TryDelete(string folder)
    {
        try
        {
            var full = Path.GetFullPath(folder);
            if (!string.Equals(Path.GetFileName(Path.GetDirectoryName(full)), CacheFolder, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(full) || (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                return;
            Directory.Delete(full, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log.Debug(e, "Could not delete the item effect preview folder {Folder}.", folder);
        }
    }

    // ── Saving ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Writes <paramref name="save"/> into <paramref name="option"/> of the installed mod <paramref name="modDirectory"/> (its files as
    /// new files, its IMC edits over the option's of the same rows; see <see cref="ItemEffectModWrite.Apply"/>), keeping meta.json in the
    /// Mod Browser's backups (and so the save history), then reloads the mod. Returns Penumbra's warning, or null.
    /// </summary>
    /// <exception cref="IOException">Nothing was saved; the message is for the user.</exception>
    public async Task<string?> SaveIntoModAsync(string modDirectory, OptionRef option, ItemEffectSave save)
    {
        await exportGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var folder = Path.Combine(await ModRootAsync().ConfigureAwait(false), modDirectory);
            if (!PenumbraMods.ModPaths.IsSafeModName(modDirectory) || !Directory.Exists(folder))
                throw new IOException("The mod is no longer installed.");
            using var backup = backups.Begin(folder, ModBackupStore.IdOf(folder), "Item effect", cacheRoot());
            lock (global::InstantEdit.Studio.Services.Project.ModFiles.Gate)
            {
                backup.KeepMeta();
                PenumbraModMeta meta;
                try { meta = PenumbraModMeta.Load(folder); }
                catch (Exception e) when (e is InvalidDataException or Newtonsoft.Json.JsonException) { throw new IOException("The mod's meta.json can't be read."); }
                IReadOnlyList<Studio.ModHandoffCopiedFile> written;
                try { written = ItemEffectModWrite.Apply(folder, meta, option, save, new HashSet<string>()); }
                catch (InvalidOperationException e) { throw new IOException(e.Message); }
                try { meta.Save(folder, backupFirst: false); }
                catch
                {
                    Studio.ModHandoffCopies.Delete(written);
                    throw;
                }
            }
            backup.Commit();
        }
        finally
        {
            exportGate.Release();
        }
        return (await framework.RunOnFrameworkThread(() => activation.ReloadModOnFramework(modDirectory)).ConfigureAwait(false))?.Message;
    }

    /// <summary>
    /// Writes <paramref name="write"/> as a new mod named <paramref name="name"/> and turns it on above the other mods in the collection
    /// of the character at <paramref name="objectIndex"/>. Returns the warnings.
    /// </summary>
    /// <exception cref="IOException">Nothing was saved; the message is for the user.</exception>
    public async Task<IReadOnlyList<string>> SaveNewModAsync(string name, string itemName, ItemEffectWrite write, int objectIndex)
    {
        name = name.Trim();
        if (!PenumbraMods.ModPaths.IsSafeNewModName(name))
            throw new IOException($"\"{name}\" isn't a valid mod name.");
        var collection = await penumbra.GetCollectionTargetAsync(objectIndex).ConfigureAwait(false)
            ?? throw new IOException("Your character's Penumbra collection is unavailable.");
        await exportGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var listed = await framework.RunOnFrameworkThread(() => penumbra.TryGetModList(out var mods) ? mods : null).ConfigureAwait(false)
                ?? throw new IOException("Could not retrieve the Penumbra mod list.");
            var root = await ModRootAsync().ConfigureAwait(false);
            if (listed.Keys.Any(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) ||
                listed.Values.Any(value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase)) ||
                Directory.Exists(Path.Combine(root, name)) || File.Exists(Path.Combine(root, name)))
                throw new IOException($"Another mod is already called {name}. Pick another name.");
            var target = Path.GetFullPath(Path.Combine(root, name));
            if (!PathRules.IsPathWithin(target, root))
                throw new IOException("The new mod folder is outside Penumbra's mod folder.");
            var staging = Path.Combine(root, $".instant-edit-item-effect-{Guid.NewGuid():N}.tmp");
            try
            {
                Directory.CreateDirectory(staging);
                ItemEffectModWrite.CreateMod(staging, name, ModMetadata.AuthorOrDefault(author()), $"Effect and sound changes for {itemName}.", write);
                Directory.Move(staging, target);
            }
            catch (InvalidDataException e)
            {
                throw new IOException(e.Message);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(staging))
                        Directory.Delete(staging, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    log.Debug(e, "Could not delete {Folder}.", staging);
                }
            }
        }
        finally
        {
            exportGate.Release();
        }
        var warnings = new List<string>();
        if (await activation.AddNewModAsync(name).ConfigureAwait(false) is { } added)
            warnings.Add(added.Message);
        var configure = await activation.ConfigureModForCollectionAsync(name, collection.Id, collection.Name, redraw: false).ConfigureAwait(false);
        if (!configure.Success)
            warnings.Add(configure.Message);
        warnings.AddRange(configure.WarningList);
        return warnings;
    }

    /// <summary>Redraws the character at <paramref name="objectIndex"/>, so it shows what was saved.</summary>
    public Task<string?> RedrawAsync(int objectIndex) => penumbra.RedrawObjectAsync(objectIndex);

    private async Task<string> ModRootAsync()
    {
        var root = await framework.RunOnFrameworkThread(penumbra.GetModDirectory).ConfigureAwait(false);
        await FrameworkThread.LeaveFrameworkThread();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new IOException("Penumbra's mod folder is unavailable.");
        root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Penumbra's mod folder can't be a linked folder.");
        return root;
    }

    /// <summary>Removes the preview and redraws the character it was on. Waits briefly when called off the framework thread.</summary>
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        gameSounds.Dispose();
        (Guid Collection, int ObjectIndex, string Folder)? current;
        lock (sync) current = shown;
        if (current is not { } last)
            return;
        try
        {
            (bool Gone, string? Error) Remove()
            {
                var removed = penumbra.RemoveTemporaryModOnFramework(Tag, last.Collection, Priority);
                if (removed.Gone)
                    penumbra.RedrawObjectOnFramework(last.ObjectIndex);
                return removed;
            }
            (bool Gone, string? Error) result = framework.IsInFrameworkUpdateThread ? Remove()
                : framework.RunOnFrameworkThread(Remove) is var task && task.Wait(TimeSpan.FromSeconds(2)) ? task.Result : (false, "Timed out.");
            if (result.Gone)
                TryDelete(last.Folder);
            else
                log.Warning($"Could not remove the item effect preview while unloading: {result.Error}");
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not remove the item effect preview while unloading; the next load removes it.");
        }
    }
}
