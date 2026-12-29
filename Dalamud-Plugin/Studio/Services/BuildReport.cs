using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services;

internal enum BuildOutcome { Ok, Skipped, Failed }

internal enum BuildCategory { Model, Texture, Variant, Material, Meta, Animation, Effect, File }

/// <summary>
/// The effect an item's set-up gives it, as it is written: the file under the set's effect number, the
/// other files a library effect needs, and the item's default IMC row with the number in it (the variant
/// rows are the request's <see cref="ItemBuildRequest.ImcOverrides"/>).
/// </summary>
internal sealed class ItemEffectBuild
{
    /// <summary>The effect number the item's rows name.</summary>
    public required byte Number { get; init; }

    /// <summary>Where the effect file goes: the set's effect folder, under <see cref="Number"/>.</summary>
    public required string GamePath { get; init; }

    /// <summary>The effect file on disk; empty for a game effect.</summary>
    public string SourcePath { get; init; } = string.Empty;

    /// <summary>The game effect it is a copy of; empty for a file.</summary>
    public string GameSource { get; init; } = string.Empty;

    /// <summary>A game effect's bytes for a build, whose worker reads no game data; null in a mod window, where the writer reads them.</summary>
    public byte[]? Content { get; init; }

    /// <summary>The other files a library effect needs: game path to the file on disk.</summary>
    public IReadOnlyDictionary<string, string> Files { get; init; } = new Dictionary<string, string>();

    /// <summary>The item's default row (variant 0): the place's own, with the number in it.</summary>
    public ModImcOverride? DefaultRow { get; init; }

    /// <summary>Why the effect can't be written, for the user; null when it can. Nothing of it is written then.</summary>
    public string? Problem { get; init; }

    /// <summary>The effect's name for the report.</summary>
    public string Label { get; init; } = string.Empty;
}

/// <summary>
/// One file (or one attempted file) the build produced. <see cref="SubjectKey"/>/<see cref="ItemName"/>
/// are 0/empty for pack-level entries (meta.json) that don't belong to any one item.
/// </summary>
internal sealed record BuildEntry(
    BuildOutcome  Outcome,
    BuildCategory Category,
    string        Label,
    string?       GamePath,
    string?       Detail,
    Target?       Source,
    uint          SubjectKey,
    string        ItemName);

/// <summary>Everything one item contributes to a build: its own models, materials and game-data lookups.</summary>
internal sealed class ItemBuildRequest
{
    /// <summary>Where the item goes in the mod (see <see cref="PackPlace"/>): its metadata, and its files unless they say otherwise.</summary>
    public string                           Option             { get; init; } = PackPlace.Default;

    public required PortSubject             Subject            { get; init; }
    public required List<RaceModelEntry>    Models             { get; init; }
    public required List<MaterialSetup>     Materials          { get; init; }
    public required List<ModelMaterialSlot> ModelMaterialSlots { get; init; }

    // Game data the build needs, read on the render thread before the worker starts, so
    // the worker only touches files on disk and never the game's data files.
    public required HashSet<RaceGender>     NativeRaces        { get; init; }

    /// <summary>
    /// Native races whose own vanilla model the user switched off (gear): their Eqdp entry loses the
    /// slot's model and material bits, so they fall back to another race's model, like a race without one.
    /// </summary>
    public IReadOnlyList<RaceGender>        VanillaModelsOff   { get; init; } = Array.Empty<RaceGender>();

    /// <summary>
    /// The races a copy of each material is written for: for gear one per gender, named after that
    /// gender's base race, plus any race the game gives a material of its own; for hair every
    /// configured race; for anything else a single entry. Resolved on the render thread because the
    /// gear case reads the game's Eqdp tables.
    /// </summary>
    public IReadOnlyList<RaceGender?>       MaterialRaces      { get; init; } = new RaceGender?[] { null };

    /// <summary>
    /// The game's own Eqdp entry per race code, for this item's slot and set id. The build adds what
    /// it needs on top of these, and writes nothing where the game already grants it.
    /// </summary>
    public IReadOnlyDictionary<string, ushort> VanillaEqdp     { get; init; } = new Dictionary<string, ushort>();

    /// <summary>
    /// The race each model's materials are looked up under, by the model's own race code — what
    /// every model this build writes has to reference. Resolved on the render thread; a race that is
    /// missing here falls back to itself.
    /// </summary>
    public IReadOnlyDictionary<string, RaceGender> MaterialRaceByModel { get; init; } = new Dictionary<string, RaceGender>();

    /// <summary>
    /// What each copy of another item's material made dyeable is made dyeable from, by its index in <see cref="Materials"/>:
    /// the original's source, so the copy's colour table matches the original's index. Resolved on the render thread.
    /// </summary>
    public IReadOnlyDictionary<int, DyeableBuildSource> SharedDyeables { get; init; } = new Dictionary<int, DyeableBuildSource>();

    /// <summary>
    /// Every IMC variant of the item pointed at v0001 (with an effect and no materials, at its own folder, the effect number in it):
    /// written when the item has materials or an effect, and read for its part toggle group either way.
    /// </summary>
    public List<ModImcOverride>?            ImcOverrides       { get; init; }

    /// <summary>The effect set up for the item (gear), or null.</summary>
    public ItemEffectBuild?                 Effect             { get; init; }

    /// <summary>Whether the item's IMC rows are written: it has materials, or an effect that can be written.</summary>
    public bool WritesImc => ImcOverrides != null && (Materials.Count > 0 || Effect is { Problem: null });

    /// <summary>The IMC rows to write: the default row an effect adds, then every variant's; none when <see cref="WritesImc"/> is false.</summary>
    public IReadOnlyList<ModImcOverride> ImcRows
        => !WritesImc ? [] : Effect is { Problem: null, DefaultRow: { } row } ? [row, .. ImcOverrides!] : ImcOverrides!;

    /// <summary>Equipment parameters the user changed from the game's own (gear only).</summary>
    public ModEqpOverride?                  EqpOverride        { get; init; }

    /// <summary>The set's equipment parameters for the slots the item covers (see <see cref="ItemMeta.CoveredEqp"/>).</summary>
    public IReadOnlyList<ModEqpOverride>    CoveredEqp         { get; init; } = Array.Empty<ModEqpOverride>();

    /// <summary>Extra skeleton entries the user set per race (hair only).</summary>
    public List<ModEstOverride>?            EstOverrides       { get; init; }

    /// <summary>What each place with metadata of its own for the item writes there (see <see cref="ItemMeta.InPlaces"/>).</summary>
    public IReadOnlyList<PlaceMetaBuild>    MetaInPlaces       { get; init; } = Array.Empty<PlaceMetaBuild>();

    /// <summary>
    /// The attribute names of the item's model files (gear), for its part toggle group. Live saving
    /// reads them from here; a build reads its own copies on the worker.
    /// </summary>
    public IReadOnlyCollection<string>      PartAttributes     { get; init; } = Array.Empty<string>();

    /// <summary>How the part toggle group of the item's model is set up (gear; see <see cref="PortSession.PartsSetup"/>); null for the default.</summary>
    public PartToggleSetup?                 Parts              { get; init; }

    /// <summary>
    /// The name of the item the Parts group of the item's model is named after (see <see cref="PartToggleGroups.NamingItem"/>), so every
    /// item of the model gives the group one name; empty for the item's own.
    /// </summary>
    public string                           PartsItemName      { get; set; } = string.Empty;

    /// <summary>
    /// The vanilla model each race whose entry is set to "dummy" builds its placeholder from,
    /// keyed by race code. Read on the render thread, since the worker never touches game data.
    /// </summary>
    public IReadOnlyDictionary<string, VanillaModelInfo> DummyBases { get; init; }
        = new Dictionary<string, VanillaModelInfo>();

    /// <summary>The game path of each of <see cref="DummyBases"/>, by race code.</summary>
    public IReadOnlyDictionary<string, string> DummyBasePaths { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Vanilla materials to clone for materials whose shader has no bundled preset, keyed by
    /// <see cref="BuildRequest.TemplateKey"/>. A missing or null entry means "none found".
    /// </summary>
    public IReadOnlyDictionary<string, (string GamePath, MtrlInfo Material)?> VanillaTemplates { get; init; }
        = new Dictionary<string, (string GamePath, MtrlInfo Material)?>();

    /// <summary>An animation item's files, each at its game path (planned on the render thread with the PAP load table); null for other items.</summary>
    public IReadOnlyList<Animation.AnimationFilePlan>? AnimationFiles { get; init; }
}

/// <summary>The EQP and skeleton rows one place sets for an item itself, written into that place's part of the mod.</summary>
internal sealed record PlaceMetaBuild(string Place, ModEqpOverride? Eqp, IReadOnlyList<ModEstOverride> Est)
{
    /// <summary>As <see cref="ItemBuildRequest.CoveredEqp"/>, for this place.</summary>
    public IReadOnlyList<ModEqpOverride> CoveredEqp { get; init; } = [];
}

/// <summary>
/// Writes a custom hair skeleton for the model at <paramref name="modelRelativePath"/> of a mod just written: the
/// skeleton and physics files, their keys and the hair EST entries. Called on the build's worker, which it may
/// block while the framework thread does the Havok work. Returns the skeleton ID, or null when it wasn't
/// written, and the notes and warnings to show.
/// </summary>
internal delegate (int? SkeletonId, IReadOnlyList<string> Notes) HairSkeletonBuild(
    InstantEdit.Services.Skeletons.HairSkeletonRequest rig, string modFolder, string modDirectory, string modelRelativePath);

/// <summary>
/// Everything the build worker needs to write one combined mod from every item in the
/// modpack, deep-copied from the session on the render thread.
/// </summary>
internal sealed class BuildRequest
{
    public required string ModRoot         { get; init; }

    /// <summary>The mod's folder name (made safe for a folder, see <see cref="PortSession.SanitizeFolderName"/>).</summary>
    public required string ModName         { get; init; }
    public required string PluginDirectory { get; init; }

    /// <summary>The mod's name as the user typed it, for meta.json. Empty means <see cref="ModName"/>.</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>The mod folder the build makes: one that does not exist yet, or <see cref="Replaces"/>'s.</summary>
    public string ModPath => System.IO.Path.Combine(ModRoot, ModName);

    /// <summary>The mod this modpack's last build made at <see cref="ModPath"/>, for "Build again"; null for a new mod.</summary>
    public BuiltModFolder? Replaces { get; init; }

    /// <summary>
    /// Where converted textures are kept between builds, so the same images are not compressed
    /// again every time (see <see cref="TextureCache"/>). Empty disables the cache.
    /// </summary>
    public string CacheDirectory { get; init; } = string.Empty;

    /// <summary>
    /// Who converts the textures. Null falls back to the encoder bundled with this plugin, which is
    /// managed code and far slower at BC7 than the native one Penumbra offers.
    /// </summary>
    public TextureConversion? ConvertTexture { get; init; }

    /// <summary>Penumbra's conversion for Auto, which encodes and checks a texture before it picks the format. Null leaves Auto textures uncompressed.</summary>
    public InstantEdit.Services.TextureCompression.TexConvert? CheckTexture { get; init; }
    public required ModMetaInfo Meta       { get; init; }
    public required List<ItemBuildRequest> Items { get; init; }

    /// <summary>The mod's groups of options. Every model, material and texture of <see cref="Items"/> says which option it goes into (resolved).</summary>
    public List<PackGroup> Groups { get; init; } = new();

    /// <summary>The default files' loose files, swaps and metadata entries; an option's are on it.</summary>
    public PackExtras Extras { get; init; } = new();

    /// <summary>
    /// Builds a hair model's custom skeleton into the written mod (see <see cref="ModBuilder"/>); null leaves every
    /// hair on the skeleton its item sets.
    /// </summary>
    public HairSkeletonBuild? HairSkeletons { get; init; }

    public static string TemplateKey(string materialName, RaceGender? race) => $"{materialName}|{race?.RaceCode}";
}

/// <summary>An immutable progress snapshot; the worker swaps in a new one per step.</summary>
internal sealed record BuildProgress(int Done, int Total, string Current)
{
    public float Fraction => Total <= 0 ? 0f : Math.Clamp(Done / (float)Total, 0f, 1f);
}

/// <summary>The structured result of one build: one mod made from every item that was in the pack.</summary>
internal sealed class BuildReport
{
    public required string ModName      { get; init; }
    public required string ModPath      { get; init; }
    public required string ItemsSummary { get; init; }

    public List<BuildEntry> Entries { get; } = new();

    public int VariantGroups  { get; set; }
    public int EqdpOverrides  { get; set; }
    public int ImcOverrides   { get; set; }
    public int EqpOverrides   { get; set; }
    public int EstOverrides   { get; set; }

    public TimeSpan Duration  { get; set; }
    public bool     Cancelled { get; set; }

    /// <summary>Set when the build stopped on an exception rather than a per-file failure.</summary>
    public string? FatalError { get; set; }

    /// <summary>
    /// Filled in on the render thread after the worker finishes: Penumbra's answer to adding the new mod.
    /// </summary>
    public PenumbraApiEc? AddModResult { get; set; }

    /// <summary>The build took the place of the mod built before (<see cref="BuildRequest.Replaces"/>).</summary>
    public bool Replaced { get; set; }

    /// <summary>
    /// Which item <see cref="Add"/> should tag new entries with — set by the builder before
    /// processing each item's files, so every helper method doesn't need its own item parameter.
    /// </summary>
    public uint   CurrentSubjectKey { get; set; }
    public string CurrentItemName   { get; set; } = string.Empty;

    public int Ok      => Entries.Count(e => e.Outcome == BuildOutcome.Ok);
    public int Skipped => Entries.Count(e => e.Outcome == BuildOutcome.Skipped);
    public int Failed  => Entries.Count(e => e.Outcome == BuildOutcome.Failed);

    public bool Succeeded => FatalError == null && !Cancelled && Failed == 0;

    public bool RegisteredWithPenumbra => AddModResult is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged;

    public void Add(BuildOutcome outcome, BuildCategory category, string label, string? gamePath = null,
        string? detail = null, Target? source = null)
        => Entries.Add(new BuildEntry(outcome, category, label, gamePath, detail, source, CurrentSubjectKey, CurrentItemName));

    /// <summary>One-line result, as shown at the top of the report.</summary>
    public string Summary()
    {
        var sb = new StringBuilder();
        if (FatalError != null)
            sb.Append("Build stopped: ").Append(FatalError).Append(". ");
        else if (Cancelled)
            sb.Append("Build cancelled. ");

        sb.Append($"{Ok} written, {Skipped} skipped, {Failed} failed");
        if (VariantGroups > 0) sb.Append($" · {VariantGroups} option group(s)");
        if (EqdpOverrides > 0) sb.Append($" · {EqdpOverrides} race override(s)");
        if (ImcOverrides  > 0) sb.Append($" · {ImcOverrides} dye-variant override(s)");
        if (EqpOverrides  > 0) sb.Append($" · {EqpOverrides} equipment parameter(s)");
        if (EstOverrides  > 0) sb.Append($" · {EstOverrides} skeleton entr{(EstOverrides == 1 ? "y" : "ies")}");
        sb.Append($" · {Duration.TotalSeconds:0.0}s");
        return sb.ToString();
    }

    /// <summary>The whole report as plain text, for the copy button and the log.</summary>
    public string ToClipboardText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"XIV Instant Edit build — {ItemsSummary}");
        sb.AppendLine($"Mod: {ModName}");
        sb.AppendLine($"Folder: {ModPath}");
        sb.AppendLine(Summary());
        if (AddModResult != null)
            sb.AppendLine(RegisteredWithPenumbra
                ? "Registered with Penumbra."
                : $"Penumbra did not register the mod ({AddModResult}). Rediscover mods in Penumbra.");
        sb.AppendLine();

        foreach (var itemGroup in Entries.GroupBy(e => (e.SubjectKey, e.ItemName)))
        {
            if (!string.IsNullOrEmpty(itemGroup.Key.ItemName))
                sb.AppendLine($"== {itemGroup.Key.ItemName} ==");

            foreach (var group in itemGroup.GroupBy(e => e.Category))
            {
                sb.AppendLine($"[{group.Key}]");
                foreach (var e in group)
                {
                    var tag = e.Outcome switch
                    {
                        BuildOutcome.Ok      => "ok     ",
                        BuildOutcome.Skipped => "skipped",
                        _                    => "FAILED ",
                    };
                    sb.Append("  ").Append(tag).Append("  ").Append(e.GamePath ?? e.Label);
                    if (!string.IsNullOrEmpty(e.Detail))
                        sb.Append("  — ").Append(e.Detail);
                    sb.AppendLine();
                }
            }
        }
        return sb.ToString();
    }
}
