using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.TestSupport;
using InstantEdit.Ui;
using static InstantEdit.TestSupport.Assertions;

static byte[] MinimalMaterial(string texturePath, ushort flags, ushort dataSetSize = 0)
{
    var shader = Encoding.UTF8.GetBytes("character.shpk\0");
    var texture = Encoding.UTF8.GetBytes(texturePath + "\0");
    var strings = shader.Concat(texture).ToArray();
    var bytes = new byte[16 + 4 + strings.Length + dataSetSize + 12];
    BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), 0x0103u);
    BitConverter.TryWriteBytes(bytes.AsSpan(4, 2), (ushort)bytes.Length);
    BitConverter.TryWriteBytes(bytes.AsSpan(6, 2), dataSetSize);
    BitConverter.TryWriteBytes(bytes.AsSpan(8, 2), (ushort)strings.Length);
    BitConverter.TryWriteBytes(bytes.AsSpan(10, 2), (ushort)0);
    bytes[12] = 1;
    BitConverter.TryWriteBytes(bytes.AsSpan(16, 2), (ushort)shader.Length);
    BitConverter.TryWriteBytes(bytes.AsSpan(18, 2), flags);
    strings.CopyTo(bytes, 20);
    return bytes;
}

static byte[] MinimalModel(params string[] materials)
{
    var strings = materials.SelectMany(value => Encoding.UTF8.GetBytes(value + "\0")).ToArray();
    var bytes = new byte[68 + 8 + strings.Length];
    BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), 0x01000006u);
    BitConverter.TryWriteBytes(bytes.AsSpan(14, 2), checked((ushort)materials.Length));
    BitConverter.TryWriteBytes(bytes.AsSpan(68, 2), checked((ushort)materials.Length));
    BitConverter.TryWriteBytes(bytes.AsSpan(72, 4), checked((uint)strings.Length));
    strings.CopyTo(bytes, 76);
    return bytes;
}

static byte[] ModelWithMeshes(
    IReadOnlyList<string> materials,
    params (ushort MaterialIndex, ushort VertexCount, uint IndexCount)[] meshes) =>
    ModelWithOrphanStrings(materials, [], meshes);

// Orphans go into the string table ahead of the materials without a material slot,
// the way tools that delete mesh groups leave an unused material name behind.
static byte[] ModelWithOrphanStrings(
    IReadOnlyList<string> materials,
    IReadOnlyList<string> orphans,
    params (ushort MaterialIndex, ushort VertexCount, uint IndexCount)[] meshes)
{
    const int fileHeaderSize = 68;
    const int stringHeaderSize = 8;
    const int meshHeaderSize = 56;
    const int lodSize = 60;
    const int meshSize = 36;
    var strings = orphans.Concat(materials).SelectMany(value => Encoding.UTF8.GetBytes(value + "\0")).ToArray();
    var stringOffsets = new int[materials.Count];
    var stringOffset = orphans.Sum(value => Encoding.UTF8.GetByteCount(value) + 1);
    for (var index = 0; index < materials.Count; index++)
    {
        stringOffsets[index] = stringOffset;
        stringOffset += Encoding.UTF8.GetByteCount(materials[index]) + 1;
    }

    var model = new byte[fileHeaderSize + stringHeaderSize + strings.Length + meshHeaderSize +
                         3 * lodSize + meshes.Length * meshSize + materials.Count * 4];
    BitConverter.TryWriteBytes(model.AsSpan(0, 4), 0x01000006u);
    BitConverter.TryWriteBytes(model.AsSpan(14, 2), checked((ushort)materials.Count));

    var stringsHeader = fileHeaderSize;
    BitConverter.TryWriteBytes(model.AsSpan(stringsHeader, 2), checked((ushort)(orphans.Count + materials.Count)));
    BitConverter.TryWriteBytes(model.AsSpan(stringsHeader + 4, 4), checked((uint)strings.Length));
    strings.CopyTo(model, stringsHeader + stringHeaderSize);

    var meshHeader = stringsHeader + stringHeaderSize + strings.Length;
    BitConverter.TryWriteBytes(model.AsSpan(meshHeader + 4, 2), checked((ushort)meshes.Length));
    BitConverter.TryWriteBytes(model.AsSpan(meshHeader + 10, 2), checked((ushort)materials.Count));
    model[meshHeader + 22] = 1;

    var meshTable = meshHeader + meshHeaderSize + 3 * lodSize;
    for (var index = 0; index < meshes.Length; index++)
    {
        var mesh = meshes[index];
        var offset = meshTable + index * meshSize;
        BitConverter.TryWriteBytes(model.AsSpan(offset, 2), mesh.VertexCount);
        BitConverter.TryWriteBytes(model.AsSpan(offset + 4, 4), mesh.IndexCount);
        BitConverter.TryWriteBytes(model.AsSpan(offset + 8, 2), mesh.MaterialIndex);
    }

    var materialTable = meshTable + meshes.Length * meshSize;
    for (var index = 0; index < stringOffsets.Length; index++)
        BitConverter.TryWriteBytes(model.AsSpan(materialTable + index * 4, 4), checked((uint)stringOffsets[index]));
    return model;
}

static void CheckSessionStore(string testRoot)
{
    var storeRoot = Path.Combine(testRoot, "ContextStore");
    var storeNow = DateTimeOffset.Parse("2026-09-04T10:00:00Z");
    var storedCapability = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    var storedContext = new PersistedExportContext
    {
        Version = 3,
        ContextId = "stored-context",
        ImportId = "stored-import",
        Capability = storedCapability,
        GamePath = "chara/equipment/e0001/model/c0101e0001_top.mdl",
        SourceKind = InstantEditImportContext.GameSource,
        ResolvedGamePath = "chara/equipment/e0001/model/c0101e0001_top.mdl",
        DestinationState = InstantEditImportContext.NewModRequiredDestination,
        ObjectIndex = 1,
        CallbackPort = 42428,
        LastTouchedAtUtc = storeNow,
    };
    var firstStore = new ExportContextSessionStore(storeRoot, Guid.NewGuid().ToString("N"), now: storeNow);
    firstStore.Load(storeNow);
    firstStore.Persist([storedContext], storeNow);
    File.WriteAllText(Path.Combine(storeRoot, "Contexts", $"{Guid.NewGuid():N}.json"), "{ malformed");
    var secondStore = new ExportContextSessionStore(storeRoot, Guid.NewGuid().ToString("N"), now: storeNow.AddMinutes(1));
    Require(secondStore.Load(storeNow.AddMinutes(1)).Single().ContextId == storedContext.ContextId,
        "context session store ignores malformed files and replays valid upserts");
    secondStore.Persist([], storeNow.AddMinutes(1));
    var thirdStore = new ExportContextSessionStore(storeRoot, Guid.NewGuid().ToString("N"), now: storeNow.AddMinutes(2));
    Require(thirdStore.Load(storeNow.AddMinutes(2)).Count == 0,
        "newer context tombstones win across session files");
    var expiredStore = new ExportContextSessionStore(Path.Combine(testRoot, "ExpiredStore"),
        Guid.NewGuid().ToString("N"), now: storeNow);
    expiredStore.Load(storeNow);
    expiredStore.Persist([storedContext with { LastTouchedAtUtc = storeNow.AddDays(-31) }], storeNow);
    var expiryReader = new ExportContextSessionStore(Path.Combine(testRoot, "ExpiredStore"),
        Guid.NewGuid().ToString("N"), now: storeNow);
    Require(expiryReader.Load(storeNow).Count == 0,
        "inactive context records expire after 7 days");

    // 1.2.x kept contexts in the managed cache. A temp cleaner that removed only the
    // ownership marker left Contexts behind, and the non-empty unmarked cache then
    // stopped the plugin from loading.
    var legacyBase = Path.Combine(testRoot, "LegacyCacheBase");
    var legacyCache = TextureFiles.CacheRootFor(legacyBase);
    var legacyStore = new ExportContextSessionStore(legacyCache, Guid.NewGuid().ToString("N"), now: storeNow);
    legacyStore.Load(storeNow);
    legacyStore.Persist([storedContext], storeNow);
    File.WriteAllText(Path.Combine(legacyCache, "Contexts", $".{Guid.NewGuid():N}.{Guid.NewGuid():N}.tmp"), "{");
    Require(!File.Exists(Path.Combine(legacyCache, ".instant-edit-cache.json")),
        "legacy fixture reproduces a cache without its ownership marker");
    var migratedConfig = Path.Combine(testRoot, "MigratedConfig");
    Require(ExportContextSessionStore.ImportLegacy(legacyCache, migratedConfig) == 1,
        "legacy context sessions move out of the cache");
    Require(!Directory.Exists(Path.Combine(legacyCache, "Contexts")),
        "the emptied legacy Contexts folder is removed along with interrupted writes");
    Require(TextureFiles.EnsureCacheRoot(legacyBase) == legacyCache,
        "the cache re-establishes its ownership marker once legacy contexts have moved");
    var migratedStore = new ExportContextSessionStore(migratedConfig, Guid.NewGuid().ToString("N"), now: storeNow);
    Require(migratedStore.Load(storeNow).Single().ContextId == storedContext.ContextId,
        "migrated contexts load from the config folder");
    Require(ExportContextSessionStore.ImportLegacy(legacyCache, migratedConfig) == 0,
        "migration is a no-op once the cache holds no contexts");

}

// A save still waiting to persist when the plugin unloads used to save an empty list, which the
// session store records as every context deleted.
static void CheckDisposeDuringSave()
{
    const string path = "chara/equipment/e0001/model/c0101e0001_top.mdl";
    var saves = new List<IReadOnlyList<PersistedExportContext>>();
    using var firstSaveHeld = new ManualResetEventSlim();
    using var releaseFirstSave = new ManualResetEventSlim();
    var registry = new ExportContextRegistry("dispose-race", persist: contexts =>
    {
        bool first;
        lock (saves)
        {
            saves.Add(contexts);
            first = saves.Count == 1;
        }
        if (first)
        {
            firstSaveHeld.Set();
            releaseFirstSave.Wait(TimeSpan.FromSeconds(10));
        }
    });
    void Save()
    {
        try { registry.CreateGameContext(path, path, 0, 42428); }
        catch (ObjectDisposedException) { }
    }
    var firstThread = new Thread(Save);
    firstThread.Start();
    Require(firstSaveHeld.Wait(TimeSpan.FromSeconds(10)), "dispose race: the first save reaches its persist callback");
    var secondThread = new Thread(Save);
    secondThread.Start();
    // The second save has added its context and now waits for the first save to finish.
    Require(SpinWait.SpinUntil(() => (secondThread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, 10000),
        "dispose race: the second save waits behind the first");
    registry.Dispose();
    releaseFirstSave.Set();
    firstThread.Join();
    secondThread.Join();
    lock (saves)
        Require(saves.Count == 1 && saves.All(saved => saved.Count > 0),
            "dispose race: a save that runs after the plugin unloads saves nothing rather than an empty list");
}

var testRoot = Path.Combine(Path.GetTempPath(), "InstantEditExportContextRegression", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testRoot);
try
{
    Scenarios.Run(ResultCodeScenarios.Run);
    Scenarios.Run(HouseRuleScenarios.Run);
    Scenarios.Run(() => CacheFolderScenarios.Run(testRoot));
    Scenarios.Run(() => HistoryLogScenarios.Run(testRoot));
    Scenarios.Run(HistoryEntryScenarios.Run);
    Scenarios.Run(() => ItemEffectScenarios.Run(testRoot));
    Scenarios.Run(() => HistoryImportScenarios.Run(testRoot));
    Scenarios.Run(HistoryPlannerScenarios.Run);
    Scenarios.Run(() => HistoryUndoScenarios.Run(testRoot));
    Scenarios.Run(() => HistoryUndoerScenarios.Run(testRoot));
    Scenarios.Run(() => GroupShrinkReloadScenarios.Run(testRoot));
    Scenarios.Run(() => VariantExportScenarios.Run(testRoot));
    Scenarios.Run(() => SizesExportScenarios.Run(testRoot));
    Scenarios.Run(() => RaceExportScenarios.Run(testRoot));
    Scenarios.Run(() => EstEntryScenarios.Run(testRoot));
    Scenarios.Run(() => HairSkeletonScenarios.Run(testRoot));
    Scenarios.Run(() => HairPhysicsScenarios.Run());
    Scenarios.Run(() => CheckSessionStore(testRoot));
    Scenarios.Run(CheckDisposeDuringSave);
    Scenarios.Run(() => SelectorStabilityScenarios.Run(testRoot));
    Scenarios.Run(() => SourceModIdentityScenarios.Run(testRoot));
    Scenarios.Run(() => ModHandoffScenarios.Run(testRoot));
    Scenarios.Run(() => ModHandoffScenarios.RunCopies(testRoot));
    Scenarios.Run(() => ModPasteScenarios.Run(testRoot));
    Scenarios.Run(() => OptionMoveScenarios.Run(testRoot));
    Scenarios.Run(ModLinksScenarios.Run);
    Scenarios.Run(OptionMoveScenarios.RunReorderAndMerge);
    Scenarios.Run(OptionMoveScenarios.RunModWindow);
    Scenarios.Run(MoveInputsScenarios.Run);
    Scenarios.Run(ModFileReplaceScenarios.Run);
    Scenarios.Run(() => MaterialVariantScenarios.Run(testRoot));
    Scenarios.Run(() => ModCheckScenarios.RunReaders(testRoot));
    Scenarios.Run(() => ModCheckScenarios.RunAnalysis(testRoot));
    Scenarios.Run(() => ModCheckScenarios.RunApply(testRoot));
    Scenarios.Run(() => ModCheckScenarios.RunSession(testRoot));
    Scenarios.Run(() => ModCleanUpScenarios.RunBackups(testRoot));
    Scenarios.Run(() => ModCleanUpScenarios.RunTextures(testRoot));
    Scenarios.Run(() => ModCleanUpScenarios.RunLocations(testRoot));
    Scenarios.Run(() => ModCleanUpScenarios.RunDuplicates(testRoot));
    Scenarios.Run(() => ModCleanUpScenarios.RunShared(testRoot));
    Scenarios.Run(() => LibraryFilterScenarios.Run(testRoot));
    Scenarios.Run(() => ModLibraryScenarios.Run(testRoot));
    Scenarios.Run(FreeSetScenarios.Run);
    Scenarios.Run(LookScenarios.Run);
    Scenarios.Run(() => ModBuildScenarios.Run(testRoot));
    Scenarios.Run(BuildHandoffScenarios.Run);
    Scenarios.Run(PackStoreScenarios.Run);
    Scenarios.Run(BuildFlowScenarios.Run);
Scenarios.Run(PackExtrasScenarios.Run);
Scenarios.Run(CombiningDraftScenarios.Run);
Scenarios.Run(GroupChoiceScenarios.Run);
Scenarios.Run(SavedPackScenarios.Run);
    Scenarios.Run(DraftUndoScenarios.Run);
    Scenarios.Run(() => BuildToolScenarios.Run(testRoot));
    Scenarios.Run(() => AlphaNormalScenarios.Run(testRoot));
    Scenarios.Run(() => DiffuseNormalScenarios.Run(testRoot));
    Scenarios.Run(() => HairMaskScenarios.Run(testRoot));
    Scenarios.Run(() => GameTextureScenarios.Run(testRoot));
    Scenarios.Run(() => NormalGreenScenarios.Run(testRoot));
    Scenarios.Run(MeshMaterialScenarios.Run);
    Scenarios.Run(DyeableScenarios.Run);
    Scenarios.Run(() => BuilderDyeableScenarios.Run(testRoot));
    Scenarios.Run(() => DyeableMaskScenarios.Run(testRoot));
Scenarios.Run(DyeableEditScenarios.Run);
    Scenarios.Run(PathRuleScenarios.Run);
    Scenarios.Run(UnloadStepsScenarios.Run);
    Scenarios.Run(() => TextureCacheScenarios.Run(testRoot));
    Scenarios.Run(() => DdsAlphaScenarios.Run(testRoot));
    Scenarios.Run(() => ModCleanupMemoryScenarios.Run(testRoot));
    Scenarios.Run(() => MashupLegacyAtrScenarios.Run(testRoot));
    Scenarios.Run(() => ModelManipulationScenarios.Run(testRoot));
    Scenarios.Run(() => MashupSharedGroupScenarios.Run(testRoot));
    Scenarios.Run(() => MashupColourOptionScenarios.Run(testRoot));
    Scenarios.Run(ImporterRobustnessScenarios.Run);
    Scenarios.Run(SeamSpaceScenarios.Run);
    Scenarios.Run(FaceAsymmetryScenarios.Run);
    Scenarios.Run(MaterialReadOnlyScenarios.Run);
    Scenarios.Run(() => TextureCompressionScenarios.RunRefitRestore(testRoot));
    Scenarios.Run(() => TextureCompressionScenarios.RunHistoryRestores(testRoot));
    Scenarios.Run(MaterialEditorScenarios.RunRows);
    Scenarios.Run(MaterialEditorScenarios.RunPackages);
    Scenarios.Run(MaterialEditorScenarios.RunDocument);
    Scenarios.Run(MaterialEditorScenarios.RunSession);
    Scenarios.Run(MaterialEditorScenarios.RunRowEditing);
    Scenarios.Run(MaterialEditorScenarios.RunLive);
    Scenarios.Run(MaterialEditorScenarios.RunTablePacking);
    Scenarios.Run(MaterialEditorScenarios.RunUsage);
    Scenarios.Run(MaterialEditorScenarios.RunPresets);
    Scenarios.Run(MaterialEditorScenarios.RunDye);
    Scenarios.Run(MaterialEditorScenarios.RunLegacyConversion);
    Scenarios.Run(() => SimsImportScenarios.Run(testRoot));
    Scenarios.Run(() => PackageImportScenarios.Run(testRoot));
    Scenarios.Run(() => ReviewHardeningScenarios.Run(testRoot));
    Scenarios.Run(() => AnimationPackScenarios.Run(testRoot));
    Scenarios.Run(() => ModEditingScenarios.Run(testRoot));
    Scenarios.Run(() => AddPathPatternScenarios.Run(testRoot));
    Scenarios.Run(() => ModResourceScenarios.Run(testRoot));
    Scenarios.Run(() => ModItemReaderScenarios.Run(testRoot));
    Scenarios.Run(() => SkinTargetScenarios.Run(testRoot));
    Scenarios.Run(() => ContentsRowsScenarios.Run(testRoot));
    Scenarios.Run(NodeSceneScenarios.Run);
    Scenarios.Run(() => NodeFileSceneScenarios.Run(testRoot));
    Scenarios.Run(() => NodeSetupSceneScenarios.Run(testRoot));
    Scenarios.Run(PlacePrecedenceScenarios.Run);
    Scenarios.Run(OptionChangeScenarios.Run);
    Scenarios.Run(LiveCompileScenarios.Run);
    Scenarios.Run(() => SetupEffectScenarios.Run(testRoot));
    Scenarios.Run(CollectionActivationScenarios.Run);
    Scenarios.Run(UiViewModelScenarios.Run);
    Scenarios.Run(UiViewModelScenarios.RunEqpShowAll);
    Scenarios.Run(UiViewModelScenarios.RunEqpDefaultWrite);
    Scenarios.Run(UiViewModelScenarios.RunEqpCovered);
    Scenarios.Run(UiViewModelScenarios.RunBodyFeatures);
    Scenarios.Run(UiViewModelScenarios.RunFaceAsymmetry);
    Scenarios.Run(UiViewModelScenarios.RunLiveFocus);
    Scenarios.Run(UiViewModelScenarios.RunUnderlay);
    Scenarios.Run(UiViewModelScenarios.RunMaterialPick);
    Scenarios.Run(UiViewModelScenarios.RunClipMeasure);
    Scenarios.Run(UiViewModelScenarios.RunHistory);
    Scenarios.Run(UiViewModelScenarios.RunPhysicsNavigation);
    Scenarios.Run(UiViewModelScenarios.RunRaceLoadMenu);
    Scenarios.Run(TourScenarios.RunRunner);
    Scenarios.Run(TourScenarios.RunTargetStore);
    Scenarios.Run(TourScenarios.RunCatalog);
    Scenarios.Run(TourScenarios.RunPause);
    Scenarios.Run(TourScenarios.RunNames);
    Scenarios.Run(TourScenarios.RunTextureTour);
    Scenarios.Run(TourScenarios.RunClipPick);
    Scenarios.Run(TourScenarios.RunMenuReading);
    Scenarios.Run(TourScenarios.RunPartnerPick);
    Scenarios.Run(TourScenarios.RunVanillaOffer);
    Scenarios.Run(TourScenarios.RunOffer);
    Scenarios.Run(PartsGroupScenarios.Run);
    Scenarios.Run(OnScreenRefreshScenarios.Run);
    Scenarios.Run(AnimationRowScenarios.Run);
    Scenarios.Run(() => PainterScenarios.Run(testRoot));
    Scenarios.Run(TextureEditorScenarios.Run);
    Scenarios.Run(() => GameFileScenarios.Run(testRoot));
    Scenarios.Run(() => ToolSetupScenarios.Run(testRoot));
    Scenarios.Run(ComponentVersionScenarios.Run);
    Scenarios.Run(ContextProtocolScenarios.Run);
    Scenarios.Run(() => NeckSeamScenarios.Run(testRoot));
    Scenarios.Run(() => PreviewModScenarios.Run(testRoot));
    Scenarios.Run(() => TextureCompressionScenarios.Run(testRoot));
    Scenarios.Run(() => HairRefitScenarios.Run(testRoot));
    Scenarios.Run(() => BodySeamScenarios.Run(testRoot));
    Scenarios.Run(() => SkinToneScenarios.Run(testRoot));
    Scenarios.Run(() => RacialScalingScenarios.Run(testRoot));
    Scenarios.Run(HeelsOffsetScenarios.Run);
    Scenarios.Run(() => BodyPartScenarios.Run(testRoot));
    Scenarios.Run(() => ModelPartsScenarios.Run(testRoot));
    Scenarios.Run(CharacterSendScenarios.Run);
    Scenarios.Run(ImportReportScenarios.Run);
    Scenarios.Run(ImportReportScenarios.RunRequestReading);
    Scenarios.Run(() => ActorLabelScenarios.Run(testRoot));
    Scenarios.Run(() => PhysicsScenarios.Run(testRoot));
    Scenarios.Run(() => HeadTrackingScenarios.Run(testRoot));
    Scenarios.Run(() => TextureCopyScenarios.Run(testRoot));
    Scenarios.Run(() => DataContainerScenarios.Run(testRoot));
    Scenarios.Run(() => ModWriteFaultScenarios.Run(testRoot));
    Scenarios.Run(() => SupportScenarios.Run(testRoot));
    await Scenarios.RunAsync(() => CheckExportContextsAsync(testRoot));
}
finally
{
    if (Directory.Exists(testRoot))
        Directory.Delete(testRoot, true);
}

return Scenarios.Finish("Export-context regressions");

static async Task CheckExportContextsAsync(string testRoot)
{
    // ---- Backup safety, export-context authorization, and revocation ----
    var originalRoot = Path.Combine(testRoot, "OriginalMod");
    var originalParent = Path.Combine(originalRoot, "Files", "models");
    Directory.CreateDirectory(originalParent);
    var originalTarget = Path.Combine(originalParent, "item.mdl");
    File.WriteAllBytes(originalTarget, [1, 2, 3]);
    const string relative = "Files/models/item.mdl";
    var backupStore = new ModelBackupStore(Path.Combine(testRoot, "PluginConfig"));
    var adjacentBackup = originalTarget + ".bak";
    File.WriteAllBytes(adjacentBackup, [9]);
    var managedBackup = backupStore.Create(originalTarget, "registered-mod", relative);
    var otherBackupTarget = backupStore.Describe("registered-mod", "Files/models/other.mdl");
    Require(!PathRules.IsPathWithin(managedBackup, originalRoot) &&
            Path.GetDirectoryName(managedBackup) != otherBackupTarget.Directory,
        "managed Quick Export backups live outside mods and remain target-isolated");
    var oldBackup = Path.Combine(Path.GetDirectoryName(managedBackup)!,
        "item.mdl.20200101T000000.000000Z.bak");
    File.Move(managedBackup, oldBackup);
    backupStore.Cleanup();
    Require(!File.Exists(oldBackup) && File.Exists(adjacentBackup),
        "7-day managed cleanup preserves existing adjacent backups");
    var capability = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    var saved = new PersistedExportContext
    {
        ContextId = "old-context",
        ImportId = "old-import",
        Capability = capability,
        GamePath = "chara/equipment/e0001/model/c0101e0001_top.mdl",
        ObjectIndex = 7,
        TargetFilePath = originalTarget,
        TargetFolder = originalParent,
        SourceModDirectory = "registered-mod",
        SourceModName = "Registered Mod",
        SourceModRootPath = originalRoot,
        TargetRelativePath = relative,
        CallbackPort = 42428,
    };

    IReadOnlyList<PersistedExportContext> persisted = [];
    using var registry = new ExportContextRegistry(
        "current-plugin",
        [saved],
        contexts => persisted = contexts);

    Require(registry.TryReattach(
        saved.ContextId, saved.ImportId, saved.Capability, 42428,
        out var reattached, out var reattachCode),
        "legacy persisted contexts remain authorized during migration");
    Require(reattachCode == ResultCode.ContextReattached && reattached is not null,
        "reattach returns the authoritative context");
    Require(reattached?.TargetRelativePath == relative,
        "persisted contexts retain their durable target-relative path");
    Require(persisted.Single().LastTouchedAtUtc > saved.LastTouchedAtUtc,
        "authenticated reattachment refreshes context activity");
    Require(reattached is { Version: 3, SourceKind: InstantEditImportContext.ModSource,
            DestinationState: InstantEditImportContext.ReadyDestination } &&
            reattached.ResolvedGamePath == saved.GamePath,
        "persisted v1 contexts normalize to ready v3 mod contexts");

    var exportFile = Path.Combine(testRoot, "export.mdl");
    File.WriteAllBytes(exportFile, [4, 5, 6]);
    var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(exportFile)));
    Require(registry.TryBeginExport(
        "current-plugin", saved.ContextId, "same-export", capability,
        exportFile, 3, hash, out var first, out _),
        "the first export id is reserved");
    Require(first is { IsOwner: true }, "the first request owns the write");
    Require(registry.TryGetExportStatus(
        "current-plugin", saved.ContextId, "same-export", capability,
        out var pending, out var pendingCode) && pending is { IsCompleted: false } && pendingCode == ResultCode.ExportPending,
        "status lookup reports an in-flight export without repeating it");

    var receipt = new ExportReceipt(true, ResultCode.ExportAppliedWithWarnings, "written", ["Player-owned redraw warning"], originalTarget);
    registry.CompleteExport(saved.ContextId, "same-export", receipt);
    Require(registry.TryGetExportStatus(
        "current-plugin", saved.ContextId, "same-export", capability,
        out var completed, out var completedCode) && completedCode == ResultCode.ExportComplete &&
        ReferenceEquals(completed!.GetAwaiter().GetResult(), receipt),
        "status lookup recovers the completed receipt");
    Require(registry.TryBeginExport(
        "current-plugin", saved.ContextId, "same-export", capability,
        exportFile, 3, hash, out var duplicate, out var duplicateCode) &&
        duplicate is { IsOwner: false } && duplicateCode == ResultCode.DuplicateExport,
        "a duplicate export id reuses its receipt and cannot perform a second write");
    Require(!registry.TryBeginExport(
        "current-plugin", saved.ContextId, "same-export", capability,
        exportFile, 3, "0" + hash[1..], out _, out var collisionCode) && collisionCode == ResultCode.DuplicateExportId,
        "an export id cannot be reused for different bytes");

    Require(registry.TryRevoke(saved.ContextId, saved.ImportId, capability, out var revokeCode) &&
        revokeCode == ResultCode.ContextRevoked,
        "authenticated context revocation succeeds");
    Require(registry.TryRevoke(saved.ContextId, saved.ImportId, capability, out _),
        "context revocation is idempotent for an already absent context");
    Require(!registry.TryAuthorizeOperation(
        "current-plugin", saved.ContextId, capability, out _, out var revokedCode) && revokedCode == ResultCode.StaleContext,
        "a revoked context cannot authorize another write");
    Require(persisted.Count == 0, "revocation is persisted");

    const string vanillaConsumer = "chara/equipment/e0002/model/c0101e0002_top.mdl";
    const string vanillaResolved = "chara/equipment/e0003/model/c0101e0003_top.mdl";
    var collectionId = Guid.NewGuid();
    var vanillaContext = registry.CreateGameContext(
        vanillaConsumer, vanillaResolved, 7, 42428, collectionId, "Player Collection");
    Require(vanillaContext is
        {
            Version: 3,
            SourceKind: InstantEditImportContext.GameSource,
            DestinationState: InstantEditImportContext.NewModRequiredDestination,
            TargetFilePath: null,
            SourceModDirectory: null,
        } && vanillaContext.GamePath == vanillaConsumer &&
        vanillaContext.ResolvedGamePath == vanillaResolved &&
        vanillaContext.TargetCollectionId == collectionId,
        "vanilla imports retain resolved and consumer paths in a pending v3 context");
    // ---- Vanilla game-context promotion and restart persistence ----
    var vanillaModRoot = Path.Combine(testRoot, "Vanilla Edit");
    var vanillaRelative = "Files/" + vanillaConsumer;
    var vanillaTarget = Path.Combine(vanillaModRoot, vanillaRelative.Replace('/', Path.DirectorySeparatorChar));
    Directory.CreateDirectory(Path.GetDirectoryName(vanillaTarget)!);
    File.WriteAllBytes(vanillaTarget, [7, 8, 9]);
    Require(registry.PromoteGameContext(
            vanillaContext.ContextId, "Vanilla Edit", "Vanilla Edit", vanillaModRoot,
            vanillaRelative, out var promotedVanilla) &&
            promotedVanilla is { DestinationState: InstantEditImportContext.ReadyDestination } &&
            promotedVanilla.TargetFilePath == vanillaTarget && persisted.Single().DestinationState ==
            InstantEditImportContext.ReadyDestination,
        "a committed vanilla mod atomically promotes and persists its writable destination");
    using (var reloadedVanillaRegistry = new ExportContextRegistry("reloaded-plugin", persisted))
    {
        Require(reloadedVanillaRegistry.TryReattach(
                vanillaContext.ContextId, vanillaContext.ImportId, vanillaContext.Capability, 42428,
                out var reloadedVanilla, out _) &&
                reloadedVanilla?.TargetFilePath == vanillaTarget &&
                reloadedVanilla.DestinationState == InstantEditImportContext.ReadyDestination,
            "a promoted vanilla context remains writable after plugin restart");
    }
    var malformedGame = PersistedExportContext.FromContext(vanillaContext) with
    {
        ResolvedGamePath = Path.Combine(testRoot, "rooted.mdl"),
    };
    using (var malformedRegistry = new ExportContextRegistry("malformed-plugin", [malformedGame]))
    {
        Require(!malformedRegistry.TryReattach(
                malformedGame.ContextId, malformedGame.ImportId, malformedGame.Capability, 42428,
                out _, out var malformedCode) && malformedCode == ResultCode.StaleContext,
            "malformed v2 game contexts with rooted resolved paths are rejected on restore");
    }

    // ---- Source-mod target resolution across custom, moved, missing, ambiguous, and unsafe roots ----
    var movedRoot = Path.Combine(testRoot, "MovedCustomRoot");
    var movedParent = Path.Combine(movedRoot, "Files", "models");
    Directory.CreateDirectory(movedParent);
    var moved = SourceMods.ResolveSourceModTargetFromRoots(
        "registered-mod", originalTarget, originalRoot, relative, movedRoot, null);
    Require(moved.Target?.FilePath == Path.Combine(movedParent, "item.mdl") && moved.Code == ResultCode.Accepted,
        "a custom or relocated registered root rebases the durable relative target");
    Require(!File.Exists(moved.Target!.FilePath),
        "a missing model file is accepted when its authorized parent still exists");

    var staleRegisteredRoot = Path.Combine(testRoot, "StaleRegisteredRoot");
    var recovered = SourceMods.ResolveSourceModTargetFromRoots(
        "registered-mod", originalTarget, originalRoot, relative, staleRegisteredRoot, null);
    Require(recovered.Target?.FilePath == originalTarget && recovered.Code == ResultCode.Accepted,
        "a disappeared registered root can recover through the captured authorized root");

    var missingRoot = Path.Combine(testRoot, "MissingParentRoot");
    Directory.CreateDirectory(missingRoot);
    var missing = SourceMods.ResolveSourceModTargetFromRoots(
        "registered-mod", originalTarget, originalRoot, relative, missingRoot, null);
    Require(missing.Target is null && missing.Code == ResultCode.DestinationMissing,
        "a missing authorized parent directory is rejected");

    var fallbackRoot = Path.Combine(testRoot, "FallbackRoot");
    Directory.CreateDirectory(Path.Combine(fallbackRoot, "Files", "models"));
    var ambiguous = SourceMods.ResolveSourceModTargetFromRoots(
        "registered-mod", originalTarget, originalRoot, relative, null, fallbackRoot);
    Require(ambiguous.Target is null && ambiguous.Code == ResultCode.DestinationAmbiguous,
        "multiple non-authoritative roots are rejected as ambiguous");

    var escaped = SourceMods.ResolveSourceModTargetFromRoots(
        "registered-mod", originalTarget, originalRoot, "../outside.mdl", movedRoot, null);
    Require(escaped.Target is null && escaped.Code == ResultCode.DestinationUnsafe,
        "relative path escapes are rejected");

    var reparseRoot = Path.Combine(testRoot, "ReparseRoot");
    var reparseFiles = Path.Combine(reparseRoot, "Files");
    var externalModels = Path.Combine(testRoot, "ExternalModels");
    Directory.CreateDirectory(reparseFiles);
    Directory.CreateDirectory(externalModels);
    try
    {
        Directory.CreateSymbolicLink(Path.Combine(reparseFiles, "models"), externalModels);
        var reparse = SourceMods.ResolveSourceModTargetFromRoots(
            "registered-mod", originalTarget, originalRoot, relative, reparseRoot, null);
        Require(reparse.Target is null && reparse.Code == ResultCode.DestinationUnsafe,
            "reparse-point destinations are rejected");
    }
    catch (UnauthorizedAccessException)
    {
        Console.WriteLine("[SKIP] reparse-point creation is not permitted on this host");
    }
    catch (PlatformNotSupportedException)
    {
        Console.WriteLine("[SKIP] reparse-point creation is not supported on this host");
    }

    // ---- Plugin-owned export staging ----
    var sourceToStage = Path.Combine(testRoot, "stage-source.mdl");
    var stageBytes = Enumerable.Range(0, 4096).Select(index => (byte)(index % 251)).ToArray();
    File.WriteAllBytes(sourceToStage, stageBytes);
    var stageHash = Convert.ToHexString(SHA256.HashData(stageBytes));
    var stageResult = await ExportServer.StageExportFileAsync(sourceToStage, stageBytes.Length, stageHash);
    Require(stageResult.Error is null && stageResult.Export is not null,
        "the plugin stages and hashes the submitted model before Penumbra work");
    File.Delete(sourceToStage);
    Require(File.ReadAllBytes(stageResult.Export!.FilePath).SequenceEqual(stageBytes),
        "the staged model remains usable after Blender deletes its source file");
    ExportServer.CleanupStagedExport(stageResult.Export);
    Require(!Directory.Exists(stageResult.Export.DirectoryPath),
        "plugin-owned staging is removed after export completion");

    // ---- On Screen resource-tree reconciliation for EST-swapped and vanilla models ----
    const string hairModel = @"D:\Mods\Hair Mod\chara\human\c0801\obj\hair\h0154\model\c0801h0154_hir.mdl";
    const string effectiveHairPath = "chara/human/c0801/obj/hair/h0154/model/c0801h0154_hir.mdl";
    var hairResolvedPaths = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
    {
        [hairModel] = new(StringComparer.OrdinalIgnoreCase) { effectiveHairPath },
    };
    var hairSource = new ResourceSource(
        ResourceSourceState.LoadedMod,
        "Loaded from: Hair Mod",
        "Hair Mod",
        "Hair Mod",
        @"D:\Mods\Hair Mod",
        "chara/human/c0801/obj/hair/h0154/model/c0801h0154_hir.mdl");
    var supplementedHair = OnScreenService.AddMissingResolvedModels(
        Array.Empty<ResourceNode>(),
        hairResolvedPaths,
        _ => hairSource);
    Require(supplementedHair is [
        {
            ResourceSection: ResourceSection.CharacterFeatures,
            SlotLabel: "Hair",
            GamePath: effectiveHairPath,
            ActualPath: hairModel,
            SourceState: ResourceSourceState.LoadedMod,
            SourceModDirectory: "Hair Mod",
        }
    ], "EST-swapped Hair Mod is restored to the Character features model list");

    var deduplicatedHair = OnScreenService.AddMissingResolvedModels(
        supplementedHair,
        hairResolvedPaths,
        _ => hairSource);
    Require(deduplicatedHair.Count == 1,
        "resource-path reconciliation does not duplicate a model already present in the tree");

    var unattributedHair = OnScreenService.AddMissingResolvedModels(
        Array.Empty<ResourceNode>(),
        hairResolvedPaths,
        path => new ResourceSource(ResourceSourceState.ExternalResolvedFile, "External file", null, null, null, path));
    Require(unattributedHair.Count == 0,
        "resource-path reconciliation does not admit models outside registered Penumbra mods");

    const string vanillaActualModel = "chara/human/c0101/obj/hair/h0001/model/c0101h0001_hir.mdl";
    const string vanillaMappedModel = "chara/human/c0201/obj/hair/h0001/model/c0201h0001_hir.mdl";
    var vanillaResolvedPaths = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
    {
        [vanillaActualModel] = new(StringComparer.OrdinalIgnoreCase) { vanillaMappedModel },
    };
    var vanillaSource = new ResourceSource(
        ResourceSourceState.GameData, "Game Data", null, null, null, vanillaActualModel);
    var supplementedVanilla = OnScreenService.AddMissingResolvedModels(
        Array.Empty<ResourceNode>(), vanillaResolvedPaths, _ => vanillaSource);
    Require(supplementedVanilla is
        [{ ActualPath: vanillaActualModel, GamePath: vanillaMappedModel,
           SourceState: ResourceSourceState.GameData }],
        "omitted vanilla models retain their resolved and consumer paths with authoritative game-data state");
    Require(OnScreenService.AddMissingResolvedModels(
            supplementedVanilla, vanillaResolvedPaths, _ => vanillaSource).Count == 1,
        "vanilla resource supplementation deduplicates the resolved and consumer path pair");

    var vanillaBranch = new ResourceNode
    {
        Type = "Container", Icon = "", Name = "Vanilla Branch", GamePath = "", ActualPath = "",
        SourceState = ResourceSourceState.SourceUnavailable, SourceLabel = "",
        SlotLabel = "Other", ResourceSection = ResourceSection.Other, SortOrder = 0,
        Children = supplementedVanilla,
    };
    var mixedBranch = vanillaBranch with
    {
        Name = "Mixed Branch",
        Children =
        [
            supplementedVanilla[0],
            supplementedHair[0],
        ],
    };
    var projectedVanilla = OnScreenService.ProjectVisibleResourceNodes([vanillaBranch], false);
    var projectedMixed = OnScreenService.ProjectVisibleResourceNodes([mixedBranch], false);
    Require(projectedVanilla.Count == 0 &&
            OnScreenService.ProjectVisibleResourceNodes([vanillaBranch], true).Count == 1 &&
            projectedMixed is [{ Children: [{ SourceState: ResourceSourceState.LoadedMod }] }] &&
            !projectedMixed.SelectMany(node => node.Children.Prepend(node))
                .Any(node => node.SourceState == ResourceSourceState.GameData),
        "the disabled visibility projection removes vanilla rows while retaining modded descendants");
    var previewed = supplementedVanilla[0] with { ActualPath = @"C:\cache\preview.mdl", SourceState = ResourceSourceState.ExternalResolvedFile, Children = [] };
    Require(OnScreenService.ProjectVisibleResourceNodes([vanillaBranch with { Children = [previewed] }], false) is [{ Children: [{ SourceState: ResourceSourceState.ExternalResolvedFile }] }],
        "a file outside every mod, as a preview's, stays listed without the game's files");

    // ---- Gear other gear hides (legs under a robe) stays loaded but isn't listed ----
    const string robeLegsModel = @"D:\Mods\Robe\chara\equipment\e6001\model\c0201e6001_dwn.mdl";
    const string robeLegsPath = "chara/equipment/e6001/model/c0201e6001_dwn.mdl";
    var robeLegsPaths = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
    {
        [robeLegsModel] = new(StringComparer.OrdinalIgnoreCase) { robeLegsPath },
    };
    var robeSource = new ResourceSource(ResourceSourceState.LoadedMod, "Loaded from: Robe", "Robe", "Robe", @"D:\Mods\Robe", robeLegsPath);
    var hiddenLegs = OnScreenService.AddMissingResolvedModels([], robeLegsPaths, _ => robeSource,
        new HashSet<string>(StringComparer.Ordinal) { InstantEdit.Services.Painter.PainterVisibility.NormalizePath(robeLegsModel) });
    Require(hiddenLegs is [{ Hidden: true, SlotLabel: "Legs" }] &&
            OnScreenService.AddMissingResolvedModels([], robeLegsPaths, _ => robeSource) is [{ Hidden: false }],
        "a supplemented model is marked hidden when other gear hides its file");
    Require(OnScreenService.ProjectVisibleResourceNodes(hiddenLegs, true).Count == 0 &&
            OnScreenService.ProjectVisibleResourceNodes([mixedBranch with { Children = [.. mixedBranch.Children, .. hiddenLegs] }], false)
                is [{ Children: [{ SourceState: ResourceSourceState.LoadedMod, Hidden: false }] }],
        "On Screen doesn't list models other gear hides, with or without game files");
    Require(OnScreenService.NormalizeActualPath(
            @"chara\human\c0101\obj\hair\h0001\model\c0101h0001_hir.mdl",
            ResourceSourceState.GameData) == vanillaActualModel &&
            ModPaths.IsSafeGamePath(vanillaActualModel),
        "Penumbra tree game-data paths normalize from FullPath backslashes into editable game paths");

    // ---- On Screen source attribution: disk-free mod index and lazy stable identifiers ----
    var attributionRoot = Path.Combine(testRoot, "AttributionMods");
    var attributionMods = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    void WriteAttributionMeta(string directory, Guid identifier)
        => File.WriteAllText(Path.Combine(attributionRoot, directory, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"] = identifier.ToString("D"),
            ["Name"] = directory,
        }.ToJsonString());
    Guid AddAttributionMod(string directory)
    {
        var identifier = Guid.NewGuid();
        Directory.CreateDirectory(Path.Combine(attributionRoot, directory));
        WriteAttributionMeta(directory, identifier);
        attributionMods[directory] = directory;
        return identifier;
    }

    for (var modIndex = 0; modIndex < 40; modIndex++)
        AddAttributionMod($"Mod {modIndex:D2}");
    var mod01Id = ModMetadata.ReadModStableIdentifierForRegression(Path.Combine(attributionRoot, "Mod 01"));
    var prefixedModId = AddAttributionMod("Mod 01 Extra");
    attributionMods[@"..\Escaped"] = "Escaped";
    var stableIdReads = new List<string>();
    var attributor = ResourceSourceAttributor.CreateForRegression(
        () => new ModListSnapshot(attributionRoot, attributionMods),
        modRoot =>
        {
            stableIdReads.Add(Path.GetFileName(modRoot));
            return ModMetadata.ReadModStableIdentifierForRegression(modRoot);
        });

    var mod01Texture = attributor.AttributionFor(Path.Combine(attributionRoot, "Mod 01", "chara", "texture.tex"));
    Require(mod01Id is not null &&
            mod01Texture is
            {
                State: ResourceSourceState.LoadedMod, ModName: "Mod 01", ModDirectory: "Mod 01",
                RelativePath: "chara/texture.tex",
            } &&
            mod01Texture.ModStableId == mod01Id &&
            stableIdReads.SequenceEqual(["Mod 01"]),
        "source attribution reads only the attributed mod's meta.json, not every installed mod's");

    var mod01Model = attributor.AttributionFor(attributionRoot.ToUpperInvariant() + "/mod 01/chara/model.mdl");
    Require(mod01Model is { State: ResourceSourceState.LoadedMod, ModDirectory: "Mod 01", RelativePath: "chara/model.mdl" } &&
            mod01Model.ModStableId == mod01Id &&
            stableIdReads.Count == 1,
        "repeat attribution within a mod reuses its identifier across path casing and separators");

    var prefixedSource = attributor.AttributionFor(Path.Combine(attributionRoot, "Mod 01 Extra", "file.mtrl"));
    Require(prefixedSource is { ModDirectory: "Mod 01 Extra", RelativePath: "file.mtrl" } &&
            prefixedSource.ModStableId == prefixedModId &&
            stableIdReads.SequenceEqual(["Mod 01", "Mod 01 Extra"]),
        "mods whose folder names share a prefix are attributed to the exact folder");

    Require(attributor.AttributionFor(Path.Combine(testRoot, "Elsewhere", "file.tex")).State ==
                ResourceSourceState.ExternalResolvedFile &&
            attributor.AttributionFor(Path.Combine(attributionRoot, "Unregistered Mod", "file.tex")).State ==
                ResourceSourceState.ExternalResolvedFile &&
            attributor.AttributionFor(Path.Combine(testRoot, "Escaped", "file.tex")).State ==
                ResourceSourceState.ExternalResolvedFile &&
            attributor.AttributionFor(attributionRoot).State == ResourceSourceState.ExternalResolvedFile &&
            attributor.AttributionFor("chara/equipment/e0001/model/c0101e0001_top.mdl").State ==
                ResourceSourceState.GameData &&
            attributor.AttributionFor(" ").State == ResourceSourceState.SourceUnavailable &&
            stableIdReads.Count == 2,
        "paths outside registered mod folders stay unattributed without reading any metadata");

    attributor.Invalidate();
    _ = attributor.AttributionFor(Path.Combine(attributionRoot, "Mod 01", "chara", "texture.tex"));
    Require(stableIdReads.Count == 2,
        "an unchanged meta.json is not re-read when the mod index is rebuilt");

    var replacementId = Guid.NewGuid();
    WriteAttributionMeta("Mod 01", replacementId);
    File.SetLastWriteTimeUtc(Path.Combine(attributionRoot, "Mod 01", "meta.json"), DateTime.UtcNow.AddMinutes(5));
    attributor.Invalidate();
    Require(attributor.AttributionFor(Path.Combine(attributionRoot, "Mod 01", "chara", "texture.tex")).ModStableId ==
                replacementId &&
            stableIdReads.Count == 3,
        "a replaced mod's new stable identifier is read once its meta.json changes");

    var failModListRead = false;
    var flakyAttributor = ResourceSourceAttributor.CreateForRegression(
        () => failModListRead ? null : new ModListSnapshot(attributionRoot, attributionMods),
        ModMetadata.ReadModStableIdentifierForRegression);
    var flakyPath = Path.Combine(attributionRoot, "Mod 02", "file.tex");
    var beforeFailedRead = flakyAttributor.AttributionFor(flakyPath);
    failModListRead = true;
    flakyAttributor.Invalidate();
    Require(beforeFailedRead.State == ResourceSourceState.LoadedMod &&
            flakyAttributor.AttributionFor(flakyPath) is { State: ResourceSourceState.LoadedMod, ModDirectory: "Mod 02" },
        "a failed Penumbra mod-list read keeps the previous source index instead of emptying it");
    Require(ResourceSourceAttributor.CreateForRegression(() => null, _ => throw new InvalidOperationException("no metadata read expected"))
                .AttributionFor(flakyPath).State == ResourceSourceState.ExternalResolvedFile,
        "without a readable mod list, rooted files are reported as external");

    // ---- On Screen resource-type classification behind the cached filters ----
    Require(ResourceKindClassifier.Classify(
                "Mdl", "chara/equipment/e0001/model/c0101e0001_top.mdl", @"D:\Mods\Mod\top.mdl") ==
                ResourceKinds.Model &&
            ResourceKindClassifier.Classify("Tex", "chara/common/texture/--sky.tex", "") == ResourceKinds.Texture &&
            ResourceKindClassifier.Classify("Resource", "vfx/common/eff/x.ATEX", null) == ResourceKinds.Texture &&
            ResourceKindClassifier.Classify("Material", "", "") == ResourceKinds.Material &&
            ResourceKindClassifier.Classify("Mtrl", "chara/equipment/e0001/material/mt_a.mtrl", null) ==
                ResourceKinds.Material &&
            ResourceKindClassifier.Classify("Shpk", "shader/sm5/shpk/skin.shpk", "") == ResourceKinds.None &&
            ResourceKindClassifier.Classify(" ", null, null) == ResourceKinds.None,
        "resource rows are classified into editable kinds as the type filters expect");
    Require(ResourceKindClassifier.ForFilter("") == ResourceKinds.Editable &&
            ResourceKindClassifier.ForFilter("Models") == ResourceKinds.Model &&
            ResourceKindClassifier.ForFilter("Textures") == ResourceKinds.Texture &&
            ResourceKindClassifier.ForFilter("Materials") == ResourceKinds.Material &&
            ResourceKindClassifier.ForFilter("Anything else") is null,
        "the Tree Structure filter admits editable kinds only, and unknown filters admit every resource");

    // ---- Export-context dependency-manifest persistence and Dalamud configuration round-tripping ----
    var manifest = new ResourceDependencyManifest
    {
        Materials =
        [
            new MaterialDependency
            {
                ModelMaterial = "/mt_test.mtrl",
                GamePath = "chara/equipment/e0001/material/v0001/mt_test.mtrl",
                Resource = new SourceResourceLocator
                {
                    Kind = "game",
                    GamePath = "chara/equipment/e0001/material/v0001/mt_test.mtrl",
                    Sha256 = new string('a', 64),
                },
                Textures = [],
            },
        ],
        Manipulations = new JsonArray
        {
            new JsonObject
            {
                ["Type"] = "Eqp",
                ["Manipulation"] = new JsonObject { ["SetId"] = 1, ["Slot"] = "Body", ["Entry"] = 7 },
            },
        },
    };
    IReadOnlyList<PersistedExportContext> manifestPersistence = [];
    using var manifestRegistry = new ExportContextRegistry(
        "manifest-plugin", persist: contexts => manifestPersistence = contexts);
    var manifestContext = manifestRegistry.CreateContext(
        effectiveHairPath, 7, "registered-mod", originalTarget, "Registered Mod", 42428,
        originalRoot, relative, manifest);
    Require(manifestContext.ResourceManifestVersion == 2 &&
            manifestContext.ResourceManifestStatus == "ready" &&
            manifestPersistence.Single().ResourceManifest?.Materials.Count == 1 &&
            manifestPersistence.Single().ResourceManifestStatus == "ready",
        "new contexts persist an exact mashup dependency manifest");
    var stableModId = Guid.NewGuid();
    var stableContext = manifestRegistry.CreateContext(
        effectiveHairPath, 7, "registered-mod", originalTarget, "Registered Mod", 42428,
        originalRoot, relative, sourceModStableId: stableModId);
    var stableContextJson = JsonNode.Parse(JsonSerializer.Serialize(stableContext))!.AsObject();
    Require(stableContext.SourceModStableId == stableModId &&
            manifestPersistence.Single(item => item.ContextId == stableContext.ContextId).SourceModStableId == stableModId &&
            stableContextJson["sourceModStableId"]?.GetValue<Guid>() == stableModId,
        "Penumbra stable mod identities persist through contexts and the import protocol");
    var sourceCollectionId = Guid.NewGuid();
    var collectionManifestContext = manifestRegistry.CreateContext(
        effectiveHairPath, 7, "registered-mod", originalTarget, "Registered Mod", 42428,
        originalRoot, relative, manifest,
        targetCollectionId: sourceCollectionId,
        targetCollectionName: "Import Snapshot Collection");
    Require(collectionManifestContext.TargetCollectionId == sourceCollectionId &&
            collectionManifestContext.TargetCollectionName == "Import Snapshot Collection" &&
            manifestPersistence.Any(item => item.ContextId == collectionManifestContext.ContextId &&
                item.TargetCollectionId == sourceCollectionId &&
                JsonNode.DeepEquals(item.ResourceManifest?.Manipulations, manifest.Manipulations)),
        "source contexts persist their Penumbra collection identity and manipulation snapshot");
    var newtonsoftConfigurationJson = Newtonsoft.Json.JsonConvert.SerializeObject(manifestPersistence);
    var newtonsoftConfigurationRoundTrip = Newtonsoft.Json.JsonConvert.DeserializeObject<List<PersistedExportContext>>(
        newtonsoftConfigurationJson);
    Require(!newtonsoftConfigurationJson.Contains("\"Parent\"", StringComparison.Ordinal) &&
            JsonNode.DeepEquals(
                newtonsoftConfigurationRoundTrip?[0].ResourceManifest?.Manipulations,
                manifest.Manipulations),
        "Dalamud configuration serialization round-trips manipulation snapshots without JsonNode parent loops");
    var serializedContext = JsonNode.Parse(JsonSerializer.Serialize(manifestContext))!.AsObject();
    Require(serializedContext["sourceGamePath"]?.GetValue<string>() == effectiveHairPath &&
            !serializedContext.ContainsKey("gamePath"),
        "reattach contexts use the synchronized sourceGamePath protocol field");
    var mashupOutputRoot = Path.Combine(testRoot, "Mashup Output");
    var mashupOutputRelative = "Files/xiv-instant-edit/mashups/output/model.mdl";
    var mashupOutputTarget = Path.Combine(
        mashupOutputRoot,
        mashupOutputRelative.Replace('/', Path.DirectorySeparatorChar));
    var mashupOutputContext = manifestRegistry.CreateContext(
        effectiveHairPath, 7, "Mashup Output", mashupOutputTarget, "Mashup Output", 42428,
        mashupOutputRoot, mashupOutputRelative,
        targetCollectionId: sourceCollectionId,
        targetCollectionName: "Import Snapshot Collection");
    var serializedMashupOutput = JsonNode.Parse(JsonSerializer.Serialize(mashupOutputContext))!.AsObject();
    Require(mashupOutputContext.DestinationState == InstantEditImportContext.ReadyDestination &&
            mashupOutputContext.SourceModDirectory == "Mashup Output" &&
            mashupOutputContext.SourceModRootPath == Path.GetFullPath(mashupOutputRoot) &&
            mashupOutputContext.TargetRelativePath == mashupOutputRelative &&
            mashupOutputContext.TargetCollectionId == sourceCollectionId &&
            mashupOutputContext.ResourceManifestStatus == "capture_failed" &&
            serializedMashupOutput["sourceModDirectory"]?.GetValue<string>() == "Mashup Output" &&
            serializedMashupOutput["targetRelativePath"]?.GetValue<string>() == mashupOutputRelative,
        "new mashup output contexts register and serialize normalized destination paths");
    var failedManifestContext = manifestRegistry.CreateContext(
        effectiveHairPath, 7, "registered-mod", originalTarget, "Registered Mod", 42428,
        originalRoot, relative, null);
    Require(failedManifestContext.ResourceManifestStatus == "capture_failed",
        "new imports record failed dependency capture explicitly");
    var legacyManifestContext = manifestRegistry.CreateContext(
        effectiveHairPath, 7, "registered-mod", originalTarget, "Registered Mod", 42428,
        originalRoot, relative, manifest with { Version = 1 });
    Require(legacyManifestContext.ResourceManifestStatus == "capture_failed" &&
            legacyManifestContext.ResourceManifest is null,
        "manifest-v1 contexts require re-import before new-mod or mashup export");

    // ---- Mod Browser / dependency-capture material path resolution ----
    const string swappedMaterial = "chara/human/c0201/obj/hair/h0179/material/v0001/mt_c0201h0179_hir_b_c0801.mtrl";
    var swappedResources = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
    {
        [swappedMaterial] = [@"D:\Mods\Swapped\mt_c0201h0179_hir_b_c0801.mtrl"],
    };
    var materialWarnings = new List<string>();
    Require(MaterialPreviewBundleBuilder.ResolveMaterialPath(
            "chara/human/c0801/obj/hair/h0179/model/c0801h0179_hir.mdl",
            "/mt_c0101h0179_hir_b_c0801.mtrl",
            swappedResources,
            materialWarnings) == swappedMaterial && materialWarnings.Count == 0,
        "dependency capture resolves an unambiguous race-swapped material mapping");
    swappedResources[
        "chara/human/c0301/obj/hair/h0179/material/v0001/mt_c0301h0179_hir_b_c0801.mtrl"] =
        [@"D:\Mods\Swapped\mt_c0301h0179_hir_b_c0801.mtrl"];
    Require(MaterialPreviewBundleBuilder.ResolveMaterialPath(
            "chara/human/c0801/obj/hair/h0179/model/c0801h0179_hir.mdl",
            "/mt_c0101h0179_hir_b_c0801.mtrl",
            swappedResources,
            materialWarnings) is null && materialWarnings.Count > 0,
        "dependency capture rejects ambiguous race-swapped material mappings");
    const string faceModel = "chara/human/c1401/obj/face/f0001/model/c1401f0001_fac.mdl";
    const string clanFaceTeeth = "chara/human/c1401/obj/face/f0101/material/mt_c1401f0101_fac_teeth.mtrl";
    const string baseFaceTeeth = "chara/human/c1401/obj/face/f0001/material/mt_c1401f0001_fac_teeth.mtrl";
    var clanFaceResources = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
    {
        [clanFaceTeeth] = [@"D:\Mods\Face Mod\mt_c1401f0101_fac_teeth.mtrl"],
    };
    var shiftedWarnings = new List<string>();
    Require(MaterialPreviewBundleBuilder.ResolveMaterialPath(
            faceModel, "/mt_c1401f0001_fac_teeth.mtrl", clanFaceResources, shiftedWarnings) == clanFaceTeeth &&
            shiftedWarnings.Count == 0,
        "dependency capture resolves a base face material to the second-clan face material the character loaded");
    const string shiftedBodySkin = "chara/human/c1401/obj/body/b0101/material/v0001/mt_c1401b0101_bibo.mtrl";
    Require(MaterialPreviewBundleBuilder.ResolveMaterialPath(
            "chara/human/c0201/obj/body/b0001/model/c0201b0001_top.mdl",
            "/mt_c0201b0001_bibo.mtrl",
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [shiftedBodySkin] = [@"D:\Mods\Body Mod\mt_c1401b0101_bibo.mtrl"],
            },
            shiftedWarnings) == shiftedBodySkin && shiftedWarnings.Count == 0,
        "dependency capture resolves a body skin material loaded under another race and body id");
    clanFaceResources["chara/human/c1401/obj/face/f0201/material/mt_c1401f0201_fac_teeth.mtrl"] =
        [@"D:\Mods\Face Mod\mt_c1401f0201_fac_teeth.mtrl"];
    Require(MaterialPreviewBundleBuilder.ResolveMaterialPath(
            faceModel, "/mt_c1401f0001_fac_teeth.mtrl", clanFaceResources, shiftedWarnings) == baseFaceTeeth &&
            shiftedWarnings.Count == 0,
        "dependency capture keeps the model's own face material path when several face ids could match");
    clanFaceResources[baseFaceTeeth] = [@"D:\Mods\Face Mod\mt_c1401f0001_fac_teeth.mtrl"];
    clanFaceResources.Remove("chara/human/c1401/obj/face/f0201/material/mt_c1401f0201_fac_teeth.mtrl");
    Require(MaterialPreviewBundleBuilder.ResolveMaterialPath(
            faceModel, "/mt_c1401f0001_fac_teeth.mtrl", clanFaceResources, shiftedWarnings) == baseFaceTeeth &&
            shiftedWarnings.Count == 0,
        "dependency capture prefers a loaded material of the same name over a shifted face id");
    const string sculptFaceModel = "chara/human/c0801/obj/face/f0002/model/c0801f0002_fac.mdl";
    const string sculptF2Skin = "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl";
    var sculptFaceResources = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
    {
        [sculptF2Skin] = [@"D:\Mods\Face Mod\mt_c0801f0002_fac_a.mtrl"],
    };
    Require(MaterialPreviewBundleBuilder.ResolveMaterialPath(
            sculptFaceModel, "/mt_c0801f0001_fac_a.mtrl", sculptFaceResources, shiftedWarnings) == sculptF2Skin &&
            shiftedWarnings.Count == 0,
        "dependency capture resolves a multi-face sculpt's f0001 material name to the loaded f0002 material");
    const string sculptF102Skin = "chara/human/c0801/obj/face/f0102/material/mt_c0801f0102_fac_a.mtrl";
    Require(MaterialPreviewBundleBuilder.ResolveMaterialPath(
            "chara/human/c0801/obj/face/f0102/model/c0801f0102_fac.mdl",
            "/mt_c0801f0001_fac_a.mtrl",
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [sculptF102Skin] = [@"D:\Mods\Face Mod\mt_c0801f0102_fac_a.mtrl"],
            },
            shiftedWarnings) == sculptF102Skin && shiftedWarnings.Count == 0,
        "dependency capture resolves an f0001 material name to a loaded f0102 face material");
    Require(MaterialPreviewBundleBuilder.ResolveMaterialPath(
            sculptFaceModel,
            "/mt_c0801f0001_fac_b.mtrl",
            sculptFaceResources,
            shiftedWarnings) == "chara/human/c0801/obj/face/f0001/material/mt_c0801f0001_fac_b.mtrl" &&
            shiftedWarnings.Count == 0,
        "dependency capture does not match a face material with a different suffix");
    Require(MaterialPreviewBundleBuilder.ReadModelMaterials(MinimalModel(
            "/mt_c0801h0154_hir_b_c0801.mtrl")).SequenceEqual(
            ["/mt_c0801h0154_hir_b_c0801.mtrl"]),
        "dependency capture reads V6 material paths without Lumina parsing the full model");
    Require(MaterialPreviewBundleBuilder.ReadUsedModelMaterials(ModelWithMeshes(
            ["/mt_used.mtrl", "/mt_empty.mtrl"],
            (0, 12, 18),
            (1, 0, 0))).SequenceEqual(["/mt_used.mtrl"]),
        "dependency capture ignores material slots attached only to empty meshes");
    Require(MaterialPreviewBundleBuilder.ReadUsedModelMaterials(ModelWithOrphanStrings(
            ["/mt_a.mtrl", "/mt_b.mtrl"],
            ["/mt_removed.mtrl"],
            (0, 12, 18),
            (1, 12, 18))).SequenceEqual(["/mt_a.mtrl", "/mt_b.mtrl"]),
        "dependency capture reads material slots through the offset table when the string table keeps an unused material name");

    const string optionMaterial = "chara/equipment/e0001/material/v0001/mt_option.mtrl";
    const string defaultTexture = "chara/equipment/e0001/texture/default_d.tex";
    const string unmappedTexture = "chara/equipment/e0001/texture/unmapped_n.tex";
    const string ambiguousTexture = "chara/equipment/e0001/texture/ambiguous_s.tex";
    var browserGroupId = Guid.NewGuid();
    var browserMembershipA = $"option:{browserGroupId:D}:{Guid.NewGuid():D}";
    var browserMembershipB = $"option:{browserGroupId:D}:{Guid.NewGuid():D}";
    var textureMembershipB = $"option:{Guid.NewGuid():D}:{Guid.NewGuid():D}";
    var browserCandidates = new MaterialResourceCandidate[]
    {
        new(optionMaterial, @"G:\Mods\Test\Files\option-a.mtrl",
            "test-mod", @"G:\Mods\Test", "Files/option-a.mtrl",
            [browserMembershipA], "Variant: A"),
        new(optionMaterial, @"G:\Mods\Test\Files\option-b.mtrl",
            "test-mod", @"G:\Mods\Test", "Files/option-b.mtrl",
            [browserMembershipB], "Variant: B"),
        new(defaultTexture, @"G:\Mods\Test\Files\default.tex",
            "test-mod", @"G:\Mods\Test", "Files/default.tex",
            ["default"], "Default"),
        new(defaultTexture, @"G:\Mods\Test\Files\other-option.tex",
            "test-mod", @"G:\Mods\Test", "Files/other-option.tex",
            [textureMembershipB], "Textures: B"),
        new(unmappedTexture, @"G:\Mods\Test\Files\unmapped.tex",
            "test-mod", @"G:\Mods\Test", "Files/unmapped.tex",
            [], "Unmapped"),
        new(ambiguousTexture, @"G:\Mods\Test\Files\ambiguous-one.tex",
            "test-mod", @"G:\Mods\Test", "Files/ambiguous-one.tex",
            [browserMembershipA], "Variant: A"),
        new(ambiguousTexture, @"G:\Mods\Test\Files\ambiguous-two.tex",
            "test-mod", @"G:\Mods\Test", "Files/ambiguous-two.tex",
            [browserMembershipA], "Variant: A duplicate"),
    };
    var browserWarnings = new List<string>();
    var scopedBrowserCandidates = MaterialPreviewBundleBuilder.ScopeResourceCandidates(
        browserCandidates, [browserMembershipA], browserWarnings);
    Require(scopedBrowserCandidates.Single(candidate => candidate.GamePath == optionMaterial).ActualPath
                .EndsWith("option-a.mtrl", StringComparison.Ordinal) &&
            scopedBrowserCandidates.Single(candidate => candidate.GamePath == defaultTexture).ActualPath
                .EndsWith("default.tex", StringComparison.Ordinal) &&
            scopedBrowserCandidates.Single(candidate => candidate.GamePath == unmappedTexture).ActualPath
                .EndsWith("unmapped.tex", StringComparison.Ordinal),
        "Mod Browser dependency capture prefers the clicked option, then Default, then unmapped resources");
    Require(scopedBrowserCandidates.Count(candidate => candidate.GamePath == ambiguousTexture) == 2 &&
            browserWarnings.Any(item => item.Contains(ambiguousTexture, StringComparison.Ordinal) &&
                                        item.Contains("Variant: A duplicate", StringComparison.Ordinal)),
        "Mod Browser dependency capture reports equal-precedence option ambiguity");
    var effectiveCandidates = MaterialPreviewBundleBuilder.ScopeResourceCandidates(
        browserCandidates.Append(new MaterialResourceCandidate(
            optionMaterial,
            @"G:\Mods\Other\option.mtrl",
            "other-mod",
            @"G:\Mods\Other",
            "Files/option.mtrl"))
            .ToArray(),
        null,
        []);
    Require(effectiveCandidates.Count == browserCandidates.Length + 1 &&
            effectiveCandidates.Any(candidate => candidate.SourceModDirectory == "other-mod"),
        "dependency capture retains effective resources from layered non-participating mods");
    var knownLocator = MaterialPreviewBundleBuilder.CreateKnownSourceLocator(
        optionMaterial,
        scopedBrowserCandidates.Single(candidate => candidate.GamePath == optionMaterial),
        new string('b', 64));
    Require(knownLocator is
            {
                Kind: "mod",
                SourceModDirectory: "test-mod",
                SourceModRootPath: @"G:\Mods\Test",
                SourceRelativePath: "Files/option-a.mtrl",
            },
        "Mod Browser dependency locators preserve the scanned mod source metadata");

    // ---- Material previews with non-finite material values ----
    // RUEXB+ Stellar Blade's top stores +inf (half 0x7C00) in colorset row 1.
    var infiniteMaterial = MinimalMaterial("a.tex", 0x8000, 2176);
    var colorSetOffset = 16 + 4 + BitConverter.ToUInt16(infiniteMaterial, 8);
    BitConverter.TryWriteBytes(infiniteMaterial.AsSpan(colorSetOffset, 2), (ushort)0xFC00);
    BitConverter.TryWriteBytes(infiniteMaterial.AsSpan(colorSetOffset + 2, 2), (ushort)0x7E00);
    BitConverter.TryWriteBytes(infiniteMaterial.AsSpan(colorSetOffset + 46 * 2, 2), (ushort)0x7C00);
    var infiniteColorSet = MaterialPreviewBundleBuilder.ReadColorSet(
        infiniteMaterial,
        MaterialPreviewBundleBuilder.LooseLuminaFile.Load<Lumina.Data.Files.MtrlFile>(infiniteMaterial));
    using (var colorSetJson = JsonDocument.Parse(JsonSerializer.Serialize(infiniteColorSet)))
    {
        var values = colorSetJson.RootElement.GetProperty("values");
        Require(values[46].GetSingle() == 65504f && values[0].GetSingle() == -65504f && values[1].GetSingle() == 0f,
            "material previews serialize infinite and NaN colorset halves as finite JSON numbers");
    }
    Require(MaterialPreviewBundleBuilder.JsonSafe(float.PositiveInfinity, float.MaxValue) == float.MaxValue &&
            MaterialPreviewBundleBuilder.JsonSafe(-2.5f, float.MaxValue) == -2.5f,
        "finite shader constants are unchanged while infinities clamp to the largest float");

    // The shader header's last four bytes hold the translucency (0x10) and
    // hide-backfaces (0x01) flags that decide how Blender renders the preview.
    var translucentMaterial = MinimalMaterial("a.tex", 0, 2112);
    BitConverter.TryWriteBytes(translucentMaterial.AsSpan(translucentMaterial.Length - 4, 4), 0x1Cu);
    var translucentMtrl = MaterialPreviewBundleBuilder.LooseLuminaFile.Load<Lumina.Data.Files.MtrlFile>(translucentMaterial);
    Require(MaterialPreviewBundleBuilder.ReadMaterialMetadata(translucentMaterial, translucentMtrl).Flags == 0x1C,
        "material previews carry the shader-header translucency and backface flags");
    using (var dyeColorSetJson = JsonDocument.Parse(JsonSerializer.Serialize(
               MaterialPreviewBundleBuilder.ReadColorSet(translucentMaterial, translucentMtrl))))
    {
        Require(dyeColorSetJson.RootElement.GetProperty("height").GetInt32() == 32 &&
                dyeColorSetJson.RootElement.GetProperty("values").GetArrayLength() == 1024,
            "expanded colorsets followed by a 64-byte dye table are previewed");
    }

    // ---- Material preview manifest size budget ----
    // The add-on rejects manifests over 1 MiB. A full manifest keeps its leading
    // materials and names the rest instead of dropping every preview.
    static (string ModelMaterial, object Entry) PreviewEntry(int index, Func<int, float> value)
    {
        var name = $"/mt_c0201e{index:D4}_top_a.mtrl";
        return (name, new
        {
            modelMaterial = name,
            gamePath = $"chara/equipment/e{index:D4}/material/v0001{name}",
            shaderPackage = "characterlegacy.shpk",
            materialFlags = 0u,
            additionalData = string.Empty,
            shaderKeys = Enumerable.Range(0, 6).Select(key => new { category = (uint)key, value = 0u }).ToArray(),
            shaderConstants = Enumerable.Range(0, 16).Select(id => new { id = (uint)id, values = new[] { 0.5f, 1f, 0.25f } }).ToArray(),
            colorSet = new { width = 8, height = 32, values = Enumerable.Range(0, 1024).Select(value).ToArray() },
            textures = Enumerable.Range(0, 4).Select(texture => new
            {
                usage = "normal",
                samplerId = 0x0C5EC1F1u,
                samplerFlags = 0u,
                gamePath = $"chara/equipment/e{index:D4}/texture/v01_c0201e{index:D4}_top_{texture}.tex",
                file = $"textures/{new string('a', 64)}.rgba",
                width = 1024,
                height = 1024,
                uvSet = 0,
                colorSpace = "Non-Color",
            }).ToArray(),
        });
    }

    var random = new Random(7);
    var randomEntries = Enumerable.Range(0, 256)
        .Select(index => PreviewEntry(index, _ => (float)BitConverter.UInt16BitsToHalf((ushort)random.Next(0, 0x7C00))))
        .ToArray();
    var (fullJson, fullWarnings) = MaterialPreviewBundleBuilder.SerializeManifest(
        "chara/equipment/e0001/model/c0201e0001_top.mdl", randomEntries, [], ["earlier warning"]);
    using (var fullManifest = JsonDocument.Parse(fullJson))
    {
        var keptMaterials = fullManifest.RootElement.GetProperty("materials");
        var kept = keptMaterials.GetArrayLength();
        Require(fullJson.Length <= 1024 * 1024 && kept > 0 && kept < randomEntries.Length,
            "an over-budget preview manifest keeps the materials that fit within 1 MiB");
        Require(Enumerable.Range(0, kept).All(index =>
                keptMaterials[index].GetProperty("modelMaterial").GetString() == randomEntries[index].ModelMaterial),
            "an over-budget preview manifest keeps its materials in model order");
        var skippedWarning = fullManifest.RootElement.GetProperty("warnings")[0].GetString() ?? string.Empty;
        Require(fullWarnings.Count == 2 && fullWarnings[0] == skippedWarning && fullWarnings[1] == "earlier warning" &&
                skippedWarning.Contains(randomEntries[kept].ModelMaterial.TrimStart('/')) &&
                skippedWarning.Length <= 512,
            "an over-budget preview manifest names the skipped materials in a bounded warning");
    }

    // Indented, 100 all-zero Dawntrail colorsets came to about 1.9 MB.
    var zeroEntries = Enumerable.Range(0, 100).Select(index => PreviewEntry(index, _ => 0f)).ToArray();
    var (zeroJson, zeroWarnings) = MaterialPreviewBundleBuilder.SerializeManifest(
        "chara/equipment/e0001/model/c0201e0001_top.mdl", zeroEntries, [], []);
    using (var zeroManifest = JsonDocument.Parse(zeroJson))
        Require(zeroManifest.RootElement.GetProperty("materials").GetArrayLength() == 100 && zeroWarnings.Count == 0 &&
                !zeroJson.AsSpan().Contains((byte)'\n'),
            "the preview manifest is compact JSON, so typical material counts fit");

    var smallEntries = zeroEntries.Take(3).ToArray();
    var (exactJson, _) = MaterialPreviewBundleBuilder.SerializeManifest("a.mdl", smallEntries, [], []);
    var (atLimitJson, atLimitWarnings) = MaterialPreviewBundleBuilder.SerializeManifest(
        "a.mdl", smallEntries, [], [], exactJson.Length);
    var (underLimitJson, underLimitWarnings) = MaterialPreviewBundleBuilder.SerializeManifest(
        "a.mdl", smallEntries, [], [], exactJson.Length - 1);
    using (var underLimitManifest = JsonDocument.Parse(underLimitJson))
        Require(atLimitJson.AsSpan().SequenceEqual(exactJson) && atLimitWarnings.Count == 0 &&
                underLimitJson.Length < exactJson.Length &&
                underLimitManifest.RootElement.GetProperty("materials").GetArrayLength() is > 0 and < 3 &&
                underLimitWarnings.Count == 1,
            "the preview manifest budget is exact to the byte");
    var oversizedEnvelope = false;
    try
    {
        MaterialPreviewBundleBuilder.SerializeManifest("a.mdl", smallEntries, [], [new string('w', 512)], 256);
    }
    catch (InvalidDataException)
    {
        oversizedEnvelope = true;
    }
    Require(oversizedEnvelope, "a preview manifest whose warnings alone exceed the budget is rejected");

    // Mod tools can write mip offsets that do not match the stored data; the
    // preview rebuilds them so Lumina decodes the first surface correctly.
    var misplacedMips = new byte[80 + 2 * 2 * 4 + 4];
    BitConverter.TryWriteBytes(misplacedMips.AsSpan(0, 4), 0x00800000u);
    BitConverter.TryWriteBytes(misplacedMips.AsSpan(4, 4), 0x1450u);
    BitConverter.TryWriteBytes(misplacedMips.AsSpan(8, 2), (ushort)2);
    BitConverter.TryWriteBytes(misplacedMips.AsSpan(10, 2), (ushort)2);
    BitConverter.TryWriteBytes(misplacedMips.AsSpan(12, 2), (ushort)1);
    misplacedMips[14] = 2;
    BitConverter.TryWriteBytes(misplacedMips.AsSpan(28, 4), 80u);
    BitConverter.TryWriteBytes(misplacedMips.AsSpan(32, 4), 83u);
    for (var i = 80; i < 96; i += 4)
        misplacedMips.AsSpan(i, 4).Fill((byte)(i - 60));
    var normalizedMips = TextureFiles.NormalizeMipOffsets(misplacedMips);
    var decodedMips = MaterialPreviewBundleBuilder.LooseLuminaFile.Load<Lumina.Data.Files.TexFile>(normalizedMips)
        .ImageData;
    Require(BitConverter.ToUInt32(normalizedMips, 32) == 96 && decodedMips.Length == 16 &&
            decodedMips[0] == 20 && decodedMips[15] == 32,
        "texture previews rebuild mip offsets that do not describe the stored surfaces");
    var ordinaryMips = (byte[])normalizedMips.Clone();
    Require(ReferenceEquals(TextureFiles.NormalizeMipOffsets(ordinaryMips), ordinaryMips),
        "texture previews keep consistent mip offset tables unchanged");

    // Old mods ship textures like Bibo+'s bibo_viera_base.tex: BC7 with mip offsets written for
    // uncompressed data, and a header claiming one more mip than the file holds. The game draws
    // them, so texture editing and Painter read originals with their offsets normalized.
    static byte[] TexWithOffsets(uint format, int size, int mips, int dataBytes, Func<int, uint> offset)
    {
        var bytes = new byte[80 + dataBytes];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), 0x00800000u);
        BitConverter.TryWriteBytes(bytes.AsSpan(4, 4), format);
        BitConverter.TryWriteBytes(bytes.AsSpan(8, 2), (ushort)size);
        BitConverter.TryWriteBytes(bytes.AsSpan(10, 2), (ushort)size);
        BitConverter.TryWriteBytes(bytes.AsSpan(12, 2), (ushort)1);
        bytes[14] = (byte)mips;
        // LOD mip indices 0, 1 and 2, as mod tools write them.
        BitConverter.TryWriteBytes(bytes.AsSpan(20, 4), 1u);
        BitConverter.TryWriteBytes(bytes.AsSpan(24, 4), 2u);
        for (var mip = 0; mip < mips; mip++)
            BitConverter.TryWriteBytes(bytes.AsSpan(28 + mip * 4, 4), offset(mip));
        for (var i = 80; i < bytes.Length; i++)
            bytes[i] = (byte)(i * 7);
        return bytes;
    }
    // 64 × 64 BC7 mips 64 to 2 take 4096, 1024, 256, 64, 16 and 16 bytes; the 1 × 1 mip is missing.
    uint UncompressedOffset(int mip) => (uint)(80 + Enumerable.Range(0, mip).Sum(m => (64 >> m) * (64 >> m) * 4));
    var vieraBase = TexWithOffsets(0x6432, 64, 7, 4096 + 1024 + 256 + 64 + 16 + 16, UncompressedOffset);
    Reject(() => TextureFiles.ReadTex(vieraBase), "the strict check for files the plugin writes refuses uncompressed-size BC7 offsets");
    var (vieraBytes, vieraHeader) = TextureFiles.ReadOriginal(vieraBase);
    Require(vieraHeader == new TextureHeader(0x6432, 64, 64, 6) &&
            Enumerable.Range(0, 7).Select(mip => BitConverter.ToUInt32(vieraBytes, 28 + mip * 4))
                .SequenceEqual([80u, 4176u, 5200u, 5456u, 5520u, 5536u, 0u]),
        "an original with uncompressed-size BC7 offsets is read with contiguous offsets for the mips it holds");
    Require(TextureFiles.ReadTex(vieraBytes) == vieraHeader && vieraBytes.Length == vieraBase.Length &&
            vieraBytes.AsSpan(80).SequenceEqual(vieraBase.AsSpan(80)),
        "the normalized original keeps its data and passes the strict check, so it can be written back");
    Require(BitConverter.ToUInt32(vieraBase, 32) == UncompressedOffset(1) && vieraBase[14] == 7,
        "reading an original leaves the caller's bytes as they were");
    Require(ReferenceEquals(TextureFiles.ReadOriginal(vieraBytes).Bytes, vieraBytes),
        "an original whose offsets describe its data is kept as it is");
    Reject(() => TextureFiles.ReadOriginal(vieraBase[..4000]), "an original without its whole first mip is still refused");

    // Other tools wrote small bogus offsets and left spare bytes after the data.
    var bogusOffsets = TexWithOffsets(0x1450, 8, 4, 256 + 64 + 16 + 4 + 80, mip => (uint)(80 + mip));
    var (bogusBytes, bogusHeader) = TextureFiles.ReadOriginal(bogusOffsets);
    Require(bogusHeader == new TextureHeader(0x1450, 8, 8, 4) && BitConverter.ToUInt32(bogusBytes, 40) == 416 &&
            bogusBytes.Length == bogusOffsets.Length,
        "small bogus BGRA offsets are rebuilt, keeping the spare bytes after the data");

    var topMipOnly = TexWithOffsets(0x6432, 64, 7, 4096, UncompressedOffset);
    topMipOnly[14] |= 0x80;
    var (topMipBytes, topMipHeader) = TextureFiles.ReadOriginal(topMipOnly);
    Require(topMipHeader.Mips == 1 && topMipBytes[14] == 0x81 &&
            BitConverter.ToUInt32(topMipBytes, 20) == 0 && BitConverter.ToUInt32(topMipBytes, 24) == 0,
        "an original holding only its first mip keeps its mip flag and its LOD mip indices point at that mip");

    // ---- Mashup source-manifest remapping and cross-root verification ----
    var manifestSourceRoot = Path.Combine(testRoot, "ManifestSource");
    var manifestRelative = "chara/human/c0201/obj/hair/h0154/material/v0001/mt_test.mtrl";
    var manifestSourceFile = Path.Combine(
        manifestSourceRoot, manifestRelative.Replace('/', Path.DirectorySeparatorChar));
    Directory.CreateDirectory(Path.GetDirectoryName(manifestSourceFile)!);
    var manifestSourceBytes = Encoding.UTF8.GetBytes("verified manifest source");
    File.WriteAllBytes(manifestSourceFile, manifestSourceBytes);
    var manifestLocator = new SourceResourceLocator
    {
        Kind = "mod",
        GamePath = "chara/human/c0201/obj/hair/h0154/material/v0001/mt_test.mtrl",
        SourceModDirectory = "registered-mod",
        SourceRelativePath = manifestRelative,
        Sha256 = Convert.ToHexString(SHA256.HashData(manifestSourceBytes)).ToLowerInvariant(),
    };
    var modManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            new MaterialDependency
            {
                ModelMaterial = "/mt_mod.mtrl",
                GamePath = manifestRelative,
                Resource = manifestLocator,
                Textures = [],
            },
        ],
    };
    var modManifestContext = manifestRegistry.CreateContext(
        effectiveHairPath, 7, "registered-mod", originalTarget, "Registered Mod", 42428,
        originalRoot, relative, modManifest);
    var normalizedModelRelative = "Files/normalized/item.mdl";
    var normalizedMaterialRelative = "Files/normalized/mt_test.mtrl";
    Require(manifestRegistry.RemapModPaths(
                "registered-mod",
                originalRoot,
                new Dictionary<string, string>
                {
                    [relative] = normalizedModelRelative,
                    [manifestRelative] = normalizedMaterialRelative,
                }) &&
            manifestRegistry.TryAuthorizeOperation(
                "manifest-plugin", modManifestContext.ContextId, modManifestContext.Capability,
                out var remappedContext, out _) && remappedContext is not null &&
            remappedContext.TargetRelativePath == normalizedModelRelative &&
            remappedContext.TargetFilePath == Path.Combine(originalRoot, "Files", "normalized", "item.mdl") &&
            remappedContext.TargetFolder == Path.Combine(originalRoot, "Files", "normalized") &&
            remappedContext.ResourceManifest!.Materials[0].Resource.SourceRelativePath == normalizedMaterialRelative &&
            manifestPersistence.Any(item => item.ContextId == modManifestContext.ContextId &&
                item.TargetRelativePath == normalizedModelRelative),
        "in-place cleanup remaps context destinations, manifests and persisted locators");
    var verifiedManifestSource = await MashupService.ReadVerifiedModManifestResourceAsync(
        manifestLocator, [Path.Combine(testRoot, "WrongManifestRoot"), manifestSourceRoot]);
    Require(verifiedManifestSource?.SequenceEqual(manifestSourceBytes) == true,
        "mashup source verification tries every currently authorized Penumbra root");
    Require(await MashupService.ReadVerifiedModManifestResourceAsync(
            manifestLocator with { Sha256 = new string('0', 64) }, [manifestSourceRoot]) is null,
        "mashup source verification still rejects changed source bytes");
    static MaterialDependency CapturedMaterial(string modelMaterial, string gamePath, char hashCharacter) => new()
    {
        ModelMaterial = modelMaterial,
        GamePath = gamePath,
        Resource = new SourceResourceLocator
        {
            Kind = "game",
            GamePath = gamePath,
            Sha256 = new string(hashCharacter, 64),
        },
        Textures = [],
    };
    // ---- Mashup planning: canonical slot allocation across contributors ----
    var hairManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial(
                "/mt_c0801h0154_hir_b_c0801.mtrl",
                "chara/human/c0201/obj/hair/h0154/material/v0001/mt_c0201h0154_hir_b_c0801.mtrl",
                'b'),
        ],
    };
    var shieldManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial("/mt_c0101h0179_hir_b_c0801.mtrl", swappedMaterial, 'c'),
            CapturedMaterial(
                "/mt_c0101h0179_hir_c_c0801.mtrl",
                "chara/human/c0201/obj/hair/h0179/material/v0001/mt_c0201h0179_hir_c_c0801.mtrl",
                'd'),
            CapturedMaterial(
                "/mt_c0101h0179_hir_d_c0801.mtrl",
                "chara/human/c0201/obj/hair/h0179/material/v0001/mt_c0201h0179_hir_d_c0801.mtrl",
                'e'),
        ],
    };
    var hairContext = manifestRegistry.CreateContext(
        "chara/human/c0801/obj/hair/h0154/model/c0801h0154_hir.mdl", 8,
        "hair-mod", originalTarget, "Hair", 42428, originalRoot, relative, hairManifest);
    var shieldContext = manifestRegistry.CreateContext(
        "chara/human/c0801/obj/hair/h0179/model/c0801h0179_hir.mdl", 9,
        "shield-mod", originalTarget, "Shield", 42428, originalRoot, relative, shieldManifest);
    var canonicalPlan = MashupPlanning.BuildMashupPlan(hairContext,
    [
        new MashupContributor(hairContext, ["/mt_c0801h0154_hir_b_c0801.mtrl"]),
        new MashupContributor(shieldContext,
        [
            "/mt_c0101h0179_hir_b_c0801.mtrl",
            "/mt_c0101h0179_hir_c_c0801.mtrl",
            "/mt_c0101h0179_hir_d_c0801.mtrl",
        ]),
    ]);
    Require(canonicalPlan.Success && canonicalPlan.Assignments.Select(item => item.Alias).SequenceEqual(
        [
            "/mt_c0801h0154_hir_b_c0801.mtrl",
            "/mt_c0201h0154_hir_c_c0801.mtrl",
            "/mt_c0201h0154_hir_d_c0801.mtrl",
            "/mt_c0201h0154_hir_e_c0801.mtrl",
        ]) && canonicalPlan.Assignments.All(item => !item.Alias.Contains("xivie", StringComparison.OrdinalIgnoreCase)),
        "mashup planning preserves the Hair material and allocates Shield into canonical c, d, and e slots");

    var customTopManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial(
                "/bloodspiller.mtrl",
                "chara/equipment/e0118/material/v0001/bloodspiller.mtrl",
                'f'),
        ],
    };
    var incomingTopManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial(
                "/anything.mtrl",
                "custom/materials/anything.mtrl",
                '1'),
        ],
    };
    var customTopContext = manifestRegistry.CreateContext(
        "chara/equipment/e0118/model/c0201e0118_top.mdl", 10,
        "custom-top", originalTarget, "Custom Top", 42428, originalRoot, relative, customTopManifest);
    var incomingTopContext = manifestRegistry.CreateContext(
        "chara/equipment/e9999/model/c0201e9999_top.mdl", 11,
        "incoming-top", originalTarget, "Incoming Top", 42428, originalRoot, relative, incomingTopManifest);
    var customPlan = MashupPlanning.BuildMashupPlan(customTopContext,
    [
        new MashupContributor(customTopContext, ["/bloodspiller.mtrl"]),
        new MashupContributor(incomingTopContext, ["/anything.mtrl"]),
    ]);
    Require(customPlan.Success &&
            customPlan.Assignments[0].GamePath.EndsWith("/bloodspiller.mtrl", StringComparison.Ordinal) &&
            customPlan.Assignments[1].Alias == "/mt_c0201e0118_top_b.mtrl",
        "custom active materials remain unchanged and incoming gear retains a zero-padded canonical id");
    var singleContextPlan = MashupPlanning.BuildMashupPlan(customTopContext,
    [
        new MashupContributor(customTopContext, ["/bloodspiller.mtrl"]),
    ]);
    Require(singleContextPlan.Success && singleContextPlan.Assignments.Count == 1 &&
            singleContextPlan.Assignments[0].Alias == "/bloodspiller.mtrl",
        "single-context plans preserve the captured material for a standalone new mod");
    var mappedAliasManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial(
                "/model-alias.mtrl",
                "chara/equipment/e0118/material/v0001/resolved-target.mtrl",
                '0'),
        ],
    };
    var mappedAliasContext = manifestRegistry.CreateContext(
        "chara/equipment/e0118/model/c0201e0118_top.mdl", 21,
        "mapped-alias", originalTarget, "Mapped Alias", 42428, originalRoot, relative, mappedAliasManifest);
    var mappedAliasPlan = MashupPlanning.BuildMashupPlan(mappedAliasContext,
    [
        new MashupContributor(mappedAliasContext, ["/model-alias.mtrl"]),
    ]);
    Require(mappedAliasPlan.Success && mappedAliasPlan.Assignments.Count == 1 &&
            mappedAliasPlan.Assignments[0].Alias == "/model-alias.mtrl" &&
            mappedAliasPlan.Assignments[0].GamePath.EndsWith("/resolved-target.mtrl", StringComparison.Ordinal),
        "active model aliases remain independent from their captured effective material paths");
    var sameSourceContext = incomingTopContext with
    {
        SourceModDirectory = customTopContext.SourceModDirectory,
        SourceModName = customTopContext.SourceModName,
    };
    var sameSourcePlan = MashupPlanning.BuildMashupPlan(customTopContext,
    [
        new MashupContributor(customTopContext, ["/bloodspiller.mtrl"]),
        new MashupContributor(sameSourceContext, ["/anything.mtrl"]),
    ]);
    Require(sameSourcePlan.Success && sameSourcePlan.Assignments.Count == 2,
        "multi-context plans accept contributors from the same source mod");

    static MaterialDependency CapturedModMaterial(
        string modelMaterial,
        string gamePath,
        string sourceModDirectory,
        string sourceRelativePath,
        char hashCharacter) => new()
    {
        ModelMaterial = modelMaterial,
        GamePath = gamePath,
        Resource = new SourceResourceLocator
        {
            Kind = InstantEditImportContext.ModSource,
            GamePath = gamePath,
            SourceModDirectory = sourceModDirectory,
            SourceRelativePath = sourceRelativePath,
            Sha256 = new string(hashCharacter, 64),
        },
        Textures = [],
    };

    var sourceBoundaryManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedModMaterial(
                "/owned.mtrl",
                "chara/equipment/e0118/material/v0001/owned.mtrl",
                "custom-top",
                "Files/owned.mtrl",
                '1'),
            CapturedModMaterial(
                "/external.mtrl",
                "chara/human/c0201/obj/body/b0001/material/v0001/external.mtrl",
                "other-mod",
                "Files/external.mtrl",
                '2'),
        ],
    };
    var sourceBoundaryContext = customTopContext with
    {
        ResourceManifest = sourceBoundaryManifest,
    };
    var sourceBoundaryPlan = MashupPlanning.BuildMashupPlan(sourceBoundaryContext,
    [
        new MashupContributor(sourceBoundaryContext, ["/owned.mtrl", "/external.mtrl"]),
        new MashupContributor(incomingTopContext, ["/anything.mtrl"]),
    ]);
    Require(sourceBoundaryPlan.Success &&
            sourceBoundaryPlan.Assignments.Count == 3 &&
            sourceBoundaryPlan.Assignments.Any(item => item.ModelMaterial == "/external.mtrl"),
        "mashup planning assigns pass-through materials attributed to a non-participating source mod");
    var bundledSourceBoundaryPlan = MashupPlanning.BuildMashupPlan(sourceBoundaryContext,
    [
        new MashupContributor(sourceBoundaryContext, ["/owned.mtrl", "/external.mtrl"]),
        new MashupContributor(incomingTopContext, ["/anything.mtrl"]),
    ], bundleExternalDependencies: true);
    Require(bundledSourceBoundaryPlan.Success &&
            bundledSourceBoundaryPlan.Assignments.Select(item => (item.ContextId, item.ModelMaterial, item.Alias, item.GamePath))
                .SequenceEqual(sourceBoundaryPlan.Assignments.Select(item =>
                    (item.ContextId, item.ModelMaterial, item.Alias, item.GamePath))) &&
            bundledSourceBoundaryPlan.Fingerprint != sourceBoundaryPlan.Fingerprint,
        "external bundling preserves material assignments while binding the option into the plan fingerprint");

    var participantDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "custom-top" };
    var participantLocator = sourceBoundaryManifest.Materials[0].Resource;
    var externalLocator = sourceBoundaryManifest.Materials[1].Resource;
    var gameLocator = externalLocator with
    {
        Kind = InstantEditImportContext.GameSource,
        SourceModDirectory = null,
        SourceRelativePath = null,
    };
    Require(MashupService.ShouldBundleMashupDependency(
                participantDirectories, participantLocator, bundleExternalDependencies: false) &&
            MashupService.ShouldBundleMashupDependency(
                participantDirectories, participantLocator, bundleExternalDependencies: true) &&
            !MashupService.ShouldBundleMashupDependency(
                participantDirectories, externalLocator, bundleExternalDependencies: false) &&
            MashupService.ShouldBundleMashupDependency(
                participantDirectories, externalLocator, bundleExternalDependencies: true) &&
            !MashupService.ShouldBundleMashupDependency(
                participantDirectories, gameLocator, bundleExternalDependencies: true),
        "mashup dependency classification always bundles participants, optionally bundles external mods, and never bundles game data");
    Require(
        MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial("/mt_c0201b0001_a.mtrl") &&
        MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial("/mt_c0201b0001_bibo.mtrl") &&
        MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial("/mt_c0201b0001_skin.mtrl") &&
        MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial("/mt_c0201b0001_yatoe.mtrl") &&
        MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial("/mt_c1301b0001_unlisted_body_variant.mtrl") &&
        MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial("/mt_c0101b0001.mtrl") &&
        MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial("/mt_c0201b0001_bibopube.mtrl") &&
        MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial("/mt_c0201b0001_piercings.mtrl") &&
        !MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial("/mt_c0201b0002_yatoe.mtrl") &&
        !MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial("/mt_c0201e6106_top_crop.mtrl"),
        "external bundling treats the complete race b0001 family as shared");
    var externalGear = CapturedModMaterial(
        "/mt_c0201e6106_top_crop.mtrl",
        "chara/equipment/e6106/material/v0001/mt_c0201e6106_top_crop.mtrl",
        "external-gear",
        "Files/gear.mtrl",
        '8');
    var externalBody = CapturedModMaterial(
        "/mt_c0201b0001_bibo.mtrl",
        "chara/human/c0201/obj/body/b0001/material/v0001/mt_c0201b0001_bibo.mtrl",
        "external-body",
        "Files/body.mtrl",
        '9');
    Require(MashupService.CanBundleExternalMashupDependencies(
                externalGear, bundleExternalDependencies: true) &&
            !MashupService.CanBundleExternalMashupDependencies(
                externalGear, bundleExternalDependencies: false) &&
            !MashupService.CanBundleExternalMashupDependencies(
                externalBody, bundleExternalDependencies: true),
        "external gear dependencies are opt-in while shared body dependency sets remain pass-through");
    var incompletePlan = MashupPlanning.BuildMashupPlan(sourceBoundaryContext,
    [
        new MashupContributor(sourceBoundaryContext, ["/missing.mtrl"]),
    ]);
    Require(!incompletePlan.Success && incompletePlan.Code == ResultCode.MashupReimportRequired,
        "mashup planning rejects incomplete manifests instead of silently omitting requested materials");

    const string bodyMaterialDirectory = "chara/human/c0201/obj/body/b0001/material/v0001";
    const string suitMaterialDirectory = "chara/equipment/e6106/material/v0001";
    const string bikiniMaterialDirectory = "chara/equipment/e6166/material/v0001";
    var suitManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial("/mt_c0201b0001_bibo.mtrl",
                $"{bodyMaterialDirectory}/mt_c0201b0001_bibo.mtrl", '2'),
            CapturedMaterial("/mt_c0201b0001_piercings.mtrl",
                $"{bodyMaterialDirectory}/mt_c0201b0001_piercings.mtrl", '3'),
            CapturedMaterial("/mt_c0201e6106_top_crop.mtrl",
                $"{suitMaterialDirectory}/mt_c0201e6106_top_crop.mtrl", '4'),
        ],
    };
    var bikiniManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial("/mt_c0201b0001_bibo.mtrl",
                $"{bodyMaterialDirectory}/mt_c0201b0001_bibo.mtrl", '5'),
            CapturedMaterial("/mt_c0201b0001_bibopube.mtrl",
                $"{bodyMaterialDirectory}/mt_c0201b0001_bibopube.mtrl", '6'),
            CapturedMaterial("/mt_c0201e6166_dwn_bottom.mtrl",
                $"{bikiniMaterialDirectory}/mt_c0201e6166_dwn_bottom.mtrl", '7'),
        ],
    };
    var suitContext = manifestRegistry.CreateContext(
        "chara/equipment/e6106/model/c0201e6106_top.mdl", 14,
        "suit-mod", originalTarget, "Suit Mod", 42428, originalRoot, relative, suitManifest);
    var bikiniContext = manifestRegistry.CreateContext(
        "chara/equipment/e6166/model/c0201e6166_dwn.mdl", 15,
        "bikini-mod", originalTarget, "Bikini Mod", 42428, originalRoot, relative,
        bikiniManifest);
    var suitActivePlan = MashupPlanning.BuildMashupPlan(suitContext,
    [
        new MashupContributor(suitContext, suitManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
        new MashupContributor(bikiniContext,
            bikiniManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
    ]);
    Require(suitActivePlan.Success &&
            suitActivePlan.Assignments.Take(3).Select(item => item.GamePath).SequenceEqual(
                suitManifest.Materials.Select(item => item.GamePath)) &&
            suitActivePlan.Assignments.Single(item => item.ContextId == bikiniContext.ContextId && !item.PassThrough) is
            {
                ModelMaterial: "/mt_c0201e6166_dwn_bottom.mtrl",
                Alias: "/mt_c0201e6106_top_b.mtrl",
            } incomingBottom &&
            incomingBottom.GamePath.StartsWith(suitMaterialDirectory + "/", StringComparison.Ordinal) &&
            suitActivePlan.Assignments.Where(item => item.PassThrough).Select(item => item.Alias).SequenceEqual(
            [
                "/mt_c0201b0001_bibo.mtrl",
                "/mt_c0201b0001_bibopube.mtrl",
            ]),
        "Suit preserves active materials, passes incoming external body materials through unchanged, and allocates Bikini gear into slot b");
    var bikiniActivePlan = MashupPlanning.BuildMashupPlan(bikiniContext,
    [
        new MashupContributor(bikiniContext,
            bikiniManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
        new MashupContributor(suitContext, suitManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
    ]);
    Require(bikiniActivePlan.Success &&
            bikiniActivePlan.Assignments.Take(3).Select(item => item.GamePath).SequenceEqual(
                bikiniManifest.Materials.Select(item => item.GamePath)) &&
            bikiniActivePlan.Assignments.Single(item => item.ContextId == suitContext.ContextId && !item.PassThrough) is
            {
                ModelMaterial: "/mt_c0201e6106_top_crop.mtrl",
                Alias: "/mt_c0201e6166_dwn_b.mtrl",
            } incomingCrop &&
            incomingCrop.GamePath.StartsWith(bikiniMaterialDirectory + "/", StringComparison.Ordinal) &&
            bikiniActivePlan.Assignments.Where(item => item.PassThrough).Select(item => item.Alias).SequenceEqual(
            [
                "/mt_c0201b0001_bibo.mtrl",
                "/mt_c0201b0001_piercings.mtrl",
            ]),
        "Bikini preserves active materials, passes incoming external body materials through unchanged, and allocates Suit gear into slot b");
    var ownedBodyManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedModMaterial("/mt_c0201b0001_bibo.mtrl",
                $"{bodyMaterialDirectory}/mt_c0201b0001_bibo.mtrl", "bikini-mod", "Files/bibo.mtrl", '8'),
            CapturedModMaterial("/mt_c0201b0001_bibopube.mtrl",
                $"{bodyMaterialDirectory}/mt_c0201b0001_bibopube.mtrl", "external-body-mod", "Files/bibopube.mtrl", '9'),
        ],
    };
    var ownedBodyContext = bikiniContext with { ResourceManifest = ownedBodyManifest };
    var ownedBodyPlan = MashupPlanning.BuildMashupPlan(suitContext,
    [
        new MashupContributor(suitContext, suitManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
        new MashupContributor(ownedBodyContext,
            ["/mt_c0201b0001_bibo.mtrl", "/mt_c0201b0001_bibopube.mtrl"]),
    ]);
    Require(ownedBodyPlan.Success &&
            ownedBodyPlan.Assignments.Single(item => item.ContextId == ownedBodyContext.ContextId && !item.PassThrough) is
            {
                ModelMaterial: "/mt_c0201b0001_bibo.mtrl",
                Alias: "/mt_c0201e6106_top_b.mtrl",
            } &&
            ownedBodyPlan.Assignments.Single(item => item.PassThrough) is
            {
                ModelMaterial: "/mt_c0201b0001_bibopube.mtrl",
                Alias: "/mt_c0201b0001_bibopube.mtrl",
            },
        "an incoming contributor's own b0001 material is bundled while an external body mod's b0001 material passes through");
    var activeExistingPaths = new HashSet<string>(StringComparer.Ordinal)
    {
        "chara/equipment/e6106/material/v0001/mt_c0201e6106_top_crop.mtrl",
    };
    var activeOwnedLocator = new SourceResourceLocator
    {
        Kind = InstantEditImportContext.ModSource,
        GamePath = "chara/equipment/e6106/material/v0001/mt_c0201e6106_top_crop.mtrl",
        SourceModDirectory = "suit-mod",
        SourceRelativePath = "Files/crop.mtrl",
        Sha256 = new string('a', 64),
    };
    Require(MashupService.ShouldReuseActiveModFile("suit-mod", activeExistingPaths, activeOwnedLocator,
                "chara/equipment/e6106/material/v0001/mt_c0201e6106_top_crop.mtrl") &&
            !MashupService.ShouldReuseActiveModFile(null, activeExistingPaths, activeOwnedLocator,
                "chara/equipment/e6106/material/v0001/mt_c0201e6106_top_crop.mtrl") &&
            !MashupService.ShouldReuseActiveModFile("other-mod", activeExistingPaths, activeOwnedLocator,
                "chara/equipment/e6106/material/v0001/mt_c0201e6106_top_crop.mtrl") &&
            !MashupService.ShouldReuseActiveModFile("suit-mod", activeExistingPaths, activeOwnedLocator,
                "chara/equipment/e6106/material/v0001/mt_c0201e6106_top_b.mtrl") &&
            !MashupService.ShouldReuseActiveModFile("suit-mod", new HashSet<string>(StringComparer.Ordinal),
                activeOwnedLocator, "chara/equipment/e6106/material/v0001/mt_c0201e6106_top_crop.mtrl"),
        "active-mod mashups reuse only the target mod's own files already mapped at the same path");
    var externalGearManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedModMaterial("/mt_ext_gear.mtrl",
                "chara/equipment/e7000/material/v0001/mt_ext_gear.mtrl", "third-party-gear", "Files/ext.mtrl", 'c'),
        ],
    };
    var externalGearContext = bikiniContext with { ResourceManifest = externalGearManifest };
    var unbundledExternalPlan = MashupPlanning.BuildMashupPlan(suitContext,
    [
        new MashupContributor(suitContext, suitManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
        new MashupContributor(externalGearContext, ["/mt_ext_gear.mtrl"]),
    ], bundleExternalDependencies: false);
    Require(!unbundledExternalPlan.Success &&
            unbundledExternalPlan.Code == ResultCode.MashupExternalMaterialUnresolved,
        "an unbundled external material outside the active model's material folder is refused: the mashup model would look for it there");
    var inFolderExternalContext = bikiniContext with
    {
        ResourceManifest = new ResourceDependencyManifest
        {
            Materials =
            [
                CapturedModMaterial("/mt_ext_gear.mtrl",
                    $"{suitMaterialDirectory}/mt_ext_gear.mtrl", "third-party-gear", "Files/ext.mtrl", 'c'),
            ],
        },
    };
    var inFolderExternalPlan = MashupPlanning.BuildMashupPlan(suitContext,
    [
        new MashupContributor(suitContext, suitManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
        new MashupContributor(inFolderExternalContext, ["/mt_ext_gear.mtrl"]),
    ], bundleExternalDependencies: false);
    Require(inFolderExternalPlan.Success &&
            inFolderExternalPlan.Assignments.Single(item => item.ModelMaterial == "/mt_ext_gear.mtrl") is
            { PassThrough: true, Alias: "/mt_ext_gear.mtrl" },
        "an unbundled external material already in the active model's material folder passes through under its own name");
    var unbundlableExternalContext = bikiniContext with
    {
        ResourceManifest = new ResourceDependencyManifest
        {
            Materials =
            [
                CapturedModMaterial("/mt_c0201e7000_top_piercing.mtrl",
                    "chara/equipment/e7000/material/v0001/mt_c0201e7000_top_piercing.mtrl", "third-party-gear",
                    "Files/piercing.mtrl", 'c'),
            ],
        },
    };
    var unbundlableExternalPlan = MashupPlanning.BuildMashupPlan(suitContext,
    [
        new MashupContributor(suitContext, suitManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
        new MashupContributor(unbundlableExternalContext, ["/mt_c0201e7000_top_piercing.mtrl"]),
    ], bundleExternalDependencies: true);
    Require(!unbundlableExternalPlan.Success &&
            unbundlableExternalPlan.Code == ResultCode.MashupExternalMaterialUnresolved,
        "an external piercing material Bundle Dependencies won't copy is refused instead of getting a file swap that can't reach it");
    var skinOnHairPlan = MashupPlanning.BuildMashupPlan(hairContext,
    [
        new MashupContributor(hairContext, ["/mt_c0801h0154_hir_b_c0801.mtrl"]),
        new MashupContributor(bikiniContext,
            bikiniManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
    ]);
    var uncapturedSkinOnHairPlan = MashupPlanning.BuildMashupPlan(hairContext,
    [
        new MashupContributor(hairContext, ["/mt_c0801h0154_hir_b_c0801.mtrl"]),
        new MashupContributor(incomingTopContext, ["/anything.mtrl", "/mt_c0201b0001_bibopube.mtrl"]),
    ]);
    Require(!skinOnHairPlan.Success && skinOnHairPlan.Code == ResultCode.MashupExternalMaterialUnresolved &&
            !uncapturedSkinOnHairPlan.Success &&
            uncapturedSkinOnHairPlan.Code == ResultCode.MashupExternalMaterialUnresolved,
        "incoming skin materials are refused on a hair model, where the game doesn't send b0001 names to the body");
    var swappedOutputContext = suitContext with
    {
        ResourceManifest = new ResourceDependencyManifest
        {
            Materials =
            [
                CapturedMaterial("/mt_c0201e6106_top_crop.mtrl",
                    $"{suitMaterialDirectory}/mt_c0201e6106_top_crop.mtrl", '4'),
                new MaterialDependency
                {
                    ModelMaterial = "/mt_c0201e6106_top_b.mtrl",
                    GamePath = $"{suitMaterialDirectory}/mt_c0201e6106_top_b.mtrl",
                    Resource = new SourceResourceLocator
                    {
                        Kind = InstantEditImportContext.GameSource,
                        GamePath = "chara/equipment/e0001/material/v0001/mt_c0201e0001_top_a.mtrl",
                        Sha256 = new string('5', 64),
                    },
                    Textures = [],
                },
            ],
        },
    };
    var swappedOutputPlan = MashupPlanning.BuildMashupPlan(swappedOutputContext,
    [
        new MashupContributor(swappedOutputContext, ["/mt_c0201e6106_top_crop.mtrl", "/mt_c0201e6106_top_b.mtrl"]),
        new MashupContributor(incomingTopContext, ["/anything.mtrl"]),
    ]);
    Require(swappedOutputPlan.Success &&
            swappedOutputPlan.Assignments.Single(item => item.ModelMaterial == "/mt_c0201e6106_top_b.mtrl").GamePath ==
            $"{suitMaterialDirectory}/mt_c0201e6106_top_b.mtrl" &&
            swappedOutputPlan.Assignments.Single(item => item.ModelMaterial == "/anything.mtrl").Alias ==
            "/mt_c0201e6106_top_c.mtrl",
        "a mashup output's game material reached through a file swap stays at the swap's path and keeps its slot");
    var consistentMod = CapturedModMaterial("/a.mtrl", "chara/equipment/e0001/material/v0001/a.mtrl", "m", "Files/a.mtrl", '1');
    Require(MashupPlanning.IsConsistentMashupMaterial(swappedOutputContext.ResourceManifest!.Materials[1]) &&
            MashupPlanning.IsConsistentMashupMaterial(consistentMod) &&
            !MashupPlanning.IsConsistentMashupMaterial(consistentMod with
            {
                GamePath = "chara/equipment/e0002/material/v0001/a.mtrl",
            }),
        "only a game file may load from another path than its own: a mod file at a different path is invalid source data");
    var bundledExternalPlan = MashupPlanning.BuildMashupPlan(suitContext,
    [
        new MashupContributor(suitContext, suitManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
        new MashupContributor(externalGearContext, ["/mt_ext_gear.mtrl"]),
    ], bundleExternalDependencies: true);
    Require(bundledExternalPlan.Success &&
            bundledExternalPlan.Assignments.Single(item => item.ModelMaterial == "/mt_ext_gear.mtrl") is
            { PassThrough: false, Alias: "/mt_c0201e6106_top_b.mtrl" },
        "bundling external dependencies allocates a local slot for incoming external gear materials");
    var collidingExternalContext = bikiniContext with
    {
        ResourceManifest = new ResourceDependencyManifest
        {
            Materials =
            [
                CapturedModMaterial("/mt_c0201e6106_top_crop.mtrl",
                    "chara/equipment/e7001/material/v0001/mt_c0201e6106_top_crop.mtrl", "other-gear", "Files/other.mtrl", 'd'),
            ],
        },
    };
    var collidingExternalPlan = MashupPlanning.BuildMashupPlan(suitContext,
    [
        new MashupContributor(suitContext, suitManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
        new MashupContributor(collidingExternalContext, ["/mt_c0201e6106_top_crop.mtrl"]),
    ], bundleExternalDependencies: false);
    Require(!collidingExternalPlan.Success && collidingExternalPlan.Code == ResultCode.MashupMaterialAliasConflict,
        "an unbundled external material colliding with a different path at the same alias is refused until Bundle Dependencies is enabled");
    var sharedExternalContext = bikiniContext with
    {
        ResourceManifest = new ResourceDependencyManifest
        {
            Materials =
            [
                CapturedModMaterial("/mt_c0201e6106_top_crop.mtrl",
                    $"{suitMaterialDirectory}/mt_c0201e6106_top_crop.mtrl", "other-gear", "Files/same.mtrl", 'e'),
            ],
        },
    };
    var sharedExternalPlan = MashupPlanning.BuildMashupPlan(suitContext,
    [
        new MashupContributor(suitContext, suitManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
        new MashupContributor(sharedExternalContext, ["/mt_c0201e6106_top_crop.mtrl"]),
    ], bundleExternalDependencies: false);
    Require(!sharedExternalPlan.Success && sharedExternalPlan.Code == ResultCode.MashupMaterialAliasConflict,
        "an unbundled external material at the active material's name and path but with other bytes is refused");
    var sameFileExternalContext = bikiniContext with
    {
        ResourceManifest = new ResourceDependencyManifest
        {
            Materials =
            [
                CapturedModMaterial("/mt_c0201e6106_top_crop.mtrl",
                    $"{suitMaterialDirectory}/mt_c0201e6106_top_crop.mtrl", "other-gear", "Files/same.mtrl", '4'),
            ],
        },
    };
    var sameFileExternalPlan = MashupPlanning.BuildMashupPlan(suitContext,
    [
        new MashupContributor(suitContext, suitManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
        new MashupContributor(sameFileExternalContext, ["/mt_c0201e6106_top_crop.mtrl"]),
    ], bundleExternalDependencies: false);
    Require(sameFileExternalPlan.Success &&
            sameFileExternalPlan.Assignments.Single(item => item.ContextId == sameFileExternalContext.ContextId).PassThrough,
        "an unbundled external material sharing alias, game path and bytes passes through without conflict");

    // ---- Active-mod reuse: only files every option serves the same, and meta the mod doesn't set ----
    var reuseRoot = Path.Combine(testRoot, "ActiveModReuse");
    Directory.CreateDirectory(Path.Combine(reuseRoot, "Files"));
    File.WriteAllBytes(Path.Combine(reuseRoot, "Files", "a_n.tex"), [1, 2, 3]);
    File.WriteAllBytes(Path.Combine(reuseRoot, "Files", "b_n.tex"), [4, 5, 6]);
    File.WriteAllBytes(Path.Combine(reuseRoot, "Files", "only.tex"), [7, 8, 9]);
    const string sharedTexture = "chara/equipment/e6106/texture/v01_c0201e6106_top_n.tex";
    const string onlyTexture = "chara/equipment/e6106/texture/v01_c0201e6106_top_m.tex";
    const string swappedTexture = "chara/equipment/e6106/texture/v01_c0201e6106_top_s.tex";
    var reuseMeta = ModMetadata.CreateV4ModMetadata("Reuse", "Author", "Parent", "1.0", new JsonObject
    {
        ["Files"] = new JsonObject { [onlyTexture] = "Files/only.tex" },
        ["FileSwaps"] = new JsonObject { [swappedTexture] = onlyTexture },
        ["Manipulations"] = new JsonArray(),
    });
    reuseMeta["Groups"] = new JsonArray
    {
        new JsonObject
        {
            ["Type"] = "Single",
            ["Name"] = "Style",
            ["Priority"] = 0,
            ["Options"] = new JsonArray
            {
                new JsonObject
                {
                    ["Name"] = "A",
                    ["Files"] = new JsonObject { [sharedTexture] = "Files/a_n.tex" },
                    ["Manipulations"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["Type"] = "Atr",
                            ["Manipulation"] = new JsonObject
                            {
                                ["Entry"] = true, ["Slot"] = "Body", ["Id"] = 6106, ["GenderRace"] = "MidlanderFemale",
                                ["Attribute"] = "atrx_tag",
                            },
                        },
                    },
                },
                new JsonObject { ["Name"] = "B", ["Files"] = new JsonObject { [sharedTexture] = "Files/b_n.tex" } },
            },
        },
        new JsonObject
        {
            ["Type"] = "Imc",
            ["Name"] = "Parts",
            ["Priority"] = 1,
            ["AllVariants"] = true,
            ["Identifier"] = new JsonObject
            {
                ["PrimaryId"] = 6106, ["SecondaryId"] = 0, ["Variant"] = 1, ["ObjectType"] = "Equipment",
                ["EquipSlot"] = "Body", ["BodySlot"] = "Unknown",
            },
            ["Options"] = new JsonArray(),
        },
    };
    File.WriteAllText(Path.Combine(reuseRoot, "meta.json"), reuseMeta.ToJsonString());
    var reuseMappings = ModOptionGroups.AllFileMappings(reuseRoot);
    var reuseHashes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    string HashOf(params byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    Require(MashupService.ActiveModServesOnly(reuseRoot, reuseMappings, onlyTexture, HashOf(7, 8, 9), reuseHashes) &&
            !MashupService.ActiveModServesOnly(reuseRoot, reuseMappings, sharedTexture, HashOf(1, 2, 3), reuseHashes) &&
            !MashupService.ActiveModServesOnly(reuseRoot, reuseMappings, swappedTexture, HashOf(7, 8, 9), reuseHashes) &&
            !MashupService.ActiveModServesOnly(reuseRoot, reuseMappings, onlyTexture, HashOf(1, 2, 3), reuseHashes) &&
            !MashupService.ActiveModServesOnly(reuseRoot, reuseMappings,
                "chara/equipment/e6106/texture/unmapped.tex", HashOf(7, 8, 9), reuseHashes),
        "active-mod mashups reuse a file only when every option maps the same bytes at that path, never a swap");
    var capturedMeta = new JsonArray
    {
        new JsonObject
        {
            ["Type"] = "Atr",
            ["Manipulation"] = new JsonObject
            {
                ["Entry"] = false, ["Slot"] = "Body", ["Id"] = 6106, ["GenderRace"] = "MidlanderFemale",
                ["Attribute"] = "atrx_tag",
            },
        },
        new JsonObject
        {
            ["Type"] = "Imc",
            ["Manipulation"] = new JsonObject
            {
                ["Entry"] = new JsonObject { ["MaterialId"] = 1 }, ["PrimaryId"] = 6106, ["SecondaryId"] = 0,
                ["Variant"] = 3, ["ObjectType"] = "Equipment", ["EquipSlot"] = "Body", ["BodySlot"] = "Unknown",
            },
        },
        new JsonObject
        {
            ["Type"] = "Eqp",
            ["Manipulation"] = new JsonObject { ["Entry"] = 1, ["SetId"] = 6106, ["Slot"] = "Body" },
        },
    };
    var groupMeta = ModOptionGroups.ManipulationsMissingFromMod(capturedMeta, reuseRoot);
    Require(groupMeta.Count == 1 && groupMeta[0]?["Type"]?.GetValue<string>() == "Eqp",
        "a new group in the active mod leaves out meta the mod already sets, its toggles and IMC groups included");
    var suitSingleContextPlan = MashupPlanning.BuildMashupPlan(suitContext,
    [
        new MashupContributor(suitContext, suitManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
    ]);
    Require(suitSingleContextPlan.Success &&
            suitSingleContextPlan.Assignments.Select(item => item.GamePath).SequenceEqual(
                suitManifest.Materials.Select(item => item.GamePath)),
        "single-context Save to new mod preserves active materials spanning multiple directories");

    var versionedManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial("/local-one.mtrl",
                "chara/equipment/e7777/material/v0001/local-one.mtrl", '8'),
            CapturedMaterial("/local-two.mtrl",
                "chara/equipment/e7777/material/v0002/local-two.mtrl", '9'),
            CapturedMaterial("/local-three.mtrl",
                "chara/equipment/e7777/material/v0002/local-three.mtrl", 'a'),
            CapturedMaterial("/mt_c0201b0001_body.mtrl",
                $"{bodyMaterialDirectory}/mt_c0201b0001_body.mtrl", 'b'),
        ],
    };
    var versionedContext = manifestRegistry.CreateContext(
        "chara/equipment/e7777/model/c0201e7777_top.mdl", 16,
        "versioned-mod", originalTarget, "Versioned", 42428, originalRoot, relative, versionedManifest);
    var versionedPlan = MashupPlanning.BuildMashupPlan(versionedContext,
    [
        new MashupContributor(versionedContext,
            versionedManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
        new MashupContributor(incomingTopContext, ["/anything.mtrl"]),
    ]);
    Require(versionedPlan.Success &&
            versionedPlan.Assignments[^1].GamePath ==
            "chara/equipment/e7777/material/v0002/mt_c0201e7777_top_b.mtrl",
        "the most-used model-local material version receives incoming materials");

    var tiedManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial("/tie-one.mtrl",
                "chara/equipment/e7778/material/v0001/tie-one.mtrl", 'c'),
            CapturedMaterial("/tie-two.mtrl",
                "chara/equipment/e7778/material/v0002/tie-two.mtrl", 'd'),
        ],
    };
    var tiedContext = manifestRegistry.CreateContext(
        "chara/equipment/e7778/model/c0201e7778_top.mdl", 17,
        "tied-mod", originalTarget, "Tied", 42428, originalRoot, relative, tiedManifest);
    var tiedPlan = MashupPlanning.BuildMashupPlan(tiedContext,
    [
        new MashupContributor(tiedContext, tiedManifest.Materials.Select(item => item.ModelMaterial).ToArray()),
        new MashupContributor(incomingTopContext, ["/anything.mtrl"]),
    ]);
    Require(!tiedPlan.Success && tiedPlan.Code == ResultCode.MashupTargetMaterialDirectoryAmbiguous,
        "equally represented model-local material versions remain an explicit ambiguity");

    var bodyOnlyManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial("/mt_c0201b0001_bibo.mtrl",
                $"{bodyMaterialDirectory}/mt_c0201b0001_bibo.mtrl", 'e'),
        ],
    };
    var bodyOnlyContext = manifestRegistry.CreateContext(
        "chara/equipment/e8888/model/c0201e8888_top.mdl", 18,
        "body-only-mod", originalTarget, "Body Only", 42428, originalRoot, relative, bodyOnlyManifest);
    var bodyOnlyPlan = MashupPlanning.BuildMashupPlan(bodyOnlyContext,
    [
        new MashupContributor(bodyOnlyContext, ["/mt_c0201b0001_bibo.mtrl"]),
        new MashupContributor(incomingTopContext, ["/anything.mtrl"]),
    ]);
    Require(bodyOnlyPlan.Success && bodyOnlyPlan.Assignments[^1].GamePath ==
            "chara/equipment/e8888/material/v0001/mt_c0201e8888_top_b.mtrl",
        "models without a local active material derive the standard model-local fallback namespace");
    var uncapturedPubePlan = MashupPlanning.BuildMashupPlan(suitContext,
    [
        new MashupContributor(suitContext,
            [.. suitManifest.Materials.Select(item => item.ModelMaterial), "/mt_c0201b0001_bibopube.mtrl"]),
        new MashupContributor(incomingTopContext, ["/anything.mtrl", "/mt_c0201b0001_bibopube.mtrl"]),
    ]);
    Require(uncapturedPubePlan.Success &&
            uncapturedPubePlan.Assignments.Count(item => item.PassThrough) == 2 &&
            uncapturedPubePlan.Assignments.Where(item => item.PassThrough).All(item =>
                item.Alias == "/mt_c0201b0001_bibopube.mtrl" && item.ModelMaterial == item.Alias) &&
            uncapturedPubePlan.Assignments.Single(item => item.ModelMaterial == "/anything.mtrl").Alias ==
            "/mt_c0201e6106_top_b.mtrl",
        "shared body materials missing from a manifest pass through unchanged instead of failing the mashup");

    var duplicateAliasManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial("/first.mtrl", "custom/one/shared.mtrl", '1'),
            CapturedMaterial("/second.mtrl", "custom/two/shared.mtrl", '2'),
        ],
    };
    var duplicateAliasContext = manifestRegistry.CreateContext(
        "chara/equipment/e8889/model/c0201e8889_top.mdl", 19,
        "duplicate-alias-mod", originalTarget, "Duplicate Alias", 42428, originalRoot, relative,
        duplicateAliasManifest);
    var sameBasenamePlan = MashupPlanning.BuildMashupPlan(duplicateAliasContext,
    [
        new MashupContributor(duplicateAliasContext, ["/first.mtrl", "/second.mtrl"]),
    ]);
    Require(sameBasenamePlan.Success &&
            sameBasenamePlan.Assignments.Select(item => item.Alias).SequenceEqual(
                ["/first.mtrl", "/second.mtrl"]),
        "same-basename active materials from different directories retain distinct model aliases");
    var duplicateAliasPlan = MashupPlanning.BuildMashupPlan(duplicateAliasContext,
    [
        new MashupContributor(duplicateAliasContext, ["/first.mtrl"]),
        new MashupContributor(duplicateAliasContext, ["/first.mtrl"]),
    ]);
    Require(!duplicateAliasPlan.Success && duplicateAliasPlan.Code == ResultCode.MashupMaterialAliasConflict,
        "duplicate active model aliases remain rejected");

    var duplicatePathManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial("/first.mtrl", "custom/shared.mtrl", '3'),
            CapturedMaterial("/second.mtrl", "custom/shared.mtrl", '4'),
        ],
    };
    var duplicatePathContext = manifestRegistry.CreateContext(
        "chara/equipment/e8890/model/c0201e8890_top.mdl", 20,
        "duplicate-path-mod", originalTarget, "Duplicate Path", 42428, originalRoot, relative,
        duplicatePathManifest);
    var duplicatePathPlan = MashupPlanning.BuildMashupPlan(duplicatePathContext,
    [
        new MashupContributor(duplicatePathContext, ["/first.mtrl", "/second.mtrl"]),
    ]);
    Require(!duplicatePathPlan.Success && duplicatePathPlan.Code == ResultCode.MashupMaterialPathConflict,
        "duplicate active virtual material paths remain rejected");

    var materialAddressA = MashupService.ContentAddressedMashupMaterialPath(
        "0123456789abcdef", [1, 2, 3]);
    var materialAddressARepeat = MashupService.ContentAddressedMashupMaterialPath(
        "0123456789abcdef", [1, 2, 3]);
    var materialAddressB = MashupService.ContentAddressedMashupMaterialPath(
        "0123456789abcdef", [3, 2, 1]);
    Require(materialAddressA == materialAddressARepeat && materialAddressA != materialAddressB &&
            materialAddressA.EndsWith(".mtrl", StringComparison.Ordinal),
        "rewritten materials use deterministic content-addressed physical paths independent of source basenames");

    static MaterialDependency ModCoverageMaterial(
        string modelMaterial, string gamePath, string sourceModDirectory, string sourceRelativePath,
        string sha256) => new()
    {
        ModelMaterial = modelMaterial,
        GamePath = gamePath,
        Resource = new SourceResourceLocator
        {
            Kind = InstantEditImportContext.ModSource,
            GamePath = gamePath,
            SourceModDirectory = sourceModDirectory,
            SourceRelativePath = sourceRelativePath,
            Sha256 = sha256,
        },
        Textures = [],
    };

    const string coverageGamePath = "chara/equipment/e0118/material/v0001/mt_coverage.mtrl";
    // ---- Material coverage evaluation for export redraw warnings ----
    var coverageOutputPath = Path.Combine(testRoot, "CoverageOutput", "Files", "coverage.mtrl");
    Directory.CreateDirectory(Path.GetDirectoryName(coverageOutputPath)!);
    var coverageBytes = Encoding.UTF8.GetBytes("captured coverage material");
    File.WriteAllBytes(coverageOutputPath, coverageBytes);
    var coverageHash = Convert.ToHexString(SHA256.HashData(coverageBytes));
    const string coverageTextureGamePath = "chara/equipment/e0118/texture/coverage_d.tex";
    var coverageTextureOutputPath = Path.Combine(testRoot, "CoverageOutput", "Files", "coverage.tex");
    var coverageTextureBytes = Encoding.UTF8.GetBytes("captured coverage texture");
    File.WriteAllBytes(coverageTextureOutputPath, coverageTextureBytes);
    var coverageTextureHash = Convert.ToHexString(SHA256.HashData(coverageTextureBytes));
    var coverageMaterial = ModCoverageMaterial(
        "/mt_coverage.mtrl", coverageGamePath, "external-material-mod", "Files/coverage.mtrl", coverageHash) with
    {
        Textures =
        [
            new TextureDependency
            {
                StoredGamePath = coverageTextureGamePath,
                EffectiveGamePath = coverageTextureGamePath,
                Flags = 0,
                Resource = new SourceResourceLocator
                {
                    Kind = InstantEditImportContext.ModSource,
                    GamePath = coverageTextureGamePath,
                    SourceModDirectory = "external-texture-mod",
                    SourceRelativePath = "Files/coverage.tex",
                    Sha256 = coverageTextureHash,
                },
            },
        ],
    };
    var coverageContext = incomingTopContext with
    {
        ResourceManifest = new ResourceDependencyManifest { Materials = [coverageMaterial] },
    };
    var coverageResource = new PenumbraModResource(
        coverageGamePath, coverageOutputPath, "Files/coverage.mtrl", "", []);
    var coverageTextureResource = new PenumbraModResource(
        coverageTextureGamePath, coverageTextureOutputPath, "Files/coverage.tex", "", []);
    var matchingCoverage = await ModResourceScanner.EvaluateMaterialCoverageAsync(
        customTopContext,
        [new MashupContributor(coverageContext, ["/mt_coverage.mtrl"])],
        [coverageResource, coverageTextureResource]);
    Require(matchingCoverage.Available && matchingCoverage.Covered && matchingCoverage.Missing.Count == 0,
        "material coverage accepts an effective game path with matching captured bytes");
    File.Delete(coverageOutputPath);
    var missingCoverage = await ModResourceScanner.EvaluateMaterialCoverageAsync(
        customTopContext,
        [new MashupContributor(coverageContext, ["/mt_coverage.mtrl"])],
        []);
    Require(missingCoverage.Available && !missingCoverage.Covered && missingCoverage.Missing.Count == 2 &&
            missingCoverage.Missing.Select(item => item.ResourceType).ToHashSet().SetEquals(["material", "texture"]),
        "material coverage reports required material and texture files absent from the output mod");
    File.WriteAllBytes(coverageOutputPath, Encoding.UTF8.GetBytes("different coverage material"));
    var differingHashCoverage = await ModResourceScanner.EvaluateMaterialCoverageAsync(
        customTopContext,
        [new MashupContributor(coverageContext, ["/mt_coverage.mtrl"])],
        [coverageResource, coverageTextureResource]);
    Require(differingHashCoverage.Available && !differingHashCoverage.Covered &&
            differingHashCoverage.Missing.Count == 1,
        "material coverage rejects an output material with the same path but different bytes");
    File.WriteAllBytes(coverageOutputPath, coverageBytes);
    File.Delete(coverageTextureOutputPath);
    var missingTextureCoverage = await ModResourceScanner.EvaluateMaterialCoverageAsync(
        customTopContext,
        [new MashupContributor(coverageContext, ["/mt_coverage.mtrl"])],
        [coverageResource]);
    Require(missingTextureCoverage.Available && !missingTextureCoverage.Covered &&
            missingTextureCoverage.Missing is [{ ResourceType: "texture", GamePath: coverageTextureGamePath }],
        "material coverage detects a texture-only miss even when its parent material is covered");
    var sameModCoverageContext = coverageContext with
    {
        ResourceManifest = new ResourceDependencyManifest
        {
            Materials = [ModCoverageMaterial(
                "/mt_coverage.mtrl", coverageGamePath, customTopContext.SourceModDirectory!,
                "Files/coverage.mtrl", new string('0', 64))],
        },
    };
    var sameModCoverage = await ModResourceScanner.EvaluateMaterialCoverageAsync(
        customTopContext,
        [new MashupContributor(sameModCoverageContext, ["/mt_coverage.mtrl"])],
        []);
    Require(sameModCoverage.Available && sameModCoverage.Covered,
        "material coverage ignores dependencies sourced from the active output mod");
    var gameDataCoverageContext = coverageContext with
    {
        ResourceManifest = new ResourceDependencyManifest
        {
            Materials =
            [
                new MaterialDependency
                {
                    ModelMaterial = "/mt_game.mtrl",
                    GamePath = coverageGamePath,
                    Resource = new SourceResourceLocator
                    {
                        Kind = InstantEditImportContext.GameSource,
                        GamePath = coverageGamePath,
                        Sha256 = new string('0', 64),
                    },
                    Textures = [],
                },
            ],
        },
    };
    var gameDataCoverage = await ModResourceScanner.EvaluateMaterialCoverageAsync(
        customTopContext,
        [new MashupContributor(gameDataCoverageContext, ["/mt_game.mtrl"])],
        []);
    Require(gameDataCoverage.Available && gameDataCoverage.Covered,
        "material coverage ignores game-data material dependencies");
    var uncapturedBodyCoverage = await ModResourceScanner.EvaluateMaterialCoverageAsync(
        customTopContext,
        [new MashupContributor(gameDataCoverageContext, ["/mt_c0201b0001_bibopube.mtrl"])],
        []);
    Require(uncapturedBodyCoverage.Available && uncapturedBodyCoverage.Covered,
        "material coverage ignores uncaptured shared body materials like mashup planning");
    var externalBodyCoverageContext = coverageContext with
    {
        ResourceManifest = new ResourceDependencyManifest
        {
            Materials = [ModCoverageMaterial(
                "/mt_c0201b0001_bibo.mtrl",
                $"{bodyMaterialDirectory}/mt_c0201b0001_bibo.mtrl",
                "external-body-mod",
                "Files/bibo.mtrl",
                new string('1', 64))],
        },
    };
    var externalBodyCoverage = await ModResourceScanner.EvaluateMaterialCoverageAsync(
        customTopContext,
        [new MashupContributor(externalBodyCoverageContext, ["/mt_c0201b0001_bibo.mtrl"])],
        []);
    Require(externalBodyCoverage.Available && externalBodyCoverage.Covered,
        "material coverage ignores external shared body materials");
    Require(MashupPlanning.IsValidMashupContributorCount("new_mod", 1) &&
            !MashupPlanning.IsValidMashupContributorCount("active_mod", 1) &&
            MashupPlanning.IsValidMashupContributorCount("active_mod", 2),
        "active-mod mashup requests still require at least two contributors");
    var customHairManifest = new ResourceDependencyManifest
    {
        Materials =
        [
            CapturedMaterial(
                "/customhair.mtrl",
                "chara/human/c0201/obj/hair/h0154/material/v0001/customhair.mtrl",
                '2'),
        ],
    };
    var customHairContext = manifestRegistry.CreateContext(
        "chara/human/c0801/obj/hair/h0154/model/c0801h0154_hir.mdl", 13,
        "custom-hair", originalTarget, "Custom Hair", 42428, originalRoot, relative, customHairManifest);
    var customHairPlan = MashupPlanning.BuildMashupPlan(customHairContext,
    [
        new MashupContributor(customHairContext, ["/customhair.mtrl"]),
        new MashupContributor(incomingTopContext, ["/anything.mtrl"]),
    ]);
    Require(customHairPlan.Success &&
            customHairPlan.Assignments[1].Alias == "/mt_c0201h0154_hir_b_c0801.mtrl",
        "custom race-swapped target materials derive canonical components from the captured material directory");

    // Some converted hair models name their material as "/" plus its full game path.
    const string fullPathHairMaterial =
        "chara/human/c0201/obj/hair/h0154/material/v0001/mt_c0201h0154_c0801_hir_b.mtrl";
    var fullPathHairContext = manifestRegistry.CreateContext(
        "chara/human/c0801/obj/hair/h0154/model/c0801h0154_hir.mdl", 22,
        "full-path-hair", originalTarget, "Full Path Hair", 42428, originalRoot, relative,
        new ResourceDependencyManifest { Materials = [CapturedMaterial("/" + fullPathHairMaterial, fullPathHairMaterial, '5')] });
    var fullPathHairPlan = MashupPlanning.BuildMashupPlan(fullPathHairContext,
    [
        new MashupContributor(fullPathHairContext, ["/" + fullPathHairMaterial]),
        new MashupContributor(incomingTopContext, ["/anything.mtrl"]),
    ]);
    Require(fullPathHairPlan.Success &&
            fullPathHairPlan.Assignments[0].Alias == "/" + fullPathHairMaterial &&
            fullPathHairPlan.Assignments[0].GamePath == fullPathHairMaterial &&
            fullPathHairPlan.Assignments[1].Alias == "/mt_c0201h0154_hir_b_c0801.mtrl",
        "an active material named by its full game path keeps that name in the mashup");
    var mismatchedFullPathContext = manifestRegistry.CreateContext(
        "chara/human/c0801/obj/hair/h0154/model/c0801h0154_hir.mdl", 23,
        "mismatched-full-path-hair", originalTarget, "Mismatched Full Path Hair", 42428, originalRoot, relative,
        new ResourceDependencyManifest
        {
            Materials =
            [
                CapturedMaterial(
                    "/chara/human/c0201/obj/hair/h0154/material/v0001/mt_other.mtrl", fullPathHairMaterial, '6'),
            ],
        });
    var mismatchedFullPathPlan = MashupPlanning.BuildMashupPlan(mismatchedFullPathContext,
    [
        new MashupContributor(mismatchedFullPathContext,
            ["/chara/human/c0201/obj/hair/h0154/material/v0001/mt_other.mtrl"]),
    ]);
    Require(!mismatchedFullPathPlan.Success && mismatchedFullPathPlan.Code == ResultCode.MashupMaterialAliasUnsafe,
        "a full-path material name that differs from its loaded path stays refused");

    const string activeMashupHair = "chara/human/c0801/obj/hair/h0004/model/c0801h0004_hir.mdl";
    const string sourceMashupHair = "chara/human/c0801/obj/hair/h0154/model/c0801h0154_hir.mdl";
    const string sourceMashupTexture =
        "chara/human/c0801/obj/hair/h0154/texture/c0801h0154_hir_b_mask_3098977960_beb563fd.tex";
    const string targetMashupTexture =
        "chara/human/c0801/obj/hair/h0004/texture/c0801h0004_hir_b_mask_3098977960_beb563fd.tex";
    var retargetedHairTexture = MashupPlanning.RetargetMashupTexturePath(
        activeMashupHair, sourceMashupHair, sourceMashupTexture);
    Require(retargetedHairTexture == targetMashupTexture,
        "mashup textures retain their suffix while retargeting h0154 to h0004");

    const string sourceGearModel = "chara/equipment/e9999/model/c0201e9999_top.mdl";
    const string targetGearModel = "chara/equipment/e0118/model/c0101e0118_top.mdl";
    Require(MashupPlanning.RetargetMashupTexturePath(
            targetGearModel,
            sourceGearModel,
            "custom/source/c0201e9999_top_b_norm_hash.tex") ==
            "chara/equipment/e0118/texture/c0101e0118_top_b_norm_hash.tex",
        "equipment mashup textures retarget race and equipment identities");

    const string sourceWeaponModel = "chara/weapon/w1234/obj/body/b0001/model/c0101w1234b0001.mdl";
    const string targetWeaponModel = "chara/weapon/w5678/obj/body/b0002/model/c0101w5678b0002.mdl";
    Require(MashupPlanning.RetargetMashupTexturePath(
            targetWeaponModel,
            sourceWeaponModel,
            "chara/weapon/w1234/obj/body/b0001/texture/c0101w1234b0001_d_hash.tex") ==
            "chara/weapon/w5678/obj/body/b0002/texture/c0101w5678b0002_d_hash.tex",
        "weapon mashup textures retarget every model identity component");

    const string textureHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    var targetDx11Texture = ModPaths.Dx11TexturePath(targetMashupTexture, 0x8000);
    var existingTargetHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [targetDx11Texture] = textureHash,
    };
    var existingTargetMappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [targetDx11Texture] = "Files/existing.tex",
    };
    var reusedTexturePath = MashupPlanning.PlanMashupTexturePath(
        activeMashupHair,
        sourceMashupHair,
        sourceMashupTexture,
        "c",
        "normal",
        0,
        [((ushort)0x8000, textureHash)],
        existingTargetHashes,
        existingTargetMappings);
    Require(reusedTexturePath == targetMashupTexture &&
            !MashupPlanning.MashupTexturePathConflicts(
                reusedTexturePath, [((ushort)0x8000, textureHash)], existingTargetHashes) &&
            targetDx11Texture.Contains("h0004", StringComparison.Ordinal) &&
            !targetDx11Texture.Contains("h0154", StringComparison.Ordinal),
        "identical DX11 textures reuse the retargeted effective path");

    existingTargetHashes[targetDx11Texture] = new string('b', 64);
    var collisionTexturePath = MashupPlanning.PlanMashupTexturePath(
        activeMashupHair,
        sourceMashupHair,
        sourceMashupTexture,
        "c",
        "normal",
        0,
        [((ushort)0x8000, textureHash)],
        existingTargetHashes,
        existingTargetMappings);
    Require(collisionTexturePath ==
            "chara/human/c0801/obj/hair/h0004/texture/c0801h0004_hir_c_n.tex",
        "different texture bytes colliding after retargeting receive a target-family alias");

    var slotlessCollisionPath = MashupPlanning.PlanMashupTexturePath(
        activeMashupHair,
        sourceMashupHair,
        sourceMashupTexture,
        null,
        "mask",
        1,
        [((ushort)0x8000, textureHash)],
        existingTargetHashes,
        existingTargetMappings);
    Require(slotlessCollisionPath ==
            "chara/human/c0801/obj/hair/h0004/texture/c0801h0004_hir_a_s.tex",
        "custom preserved materials use slot a for generated texture collision names");

    var retargetedMaterial = MashupPlanning.RewriteMaterialTexturePaths(
        MinimalMaterial(sourceMashupTexture, 0x8000, 2176),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [sourceMashupTexture] = targetMashupTexture,
        });
    var retargetedMaterialText = Encoding.UTF8.GetString(retargetedMaterial);
    Require(retargetedMaterialText.Contains(targetMashupTexture, StringComparison.Ordinal) &&
            !retargetedMaterialText.Contains("h0154", StringComparison.Ordinal) &&
            BitConverter.ToUInt16(retargetedMaterial, 18) == 0x8000,
        "MTRL rewriting retains DX11 flags and removes the contributor model identity");

    Require(MashupPlanning.AllocateMashupTexturePath(
            hairContext.GamePath, 'c', "normal", 0,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)) ==
            "chara/human/c0801/obj/hair/h0154/texture/c0801h0154_hir_c_n.tex",
        "texture conflicts use the target item stem, assigned material slot, and sampler role");
    var overflowMaterials = Enumerable.Range(0, 26)
        .Select(index => CapturedMaterial(
            $"/custom_{index:D2}.mtrl",
            $"custom/materials/custom_{index:D2}.mtrl",
            'a'))
        .ToArray();
    var overflowManifest = new ResourceDependencyManifest { Materials = overflowMaterials };
    var overflowContext = manifestRegistry.CreateContext(
        "chara/equipment/e9998/model/c0201e9998_top.mdl", 12,
        "overflow-top", originalTarget, "Overflow Top", 42428, originalRoot, relative, overflowManifest);
    var overflowPlan = MashupPlanning.BuildMashupPlan(customTopContext,
    [
        new MashupContributor(customTopContext, ["/bloodspiller.mtrl"]),
        new MashupContributor(overflowContext, overflowMaterials.Select(item => item.ModelMaterial).ToArray()),
    ]);
    Require(!overflowPlan.Success && overflowPlan.Code == ResultCode.MashupMaterialSlotsExhausted,
        "mashup planning rejects more incoming materials than canonical b through z can hold");

    const string rewrittenTexture = "chara/equipment/e0001/texture/c0101e0001_top_b_n.tex";
    var rewrittenMaterial = MashupPlanning.RewriteMaterialTexturePaths(
        MinimalMaterial("a.tex", 0x8000, 2176),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["a.tex"] = rewrittenTexture,
        });
    Require(Encoding.UTF8.GetString(rewrittenMaterial).Contains(rewrittenTexture, StringComparison.Ordinal) &&
            BitConverter.ToUInt16(rewrittenMaterial, 18) == 0x8000,
        "Dawntrail MTRL rewriting grows short string tables and preserves DX11 texture flags");
    var rewrittenLegacyMaterial = MashupPlanning.RewriteMaterialTexturePaths(
        MinimalMaterial("legacy.tex", 0, 512),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["legacy.tex"] = rewrittenTexture,
        });
    Require(Encoding.UTF8.GetString(rewrittenLegacyMaterial).Contains(rewrittenTexture, StringComparison.Ordinal),
        "legacy MTRL rewriting reparses after string-table growth");

    var mashupMappings = new Dictionary<string, string>
    {
        [effectiveHairPath] = "Files/xiv-instant-edit/mashups/test/model.mdl",
        ["chara/equipment/e0001/material/v0001/mt_test.mtrl"] =
            "Files/xiv-instant-edit/mashups/test/materials/mt_test.mtrl",
    };
    var mashupFileSwaps = new Dictionary<string, string>
    {
        ["chara/equipment/e0001/material/v0001/mt_external.mtrl"] =
            "chara/equipment/e9999/material/v0001/mt_external.mtrl",
    };
    // ---- Markerless mashup migration ----
    var markerlessMashupRoot = Path.Combine(testRoot, "MarkerlessMashup");
    var markerlessMapping = new Dictionary<string, string>
    {
        [effectiveHairPath] = "Files/xiv-instant-edit/mashups/test/model.mdl",
    };
    Directory.CreateDirectory(Path.Combine(markerlessMashupRoot, "Files", "xiv-instant-edit", "mashups", "test"));
    File.WriteAllBytes(
        Path.Combine(markerlessMashupRoot, "Files", "xiv-instant-edit", "mashups", "test", "model.mdl"),
        [1, 2, 3]);
    File.WriteAllText(Path.Combine(markerlessMashupRoot, "meta.json"),
        ModMetadata.CreateV4ModMetadata(
            "Markerless Mashup", "XIV Instant Edit", "", "",
            new JsonObject
            {
                ["Files"] = new JsonObject { [effectiveHairPath] = markerlessMapping[effectiveHairPath] },
                ["FileSwaps"] = new JsonObject(mashupFileSwaps.Select(pair =>
                    KeyValuePair.Create<string, JsonNode?>(pair.Key, pair.Value))),
                ["Manipulations"] = new JsonArray(),
            }).ToJsonString());
    var markerlessValidation = true;
    try
    {
        MashupPlanning.ValidateStagedMashupMod(
            markerlessMashupRoot, "Markerless Mashup", markerlessMapping,
            expectedFileSwaps: mashupFileSwaps);
    }
    catch
    {
        markerlessValidation = false;
    }
    Require(markerlessValidation &&
            !File.Exists(Path.Combine(markerlessMashupRoot, ".instant-edit-owner.json")),
        "new mashup staging validates without creating an ownership marker");

    // ---- Vanilla game-model staging ----
    var vanillaStageRoot = Path.Combine(testRoot, "VanillaStage");
    Directory.CreateDirectory(vanillaStageRoot);
    var stagedVanillaRelative = MashupPlanning.StageGameModelMod(
        vanillaStageRoot, "Vanilla Model Edit", vanillaConsumer, [10, 11, 12]);
    var stagedVanillaMeta = JsonNode.Parse(
        File.ReadAllText(Path.Combine(vanillaStageRoot, "meta.json")))!.AsObject();
    var stagedVanillaDefault = stagedVanillaMeta["DefaultData"]!.AsObject();
    Require(stagedVanillaRelative == "Files/" + vanillaConsumer &&
            stagedVanillaMeta["FileVersion"]!.GetValue<int>() == 4 &&
            Guid.TryParse(stagedVanillaMeta["Identifier"]!.GetValue<string>(), out _) &&
            ModMetadata.ReadModStableIdentifierForRegression(vanillaStageRoot) ==
                Guid.Parse(stagedVanillaMeta["Identifier"]!.GetValue<string>()) &&
            DateTimeOffset.TryParse(stagedVanillaMeta["LastWrite"]!.GetValue<string>(), out _) &&
            stagedVanillaMeta["Author"]!.GetValue<string>() == "XIV Instant Edit" &&
            stagedVanillaMeta["Groups"]!.AsArray().Count == 0 &&
            stagedVanillaDefault["Files"]!.AsObject().Count == 1 &&
            stagedVanillaDefault["Files"]![vanillaConsumer]!.GetValue<string>() == stagedVanillaRelative &&
            stagedVanillaDefault["Manipulations"]!.AsArray().Count == 0 &&
            File.ReadAllBytes(Path.Combine(
                vanillaStageRoot, stagedVanillaRelative.Replace('/', Path.DirectorySeparatorChar)))
                .SequenceEqual(new byte[] { 10, 11, 12 }) &&
            !File.Exists(Path.Combine(vanillaStageRoot, ".instant-edit-owner.json")) &&
            !File.Exists(Path.Combine(vanillaStageRoot, "default_mod.json")) &&
            Directory.GetFiles(vanillaStageRoot, "group_*.json").Length == 0 &&
            Directory.GetFiles(vanillaStageRoot, "*.mtrl", SearchOption.AllDirectories).Length == 0 &&
            Directory.GetFiles(vanillaStageRoot, "*.tex", SearchOption.AllDirectories).Length == 0,
        "first vanilla export stages one v4 meta.json without legacy metadata or copied dependencies");
    var unsafeVanillaStageRejected = false;
    try
    {
        MashupPlanning.StageGameModelMod(vanillaStageRoot, "Unsafe Edit", "../outside.mdl", [1]);
    }
    catch (InvalidDataException)
    {
        unsafeVanillaStageRejected = true;
    }
    Require(unsafeVanillaStageRejected,
        "vanilla mod staging rejects consumer-path traversal before writing files");

    // ---- v4 manipulation capture (Single, Multi, and Combining selections) ----
    var manipulationV4Root = Path.Combine(testRoot, "ManipulationsV4");
    Directory.CreateDirectory(manipulationV4Root);
    File.WriteAllText(Path.Combine(manipulationV4Root, "meta.json"), new JsonObject
    {
        ["FileVersion"] = 4,
        ["Identifier"] = Guid.NewGuid(),
        ["LastWrite"] = DateTime.UtcNow,
        ["Name"] = "Manipulations V4",
        ["DefaultData"] = new JsonObject
        {
            ["Manipulations"] = new JsonArray
            {
                new JsonObject
                {
                    ["Type"] = "Eqp",
                    ["Manipulation"] = new JsonObject { ["SetId"] = 1, ["Slot"] = "Body", ["Entry"] = 99 },
                },
                new JsonObject { ["Type"] = "Atr", ["Entry"] = "default" },
            },
        },
        ["Groups"] = new JsonArray
        {
            new JsonObject
            {
                ["Id"] = Guid.NewGuid(),
                ["Type"] = "Multi",
                ["Name"] = "Details",
                ["Priority"] = 2,
                ["Options"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["Id"] = Guid.NewGuid(),
                        ["Name"] = "Enabled Detail",
                        ["Manipulations"] = new JsonArray
                        {
                            new JsonObject { ["Type"] = "Eqdp", ["Entry"] = "multi-1" },
                            new JsonObject { ["Type"] = "Imc", ["Entry"] = "multi-2" },
                        },
                    },
                    new JsonObject
                    {
                        ["Id"] = Guid.NewGuid(),
                        ["Name"] = "Disabled Detail",
                        ["Manipulations"] = new JsonArray { new JsonObject { ["Type"] = "Imc", ["Entry"] = "disabled" } },
                    },
                },
            },
            new JsonObject
            {
                ["Id"] = Guid.NewGuid(),
                ["Type"] = "Combining",
                ["Name"] = "Combined",
                ["Priority"] = 5,
                ["Options"] = new JsonArray(
                    new JsonObject { ["Id"] = Guid.NewGuid(), ["Name"] = "First" },
                    new JsonObject { ["Id"] = Guid.NewGuid(), ["Name"] = "Second" }),
                ["Containers"] = new JsonArray(
                    new JsonObject(),
                    new JsonObject { ["Manipulations"] = new JsonArray { new JsonObject { ["Type"] = "Atr", ["Entry"] = "first" } } },
                    new JsonObject { ["Manipulations"] = new JsonArray { new JsonObject { ["Type"] = "Atr", ["Entry"] = "second" } } },
                    new JsonObject { ["Manipulations"] = new JsonArray { new JsonObject { ["Type"] = "Atr", ["Entry"] = "combined" } } }),
            },
            new JsonObject
            {
                ["Id"] = Guid.NewGuid(),
                ["Type"] = "Single",
                ["Name"] = "Shape",
                ["Priority"] = 9,
                ["Options"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["Id"] = Guid.NewGuid(),
                        ["Name"] = "Enabled Shape",
                        ["Manipulations"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["Type"] = "Eqp",
                                ["Manipulation"] = new JsonObject { ["SetId"] = 1, ["Slot"] = "Body", ["Entry"] = 11 },
                            },
                            new JsonObject { ["Type"] = "Est", ["Entry"] = "high-2" },
                        },
                    },
                },
            },
        },
    }.ToJsonString());
    var v4Manipulations = ModOptionGroups.CaptureEffectiveManipulations(
        manipulationV4Root,
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Details"] = ["Enabled Detail"],
            ["Combined"] = ["First", "Second"],
            ["Shape"] = ["Enabled Shape"],
        });
    Require(v4Manipulations.Select(item => item!["Type"]!.GetValue<string>())
                .SequenceEqual(["Eqp", "Est", "Atr", "Eqdp", "Imc"]) &&
            v4Manipulations.All(item => item!["Entry"]?.GetValue<string>() != "disabled") &&
            v4Manipulations[0]!["Manipulation"]!["Entry"]!.GetValue<int>() == 11 &&
            v4Manipulations[2]!["Entry"]!.GetValue<string>() == "combined",
        "v4 manipulation capture applies Single, Multi, and Combining selections before DefaultData");
    var copiedDefault = MashupPlanning.CreateMashupDefaultData(
        mashupMappings, v4Manipulations, mashupFileSwaps);
    Require(JsonNode.DeepEquals(copiedDefault["Manipulations"], v4Manipulations) &&
            copiedDefault["FileSwaps"]!.AsObject().Count == mashupFileSwaps.Count,
        "new-mod default data preserves active manipulations and pass-through FileSwaps");

    // ---- groups whose names differ only in case keep their own selections ----
    var caseTwinRoot = Path.Combine(testRoot, "CaseTwinGroups");
    Directory.CreateDirectory(caseTwinRoot);
    JsonObject CaseTwinOption(string name, string attribute, string gamePath, string file) => new()
    {
        ["Id"] = Guid.NewGuid(),
        ["Name"] = name,
        ["Files"] = new JsonObject { [gamePath] = file },
        ["Manipulations"] = new JsonArray
        {
            new JsonObject
            {
                ["Type"] = "Atr",
                ["Manipulation"] = new JsonObject { ["Attribute"] = attribute, ["Entry"] = true },
            },
        },
    };
    foreach (var caseTwinFile in new[] { "upper_a/part.tex", "upper_b/part.tex", "lower_a/part.tex", "lower_b/part.tex" })
    {
        Directory.CreateDirectory(Path.Combine(caseTwinRoot, Path.GetDirectoryName(caseTwinFile)!));
        File.WriteAllText(Path.Combine(caseTwinRoot, caseTwinFile), caseTwinFile);
    }
    File.WriteAllText(Path.Combine(caseTwinRoot, "meta.json"), new JsonObject
    {
        ["FileVersion"] = 4,
        ["Identifier"] = Guid.NewGuid(),
        ["LastWrite"] = DateTime.UtcNow,
        ["Name"] = "Case Twin Groups",
        ["DefaultData"] = new JsonObject(),
        ["Groups"] = new JsonArray
        {
            new JsonObject
            {
                ["Id"] = Guid.NewGuid(),
                ["Type"] = "Single",
                ["Name"] = "TOP",
                ["Priority"] = 1,
                ["DefaultSettings"] = 1,
                ["Options"] = new JsonArray(
                    CaseTwinOption("A", "atr_upper_a", "chara/x/upper_a.tex", "upper_a/part.tex"),
                    CaseTwinOption("B", "atr_upper_b", "chara/x/upper_b.tex", "upper_b/part.tex")),
            },
            new JsonObject
            {
                ["Id"] = Guid.NewGuid(),
                ["Type"] = "Single",
                ["Name"] = "Top",
                ["Priority"] = 1,
                ["DefaultSettings"] = 1,
                ["Options"] = new JsonArray(
                    CaseTwinOption("A", "atr_lower_a", "chara/x/lower_a.tex", "lower_a/part.tex"),
                    CaseTwinOption("B", "atr_lower_b", "chara/x/lower_b.tex", "lower_b/part.tex")),
            },
        },
    }.ToJsonString());
    var caseTwinPicks = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        ["TOP"] = ["A"],
        ["Top"] = ["B"],
    };
    var caseTwinAttributes = ModOptionGroups.CaptureEffectiveManipulations(caseTwinRoot, caseTwinPicks)
        .Select(item => item!["Manipulation"]!["Attribute"]!.GetValue<string>())
        .OrderBy(name => name, StringComparer.Ordinal)
        .ToArray();
    Require(caseTwinAttributes.SequenceEqual(["atr_lower_b", "atr_upper_a"]),
        $"manipulation capture keeps groups whose names differ only in case apart: {string.Join(", ", caseTwinAttributes)}");
    var caseTwinSelection = ModOptionGroups.Selection(caseTwinRoot,
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["TOP"] = ["A"] });
    Require(caseTwinSelection.Count == 2 &&
            caseTwinSelection.TryGetValue("TOP", out var upperPicks) && upperPicks.SequenceEqual(["A"]) &&
            caseTwinSelection.TryGetValue("Top", out var lowerPicks) && lowerPicks.SequenceEqual(["B"]),
        "a group left out of the settings gets its default although a group differing only in case is set");
    var caseTwinFiles = ModOptionGroups.EffectiveFiles(caseTwinRoot, caseTwinPicks);
    Require(caseTwinFiles.Keys.OrderBy(path => path, StringComparer.Ordinal)
                .SequenceEqual(["chara/x/lower_b.tex", "chara/x/upper_a.tex"]),
        $"effective files keep groups whose names differ only in case apart: {string.Join(", ", caseTwinFiles.Keys)}");

    // ---- v4 mashup group creation and metadata preservation ----
    var v4Root = Path.Combine(testRoot, "MashupV4");
    Directory.CreateDirectory(v4Root);
    var v4ModId = Guid.NewGuid();
    var originalLastWrite = DateTime.UtcNow.AddHours(-1);
    const string strayLegacy = "{\"Version\":0,\"Files\":{\"ignored\":\"ignored\"}}";
    File.WriteAllText(Path.Combine(v4Root, "default_mod.json"), strayLegacy);
    File.WriteAllText(Path.Combine(v4Root, "meta.json"), new JsonObject
    {
        ["FileVersion"] = 4,
        ["Identifier"] = v4ModId,
        ["LastWrite"] = originalLastWrite,
        ["Name"] = "Keep Me",
        ["Custom"] = 17,
        ["PageNames"] = new JsonObject { ["1"] = "One" },
        ["DefaultData"] = null,
        ["Groups"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Single",
            ["Id"] = Guid.Parse("b8297758-0ef7-4ca0-8b9d-c08421c1ab2c"),
            ["Name"] = "Existing",
            ["Priority"] = 3,
            ["Page"] = 1,
            ["Layout"] = new JsonArray("Hide"),
            ["Condition"] = new JsonObject { ["Type"] = "True" },
            ["Options"] = new JsonArray(new JsonObject
            {
                ["Id"] = Guid.NewGuid(),
                ["Name"] = "Existing",
                ["Layout"] = new JsonArray("Separator"),
                ["Color"] = 3,
            }),
        }),
    }.ToJsonString());
    Require(MashupPlanning.WriteMashupGroup(
            v4Root, "Mashup", mashupMappings, manipulations: v4Manipulations,
            fileSwaps: mashupFileSwaps) is null,
        "v4 mashup group creation succeeds");
    var updatedV4 = JsonNode.Parse(File.ReadAllText(Path.Combine(v4Root, "meta.json")))!.AsObject();
    Require(updatedV4["Identifier"]!.GetValue<string>() == v4ModId.ToString() &&
            updatedV4["Custom"]!.GetValue<int>() == 17 && updatedV4["Groups"]!.AsArray().Count == 2 &&
            updatedV4["PageNames"]!["1"]!.GetValue<string>() == "One" &&
            updatedV4["Groups"]![0]!["Layout"]!.AsArray().Count == 1 &&
            updatedV4["Groups"]![0]!["Condition"]!["Type"]!.GetValue<string>() == "True" &&
            updatedV4["Groups"]![0]!["Options"]![0]!["Color"]!.GetValue<int>() == 3 &&
            updatedV4["Groups"]!.AsArray()[1]!["Options"]!.AsArray()[1]!["Files"]!.AsObject().Count ==
            mashupMappings.Count &&
            updatedV4["Groups"]!.AsArray()[1]!["Options"]!.AsArray()[1]!["FileSwaps"]!.AsObject().Count ==
            mashupFileSwaps.Count &&
            JsonNode.DeepEquals(updatedV4["Groups"]![1]!["Options"]![1]!["Manipulations"], v4Manipulations) &&
            Guid.TryParse(updatedV4["Groups"]![1]!["Id"]!.GetValue<string>(), out _) &&
            updatedV4["Groups"]![1]!["Options"]!.AsArray().All(option => Guid.TryParse(option!["Id"]!.GetValue<string>(), out _)) &&
            DateTimeOffset.Parse(updatedV4["LastWrite"]!.GetValue<string>()) > originalLastWrite &&
            File.ReadAllText(Path.Combine(v4Root, "default_mod.json")) == strayLegacy,
        "v4 mashup group creation preserves optional metadata and stray legacy files while assigning GUIDs and LastWrite");

    var cleanupModelPath = "chara/equipment/e0001/model/c0101e0001_top.mdl";
    // ---- v4 mod normalization and cleanup ----
    var cleanupV4Root = Path.Combine(testRoot, "CleanupV4");
    Directory.CreateDirectory(Path.Combine(cleanupV4Root, "legacy"));
    var cleanupTexturePath = "chara/equipment/e0001/texture/c0101e0001_top.tex";
    var cleanupGroupId = Guid.NewGuid();
    var cleanupOptionId = Guid.NewGuid();
    var cleanupModId = Guid.NewGuid();
    var cleanupLastWrite = DateTime.UtcNow.AddHours(-2);
    const string ignoredGroupJson = "{\"Name\":\"Ignored Legacy Group\"}";
    File.WriteAllBytes(Path.Combine(cleanupV4Root, "legacy", "first.tex"), [5, 4, 3]);
    File.WriteAllBytes(Path.Combine(cleanupV4Root, "legacy", "second.tex"), [5, 4, 3]);
    File.WriteAllBytes(Path.Combine(cleanupV4Root, "legacy", "unused.mtrl"), [2, 2, 2]);
    File.WriteAllText(Path.Combine(cleanupV4Root, "group_001.json"), ignoredGroupJson);
    File.WriteAllText(Path.Combine(cleanupV4Root, "meta.json"), new JsonObject
    {
        ["FileVersion"] = 4,
        ["Identifier"] = cleanupModId,
        ["LastWrite"] = cleanupLastWrite,
        ["Name"] = "Cleanup V4",
        ["Custom"] = 84,
        ["PageNames"] = new JsonObject { ["2"] = "Two" },
        ["DefaultData"] = new JsonObject
        {
            ["Files"] = new JsonObject { [cleanupTexturePath] = "legacy/first.tex" },
            ["FileSwaps"] = new JsonObject { ["old.path"] = "new.path" },
            ["Manipulations"] = new JsonArray { new JsonObject { ["Type"] = "Keep" } },
        },
        ["Groups"] = new JsonArray
        {
            new JsonObject
            {
                ["Id"] = cleanupGroupId,
                ["Type"] = "Single",
                ["Name"] = "Group",
                ["Page"] = 2,
                ["Layout"] = new JsonArray("Hide"),
                ["Condition"] = new JsonObject { ["Type"] = "True" },
                ["CustomGroup"] = 73,
                ["Options"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["Id"] = cleanupOptionId,
                        ["Name"] = "Option",
                        ["Files"] = new JsonObject { [cleanupTexturePath] = "legacy/second.tex" },
                        ["FileSwaps"] = new JsonObject { ["a"] = "b" },
                        ["Layout"] = new JsonArray("Separator"),
                        ["Color"] = 8,
                        ["CustomOption"] = "keep",
                    },
                },
            },
        },
    }.ToJsonString());
    var cleanupV4 = ModCleanup.NormalizeAndDeduplicateModForRegression(cleanupV4Root, "cleanup-v4");
    var cleanupV4Meta = JsonNode.Parse(File.ReadAllText(Path.Combine(cleanupV4Root, "meta.json")))!.AsObject();
    Require(cleanupV4.Warnings.Count == 0 && cleanupV4.PathRemap is not null &&
            cleanupV4Meta["Identifier"]!.GetValue<string>() == cleanupModId.ToString() &&
            cleanupV4Meta["Custom"]!.GetValue<int>() == 84 &&
            cleanupV4Meta["DefaultData"]!["Files"]![cleanupTexturePath]!.GetValue<string>() == "Files/" + cleanupTexturePath &&
            cleanupV4Meta["DefaultData"]!["FileSwaps"] is not null &&
            cleanupV4Meta["DefaultData"]!["Manipulations"] is not null &&
            cleanupV4Meta["PageNames"]!["2"]!.GetValue<string>() == "Two" &&
            cleanupV4Meta["Groups"]![0]!["Id"]!.GetValue<string>() == cleanupGroupId.ToString() &&
            cleanupV4Meta["Groups"]![0]!["Layout"]!.AsArray().Count == 1 &&
            cleanupV4Meta["Groups"]![0]!["Condition"]!["Type"]!.GetValue<string>() == "True" &&
            cleanupV4Meta["Groups"]![0]!["CustomGroup"]!.GetValue<int>() == 73 &&
            cleanupV4Meta["Groups"]![0]!["Options"]![0]!["Files"]![cleanupTexturePath]!.GetValue<string>() == "Files/" + cleanupTexturePath &&
            cleanupV4Meta["Groups"]![0]!["Options"]![0]!["FileSwaps"] is not null &&
            cleanupV4Meta["Groups"]![0]!["Options"]![0]!["Id"]!.GetValue<string>() == cleanupOptionId.ToString() &&
            cleanupV4Meta["Groups"]![0]!["Options"]![0]!["Color"]!.GetValue<int>() == 8 &&
            cleanupV4Meta["Groups"]![0]!["Options"]![0]!["CustomOption"]!.GetValue<string>() == "keep" &&
            DateTimeOffset.Parse(cleanupV4Meta["LastWrite"]!.GetValue<string>()) > cleanupLastWrite &&
            File.ReadAllText(Path.Combine(cleanupV4Root, "group_001.json")) == ignoredGroupJson &&
            !File.Exists(Path.Combine(cleanupV4Root, "legacy", "first.tex")) &&
            !File.Exists(Path.Combine(cleanupV4Root, "legacy", "second.tex")) &&
            File.Exists(Path.Combine(cleanupV4Root, "legacy", "unused.mtrl")),
        "v4 cleanup normalizes embedded mappings while preserving GUIDs, optional fields, extensions, stray legacy JSON, and unmapped files");

    // ---- Cleanup failure handling ----
    var cleanupFailureRoot = Path.Combine(testRoot, "CleanupFailure");
    Directory.CreateDirectory(cleanupFailureRoot);
    var cleanupFailurePath = Path.Combine(cleanupFailureRoot, "meta.json");
    File.WriteAllText(cleanupFailurePath, new JsonObject
    {
        ["FileVersion"] = 4,
        ["Identifier"] = Guid.NewGuid(),
        ["LastWrite"] = DateTime.UtcNow,
        ["Name"] = "Cleanup Failure",
        ["DefaultData"] = new JsonObject
        {
            ["Files"] = new JsonObject { [cleanupModelPath] = "missing/item.mdl" },
        },
        ["Groups"] = new JsonArray(),
    }.ToJsonString());
    var cleanupFailureBefore = File.ReadAllText(cleanupFailurePath);
    var cleanupFailure = ModCleanup.NormalizeAndDeduplicateModForRegression(cleanupFailureRoot, "cleanup-failure");
    Require(cleanupFailure.Warnings.Count == 1 && cleanupFailure.PathRemap is null &&
            File.ReadAllText(cleanupFailurePath) == cleanupFailureBefore,
        "cleanup failures warn and retain the committed mashup unchanged");

    // An old file another program holds can't be deleted once meta.json is written: the mod stays normalised.
    var cleanupHeldRoot = Path.Combine(testRoot, "CleanupHeld");
    var cleanupHeldFile = Path.Combine(cleanupHeldRoot, "legacy", "item.mdl");
    Directory.CreateDirectory(Path.GetDirectoryName(cleanupHeldFile)!);
    File.WriteAllBytes(cleanupHeldFile, [1, 2, 3]);
    File.WriteAllText(Path.Combine(cleanupHeldRoot, "meta.json"), new JsonObject
    {
        ["FileVersion"] = 4,
        ["Identifier"] = Guid.NewGuid(),
        ["LastWrite"] = DateTime.UtcNow,
        ["Name"] = "Cleanup Held",
        ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject { [cleanupModelPath] = "legacy/item.mdl" } },
        ["Groups"] = new JsonArray(),
    }.ToJsonString());
    (IReadOnlyList<string> Warnings, ModPathRemap? PathRemap) cleanupHeld;
    // Readers may share it (the clean-up hashes and snapshots it), but nobody may delete it.
    using (new FileStream(cleanupHeldFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        cleanupHeld = ModCleanup.NormalizeAndDeduplicateModForRegression(cleanupHeldRoot, "cleanup-held");
    var cleanupHeldMeta = JsonNode.Parse(File.ReadAllText(Path.Combine(cleanupHeldRoot, "meta.json")))!;
    Require(cleanupHeld.PathRemap is not null && cleanupHeld.Warnings is [var cleanupHeldWarning] &&
            cleanupHeldWarning.Contains("legacy/item.mdl", StringComparison.Ordinal) &&
            cleanupHeldMeta["DefaultData"]!["Files"]![cleanupModelPath]!.GetValue<string>() == "Files/" + cleanupModelPath &&
            File.Exists(Path.Combine(cleanupHeldRoot, "Files", cleanupModelPath.Replace('/', Path.DirectorySeparatorChar))) &&
            File.Exists(cleanupHeldFile),
        "cleanup: an old file that can't be deleted is a warning naming it, and the mod stays normalised");

    // A Studio save while the clean-up writes its files: the clean-up refuses and undoes only its own files.
    var cleanupRaceRoot = Path.Combine(testRoot, "CleanupRace");
    var cleanupRaceLegacy = Path.Combine(cleanupRaceRoot, "legacy", "item.mdl");
    var cleanupRaceReadme = Path.Combine(cleanupRaceRoot, "Files", "readme.txt");
    var cleanupRaceCanonical = Path.Combine(cleanupRaceRoot, "Files", cleanupModelPath.Replace('/', Path.DirectorySeparatorChar));
    var cleanupRaceStudioFile = Path.Combine(cleanupRaceRoot, "studio", "new.mtrl");
    var cleanupRaceMetaPath = Path.Combine(cleanupRaceRoot, "meta.json");
    Directory.CreateDirectory(Path.GetDirectoryName(cleanupRaceLegacy)!);
    Directory.CreateDirectory(Path.GetDirectoryName(cleanupRaceReadme)!);
    File.WriteAllBytes(cleanupRaceLegacy, [4, 5, 6]);
    File.WriteAllText(cleanupRaceReadme, "keep me");
    var cleanupRaceMeta = new JsonObject
    {
        ["FileVersion"] = 4,
        ["Identifier"] = Guid.NewGuid(),
        ["LastWrite"] = DateTime.UtcNow,
        ["Name"] = "Cleanup Race",
        ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject { [cleanupModelPath] = "legacy/item.mdl" } },
        ["Groups"] = new JsonArray(),
    };
    File.WriteAllText(cleanupRaceMetaPath, cleanupRaceMeta.ToJsonString());
    cleanupRaceMeta["Name"] = "Cleanup Race (Studio save)";
    var cleanupRaceStudioMeta = cleanupRaceMeta.ToJsonString();
    Task<(IReadOnlyList<string> Warnings, ModPathRemap? PathRemap)> cleanupRaceTask;
    var cleanupRaceSawWrite = false;
    lock (InstantEdit.Studio.Services.Project.ModFiles.Gate)
    {
        cleanupRaceTask = Task.Run(() => ModCleanup.NormalizeAndDeduplicateModForRegression(cleanupRaceRoot, "cleanup-race"));
        // The clean-up writes its files, then waits on the gate this thread holds.
        var cleanupRaceDeadline = DateTime.UtcNow.AddSeconds(30);
        while (!cleanupRaceTask.IsCompleted && DateTime.UtcNow < cleanupRaceDeadline &&
               !(cleanupRaceSawWrite = File.Exists(cleanupRaceCanonical)))
            Thread.Sleep(10);
        Thread.Sleep(50);
        File.WriteAllText(cleanupRaceMetaPath, cleanupRaceStudioMeta);
        Directory.CreateDirectory(Path.GetDirectoryName(cleanupRaceStudioFile)!);
        File.WriteAllBytes(cleanupRaceStudioFile, [7, 8, 9]);
    }
    var cleanupRace = cleanupRaceTask.Result;
    Require(cleanupRaceSawWrite && cleanupRace.PathRemap is null &&
            cleanupRace.Warnings is [var cleanupRaceWarning] &&
            cleanupRaceWarning.Contains("meta.json changed", StringComparison.Ordinal) &&
            File.ReadAllText(cleanupRaceMetaPath) == cleanupRaceStudioMeta,
        "cleanup: a meta.json change made meanwhile is refused and the Studio save stays");
    Require(File.Exists(cleanupRaceStudioFile) && File.ReadAllBytes(cleanupRaceStudioFile).SequenceEqual(new byte[] { 7, 8, 9 }) &&
            File.ReadAllText(cleanupRaceReadme) == "keep me" &&
            File.ReadAllBytes(cleanupRaceLegacy).SequenceEqual(new byte[] { 4, 5, 6 }) &&
            !File.Exists(cleanupRaceCanonical) &&
            !Directory.Exists(Path.Combine(cleanupRaceRoot, "Files", "chara")) &&
            Directory.Exists(Path.Combine(cleanupRaceRoot, "Files")) &&
            Directory.GetDirectories(testRoot, ".instant-edit-cleanup-*").Length == 0,
        "cleanup rollback undoes only the files it wrote and leaves the mod's other files and folders alone");

    // The rollback copy holds only what the clean-up writes over: a file of the mod nobody can read doesn't stop it.
    var cleanupLockedRoot = Path.Combine(testRoot, "CleanupLocked");
    var cleanupLockedFile = Path.Combine(cleanupLockedRoot, "notes", "locked.bin");
    Directory.CreateDirectory(Path.Combine(cleanupLockedRoot, "legacy"));
    Directory.CreateDirectory(Path.GetDirectoryName(cleanupLockedFile)!);
    File.WriteAllBytes(Path.Combine(cleanupLockedRoot, "legacy", "item.mdl"), [1, 2, 3]);
    File.WriteAllBytes(cleanupLockedFile, [9]);
    File.WriteAllText(Path.Combine(cleanupLockedRoot, "meta.json"), new JsonObject
    {
        ["FileVersion"] = 4,
        ["Identifier"] = Guid.NewGuid(),
        ["LastWrite"] = DateTime.UtcNow,
        ["Name"] = "Cleanup Locked",
        ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject { [cleanupModelPath] = "legacy/item.mdl" } },
        ["Groups"] = new JsonArray(),
    }.ToJsonString());
    (IReadOnlyList<string> Warnings, ModPathRemap? PathRemap) cleanupLocked;
    using (new FileStream(cleanupLockedFile, FileMode.Open, FileAccess.Read, FileShare.None))
        cleanupLocked = ModCleanup.NormalizeAndDeduplicateModForRegression(cleanupLockedRoot, "cleanup-locked");
    Require(cleanupLocked.PathRemap is not null && cleanupLocked.Warnings.Count == 0 &&
            File.Exists(Path.Combine(cleanupLockedRoot, "Files", cleanupModelPath.Replace('/', Path.DirectorySeparatorChar))) &&
            File.Exists(cleanupLockedFile) &&
            Directory.GetDirectories(testRoot, ".instant-edit-cleanup-*").Length == 0,
        "cleanup: the rollback copy never takes the whole mod, so a file it doesn't write can be locked");

    // A read-only file the clean-up can't write over: it gives up, and its rollback copy goes too.
    var cleanupReadOnlyRoot = Path.Combine(testRoot, "CleanupReadOnly");
    var cleanupReadOnlyFile = Path.Combine(cleanupReadOnlyRoot, "Files", cleanupModelPath.Replace('/', Path.DirectorySeparatorChar));
    var cleanupReadOnlyLegacy = Path.Combine(cleanupReadOnlyRoot, "legacy", "item.mtrl");
    var cleanupReadOnlyMaterialPath = "chara/equipment/e0001/material/v0001/mt_c0101e0001_top_a.mtrl";
    Directory.CreateDirectory(Path.GetDirectoryName(cleanupReadOnlyFile)!);
    Directory.CreateDirectory(Path.GetDirectoryName(cleanupReadOnlyLegacy)!);
    File.WriteAllBytes(cleanupReadOnlyFile, [1, 2, 3]);
    File.WriteAllBytes(cleanupReadOnlyLegacy, [4, 5, 6]);
    File.WriteAllText(Path.Combine(cleanupReadOnlyRoot, "meta.json"), new JsonObject
    {
        ["FileVersion"] = 4,
        ["Identifier"] = Guid.NewGuid(),
        ["LastWrite"] = DateTime.UtcNow,
        ["Name"] = "Cleanup Read Only",
        ["DefaultData"] = new JsonObject
        {
            ["Files"] = new JsonObject
            {
                [cleanupModelPath] = "Files/" + cleanupModelPath,
                [cleanupReadOnlyMaterialPath] = "legacy/item.mtrl",
            },
        },
        ["Groups"] = new JsonArray(),
    }.ToJsonString());
    File.SetAttributes(cleanupReadOnlyFile, FileAttributes.ReadOnly);
    (IReadOnlyList<string> Warnings, ModPathRemap? PathRemap) cleanupReadOnly;
    bool cleanupReadOnlyKept;
    try
    {
        cleanupReadOnly = ModCleanup.NormalizeAndDeduplicateModForRegression(cleanupReadOnlyRoot, "cleanup-read-only");
        cleanupReadOnlyKept = (File.GetAttributes(cleanupReadOnlyFile) & FileAttributes.ReadOnly) != 0;
    }
    finally
    {
        File.SetAttributes(cleanupReadOnlyFile, FileAttributes.Normal);   // or the test folder can't be deleted
    }
    Require(cleanupReadOnly.PathRemap is null && cleanupReadOnly.Warnings.Count == 1 && cleanupReadOnlyKept &&
            File.ReadAllBytes(cleanupReadOnlyFile).SequenceEqual(new byte[] { 1, 2, 3 }) &&
            File.ReadAllBytes(cleanupReadOnlyLegacy).SequenceEqual(new byte[] { 4, 5, 6 }) &&
            !Directory.Exists(Path.Combine(cleanupReadOnlyRoot, "Files", "chara", "equipment", "e0001", "material")) &&
            Directory.GetDirectories(testRoot, ".instant-edit-cleanup-*").Length == 0,
        "cleanup: a read-only file in the way undoes the run and leaves no rollback copy behind");

    var sourceDescription = MashupPlanning.FormatMashupDescription(
    [
        new MashupContributor(hairContext with { SourceModName = "Hair Mod" }, []),
        new MashupContributor(shieldContext with { SourceModName = "[178] Shield (Swapped)" }, []),
    ]);
    Require(sourceDescription.Contains("Hair Mod", StringComparison.Ordinal) && sourceDescription.Contains("[178] Shield (Swapped)", StringComparison.Ordinal),
        "mashup descriptions name every source mod");
    var unsafeNameCleanupRoot = Path.Combine(testRoot, "UnsafeNameCleanup");
    Directory.CreateDirectory(Path.Combine(unsafeNameCleanupRoot, "Files", "xiv-instant-edit"));
    File.WriteAllBytes(Path.Combine(unsafeNameCleanupRoot, "Files", "xiv-instant-edit", "model.mdl"), [1, 2, 3]);
    File.WriteAllText(Path.Combine(unsafeNameCleanupRoot, "meta.json"),
        ModMetadata.CreateV4ModMetadata("Unsafe", "Author", "Parent", "1.0", new JsonObject()).ToJsonString());
    Require(MashupPlanning.WriteMashupGroup(unsafeNameCleanupRoot, "Skirt / Alt",
                new Dictionary<string, string> { ["chara/equipment/e0001/model/a.mdl"] = "Files/xiv-instant-edit/model.mdl" }) is null,
        "mashup group creation accepts names containing slash");
    var unsafeCleanup = ModCleanup.NormalizeAndDeduplicateModForRegression(unsafeNameCleanupRoot, "Unsafe", "Skirt / Alt");
    Require(unsafeCleanup.Warnings.Count == 0 && unsafeCleanup.PathRemap is not null &&
            File.Exists(Path.Combine(unsafeNameCleanupRoot, "Files", "Skirt _ Alt", "Skirt _ Alt", "chara", "equipment", "e0001", "model", "a.mdl")),
        "cleanup sanitizes path-unsafe mashup group names instead of failing with a warning");
    var externalDescription = MashupPlanning.FormatMashupDescription(
        [new MashupContributor(hairContext with { SourceModName = "Hair Mod" }, [])],
        ["External Skin", "External Hair"]);
    Require(externalDescription.Contains("External Skin", StringComparison.Ordinal) && externalDescription.Contains("External Hair", StringComparison.Ordinal),
        "mashup descriptions name the external mods the mashup needs");
    // ---- Mashup group descriptions ----
    var describedGroupRoot = Path.Combine(testRoot, "DescribedGroup");
    Directory.CreateDirectory(describedGroupRoot);
    File.WriteAllText(Path.Combine(describedGroupRoot, "meta.json"),
        ModMetadata.CreateV4ModMetadata("Described", "Author", "Parent", "1.0", new JsonObject()).ToJsonString());
    Require(MashupPlanning.WriteMashupGroup(describedGroupRoot, "Mashup", mashupMappings, sourceDescription) is null &&
            JsonNode.Parse(File.ReadAllText(Path.Combine(describedGroupRoot, "meta.json")))!["Groups"]![0]!["Description"]!.GetValue<string>() ==
                sourceDescription &&
            JsonNode.Parse(File.ReadAllText(Path.Combine(describedGroupRoot, "meta.json")))!["Name"]!.GetValue<string>() ==
                "Described" &&
            Directory.GetFiles(describedGroupRoot, "group_*.json").Length == 0,
        "in-place mashups put the source description on their new group without rewriting parent metadata");

    Require(ModPaths.IsSafeNewModName("My Mashup") &&
            !ModPaths.IsSafeNewModName("My Mashup.") &&
            !ModPaths.IsSafeNewModName("CON") &&
            !ModPaths.IsSafeNewModName("../My Mashup"),
        "new mashup mod names reject unsafe Windows destinations");

    Require(manifestRegistry.TryBeginExport(
            "manifest-plugin", manifestContext.ContextId, "fingerprint-export", manifestContext.Capability,
            exportFile, 3, hash, out var fingerprintOwner, out _, "fingerprint-a") &&
            fingerprintOwner is { IsOwner: true },
        "mashup request fingerprints reserve an export");
    Require(manifestRegistry.TryBeginExport(
            "manifest-plugin", manifestContext.ContextId, "fingerprint-export", manifestContext.Capability,
            exportFile, 3, hash, out var fingerprintDuplicate, out _, "fingerprint-a") &&
            fingerprintDuplicate is { IsOwner: false },
        "an exact mashup retry reuses its receipt");
    Require(!manifestRegistry.TryBeginExport(
            "manifest-plugin", manifestContext.ContextId, "fingerprint-export", manifestContext.Capability,
            exportFile, 3, hash, out _, out var fingerprintCollision, "fingerprint-b") &&
            fingerprintCollision == ResultCode.DuplicateExportId,
        "changed mashup metadata cannot reuse an export id");
    manifestRegistry.CompleteExport(manifestContext.ContextId, "fingerprint-export",
        new ExportReceipt(true, ResultCode.ExportApplied, "complete"));
}
