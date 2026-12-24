using Dalamud.Configuration;
using InstantEdit.Models;
using InstantEdit.Services.CharacterSend;

namespace InstantEdit;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 10;

    /// <summary>Whether the first-time setup wizard has been completed.</summary>
    public bool FirstTimeSetupCompleted { get; set; }

    /// <summary>Version of the in-game changelog the user last opened.</summary>
    public string LastSeenChangelogVersion { get; set; } = "";

    /// <summary> Tours finished to their last step, by tour key. </summary>
    public List<string> CompletedTours { get; set; } = [];

    /// <summary> Tours whose hint a window has shown, by tour key; each window hints once. </summary>
    public List<string> HintedTours { get; set; } = [];

    /// <summary> The main window's tours card was answered, so it never shows again. </summary>
    public bool ToursOffered { get; set; }

    /// <summary> A window that has a tour points at it the first time it opens. </summary>
    public bool TourHints { get; set; } = true;

    /// <summary> Port the Blender add-on listens on for import commands. </summary>
    public int BlenderPort { get; set; } = 42424;

    /// <summary> Port this plugin listens on for export results coming from Blender. </summary>
    public int ListenPort { get; set; } = 42428;

    /// <summary> blender.exe paths the user added to setup's Blender list because they weren't found on their own. </summary>
    public List<string> BlenderExecutables { get; set; } = [];

    public string TextureEditorPath { get; set; } = "";

    /// <summary> Show the Substance Painter action in On Screen, Paint my skin in Quick Actions, its status dot and its Sessions cards. </summary>
    public bool PainterIntegrationEnabled { get; set; }

    /// <summary> Port the XIV Instant Edit plugin inside Substance Painter listens on. </summary>
    public int PainterPort { get; set; } = 42426;

    /// <summary> Substance Painter executable, started when a project is sent while Painter is closed; empty searches the usual folders. </summary>
    public string PainterExecutablePath { get; set; } = "";

    /// <summary>Base directory for the shared XIV Instant Edit cache.</summary>
    public string TextureCacheDirectory { get; set; } = "";

    /// <summary>The cache is outside temp and holds the backups and edit records; until then they stay where they always were.</summary>
    public bool CacheFolderConfirmed { get; set; }

    /// <summary>The cache base folder to move to at the next start; empty when no move waits.</summary>
    public string PendingCacheDirectory { get; set; } = "";

    /// <summary>The cache base folders finished moves left, while files they kept may still wait there.</summary>
    public List<string> PreviousCacheDirectories { get; set; } = [];

    /// <summary>The cache folder window has opened once.</summary>
    public bool CacheFolderAsked { get; set; }

    /// <summary>Automatically remove stale model cache jobs and inactive texture sessions.</summary>
    public bool AutomaticCacheCleanup { get; set; } = true;

    /// <summary>
    /// The skeleton library and the expression set list may be built from every installed mod. Off by default:
    /// a list saved before still loads, but nothing reads the mods to build or rebuild one.
    /// </summary>
    public bool ReadInstalledMods { get; set; }

    public const int MinCacheCleanupDays = 7;
    public const int MaxCacheCleanupDays = 90;

    /// <summary>
    /// Days backups (model, texture-optimize, mod clean-up), Game Files exports in the cache folder,
    /// export contexts and animation edit records are kept (<see cref="MinCacheCleanupDays"/> to <see cref="MaxCacheCleanupDays"/>).
    /// </summary>
    public int CacheCleanupDays { get; set; } = MinCacheCleanupDays;

    /// <summary> <see cref="CacheCleanupDays"/>, clamped to its range. </summary>
    public int CacheRetentionDays => Math.Clamp(CacheCleanupDays, MinCacheCleanupDays, MaxCacheCleanupDays);

    public TimeSpan CacheRetention => TimeSpan.FromDays(CacheRetentionDays);
    public bool ShouldSerializeCacheRetention() => false;
    public bool ShouldSerializeCacheRetentionDays() => false;

    /// <summary>
    /// Legacy cache root written by the first texture-edit implementation. It is
    /// read once during migration and is not written back to plugin settings.
    /// </summary>
    public string TextureCacheRoot { get; set; } = "";

    public bool ShouldSerializeTextureCacheRoot() => false;

    /// <summary>Legacy managed-mod setting retained for configuration compatibility.</summary>

    /// <summary>Bind imported meshes to an existing Blender armature instead of creating one.</summary>
    public bool UseExistingSkeleton { get; set; }

    /// <summary>Name of the scene armature used when <see cref="UseExistingSkeleton"/> is enabled.</summary>
    public string SkeletonObjectName { get; set; } = "Skeleton";

    /// <summary>Blender armature that animations from the Animations tab are keyed onto.</summary>
    public string AnimationArmatureName { get; set; } = "Skeleton";

    /// <summary>
    /// Key bone scale in animations sent to Blender, combined the way the game combines it. Off
    /// leaves bone scaling applied in Blender in place. Recordings leave Customize+ out either way.
    /// </summary>
    public bool AnimationKeyScale { get; set; }

    /// <summary>Length of a live pose recording, in seconds.</summary>
    public float RecordingSeconds { get; set; } = 5f;

    /// <summary>Countdown before a live pose recording starts, in seconds.</summary>
    public float RecordingDelaySeconds { get; set; } = 3f;

    /// <summary>
    /// Send models made for another race (most female gear is c0201) to Blender and Substance Painter
    /// reshaped for the character's race, as the game's racial deformer shows them. A scaled import
    /// exports only as the character's race's model. Send my character to Blender scales without it.
    /// </summary>
    public bool ApplyRacialScaling { get; set; }

    /// <summary>Create display-only Blender materials from the resolved FFXIV resources.</summary>
    public bool ApplyTexturesAndMaterials { get; set; }

    /// <summary>Skip body skin, body-piercing, and pube preview resources.</summary>
    public bool ExcludeBodyAndGeneralMaterials { get; set; }

    /// <summary>Show game-data resources alongside Penumbra-modified resources on screen.</summary>
    public bool IncludeVanillaResources { get; set; }

    /// <summary>Keep the main window visible when the user hides the game UI with Scroll Lock.</summary>
    public bool KeepVisibleWhenUiHidden { get; set; }

    /// <summary>Mirror warnings, errors and model handoff results as Dalamud notifications.</summary>
    public bool ShowNotifications { get; set; } = true;

    /// <summary>Refresh the On Screen list a second after Penumbra reports a mod-setting change or a redraw.</summary>
    public bool AutoRefreshOnScreen { get; set; } = true;

    /// <summary>Render a small shaded thumbnail of Dawntrail models in the hover card.</summary>
    public bool RenderModelThumbnails { get; set; } = true;

    /// <summary>Show a small Instant Edit icon at the top left in GPose that opens the Timeline, hidden while it is open.</summary>
    public bool ShowGPoseTimelineIcon { get; set; } = true;

    /// <summary>The folder Game Files exports last went to.</summary>
    public string GameExportDirectory { get; set; } = "";

    /// <summary>Game Files exports write each model's materials, and gear's IMC files.</summary>
    public bool GameExportMaterials { get; set; } = true;

    /// <summary>Game Files exports write the textures the materials use.</summary>
    public bool GameExportTextures { get; set; }

    /// <summary>Game Files exports write the materials of every gear and weapon variant, not just the default one.</summary>
    public bool GameExportAllVariants { get; set; }

    /// <summary>Game Files exports write each model's skeleton files and the EST tables that pick them.</summary>
    public bool GameExportSkeletonFiles { get; set; } = true;

    /// <summary>Game Files exports write each skeleton file set decoded, as Instant Edit's skeleton JSON.</summary>
    public bool GameExportSkeletonJson { get; set; } = true;

    /// <summary>The pose Quick Actions' Send my character to Blender leaves the character's armature in.</summary>
    public CharacterPose CharacterSendPose { get; set; } = CharacterPose.Rest;

    /// <summary>Send my character to Blender sends the character's weapons too.</summary>
    public bool CharacterSendWeapons { get; set; }

    /// <summary>
    /// Quick Actions' heels offset: write the Simple Heels offset into every feet model the local player
    /// puts on (or the legs or body model when gear hides the feet), without pressing Fix offset.
    /// </summary>
    public bool AutoFixHeels { get; set; }

    /// <summary>The model files whose heels fix was undone: the automatic fix leaves them alone until Fix offset is pressed on them.</summary>
    public List<string> HeelsUndoneModels { get; set; } = [];

    /// <summary>
    /// Quick Actions' face asymmetry: write the asymmetric face straight into the mods (no preview) for every
    /// new face the local player draws, without pressing Make asymmetric.
    /// </summary>
    public bool AutoFaceAsymmetry { get; set; }

    /// <summary> Make face asymmetric splits the skin. </summary>
    public bool FaceAsymmetrySkin { get; set; } = true;

    /// <summary> Make face asymmetric splits the brows and lashes. </summary>
    public bool FaceAsymmetryBrows { get; set; }

    /// <summary>
    /// Quick Actions' Optimize textures: compress the uncompressed mod textures your character loads and
    /// shrink the ones that hold a single color, when a check finds that what their shaders read stays
    /// the same. Originals are backed up in the cache folder. The name predates the card's other tasks.
    /// </summary>
    public bool AutoCompressTextures { get; set; }

    /// <summary>
    /// Optimize textures also refits hair and gear whose UVs use only part of their textures: the mod's models
    /// are moved onto the part used and the textures cut down to it. Off by default: it changes models.
    /// </summary>
    public bool RefitHairUvs { get; set; }

    /// <summary> Quick Actions cards the user removed from the tab. Cards not listed show, so new ones appear on their own. </summary>
    public List<string> HiddenQuickActions { get; set; } = [];

    /// <summary>
    /// Quick Actions cards in the order the user moved them into. Cards not listed follow in their built-in order.
    /// Automatic cards always come before one-time ones, whatever this says.
    /// </summary>
    public List<string> QuickActionOrder { get; set; } = [];

    /// <summary>
    /// The physics builder's single mod from before it saved under names of your choice. Read once and
    /// moved into <see cref="PhysicsMods"/>; not written back.
    /// </summary>
    public string PhysicsModDirectory { get; set; } = "";

    /// <summary> The Penumbra identifier of <see cref="PhysicsModDirectory"/>. </summary>
    public Guid PhysicsModIdentifier { get; set; }

    public bool ShouldSerializePhysicsModDirectory() => false;
    public bool ShouldSerializePhysicsModIdentifier() => false;

    /// <summary>
    /// The mods the physics builder saved, one per name you gave it. Their identifiers keep a mod later put
    /// in one of their folders from being written over. Replaced as a whole, never changed in place.
    /// </summary>
    public List<Services.Physics.PhysicsSavedMod> PhysicsMods { get; set; } = [];

    /// <summary> The Head tracking card's mod (one for every race saved) and its identifier, so saves follow it when renamed. </summary>
    public string HeadTrackingModDirectory { get; set; } = "";
    public Guid HeadTrackingModIdentifier { get; set; }

    /// <summary> The head tracking each race was saved with. Replaced as a whole, never changed in place. </summary>
    public List<Services.Skeletons.HeadTrackingSaved> HeadTrackingRaces { get; set; } = [];

    /// <summary> Mods whose sounds and effects the Timeline's pickers list. Replaced as a whole, never changed in place. </summary>
    public List<Services.Animations.Timeline.TimelineLibrarySetting> SoundEffectLibraries { get; set; } = [];

    /// <summary> The expression library timeline saves copy faces from several sets into. Replaced as a whole, never changed in place. </summary>
    public Services.Animations.Timeline.ExpressionLibrarySetting ExpressionLibrary { get; set; } = new();

    /// <summary> Copied expressions and lip sync go into the saved mod; false: into <see cref="ExpressionLibrary"/>. </summary>
    public bool ExpressionsIntoMod { get; set; } = true;

    /// <summary> A timeline save adds its clip's option without sounds beside it when the mod's Sounds and effects switch can take it; false adds none. </summary>
    public bool SilentTwinOn { get; set; } = true;

    /// <summary> The physics builder previews every change on your character once you let go of a control. </summary>
    public bool PhysicsAutoPreview { get; set; }

    /// <summary> The physics builder opens in Simple mode, the sliders for how a body part looks, or in Advanced: the one used last. </summary>
    public bool PhysicsSimple { get; set; } = true;

    /// <summary> The physics builder draws the area being edited on your character. </summary>
    public bool PhysicsShowOverlay { get; set; } = true;

    /// <summary> Which parts of the area the physics builder draws on your character (<see cref="Services.Physics.PhysicsOverlayShown"/> flags). </summary>
    public int PhysicsOverlayShown { get; set; } = (int)Services.Physics.PhysicsOverlayShown.Default;

    /// <summary> Whether the physics builder draws ties, connectors and pins on your character (its own setting, so configs saved before keep them on). </summary>
    public bool PhysicsShowLinks { get; set; } = true;

    /// <summary> The Bones window's View > Bone Overlay (<c>BoneOverlayMode</c> value): 0 Off, 1 Selected, 2 All. </summary>
    public int BonesOverlayMode { get; set; } = 2;

    /// <summary> The Bones window's View > Every bone. </summary>
    public bool BonesEveryBone { get; set; }

    /// <summary> The Bones window's View > Mirror view; off shows the left side on the right, as seen from the front. </summary>
    public bool BonesMirrorView { get; set; } = true;

    /// <summary> The Bones window's View > Onion skins. </summary>
    public bool BonesOnionSkins { get; set; }

    /// <summary> The Bones window's View > Paths. </summary>
    public bool BonesPaths { get; set; }

    /// <summary> The frames View > Paths shows before and after the playhead. </summary>
    public int BonesPathRange { get; set; } = 15;

    /// <summary> The folders the Timeline's pose browser lists. </summary>
    public List<string> PoseBrowserFolders { get; set; } = [];

    /// <summary> The folder the pose browser showed last; empty for the list of folders. </summary>
    public string PoseBrowserFolder { get; set; } = "";

    /// <summary> The folder a Timeline save state was last saved to or loaded from; empty for none yet. </summary>
    public string SaveStateFolder { get; set; } = "";

    public const int MinPoseBrowserTile = 64;
    public const int MaxPoseBrowserTile = 360;

    /// <summary> The size of the pose browser's pictures, in pixels before the UI scale. </summary>
    public int PoseBrowserTile { get; set; } = 140;

    /// <summary> The pose browser lists the newest folders and poses first instead of by name. </summary>
    public bool PoseBrowserNewestFirst { get; set; }

    /// <summary> The Mod Browser: the modpack being built, recent mods, layout and defaults for new content. </summary>
    public Studio.StudioSettings Studio { get; set; } = new();

    /// <summary>Legacy v9 context payload retained only for one-time migration or storage fallback.</summary>
    public List<PersistedExportContext> ExportContexts { get; set; } = [];

    // Newtonsoft.Json (used by Dalamud for plugin settings) honors this
    // convention.  Keep the property readable for the one-time v9 migration,
    // but do not put the migrated context payload back into InstantEdit.json.
    public bool ShouldSerializeExportContexts()
        => Version < 10 || ExportContexts.Count > 0;

}

/// <summary> A key the user bound, with the modifiers held with it. </summary>
[Serializable]
public sealed record KeyBinding(Dalamud.Game.ClientState.Keys.VirtualKey Key, bool Ctrl, bool Shift, bool Alt)
{
    /// <summary> "Ctrl+Shift+Page Up". </summary>
    public override string ToString() =>
        (Ctrl ? "Ctrl+" : "") + (Shift ? "Shift+" : "") + (Alt ? "Alt+" : "") + Dalamud.Game.ClientState.Keys.VirtualKeyExtensions.GetFancyName(Key);
}
