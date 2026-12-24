using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Physics;
using InstantEdit.Ui.Timeline;

namespace InstantEdit.Ui.Tours;

/// <summary>
/// What the tours read and do in the plugin, as delegates: the plugin builds them over its windows and services,
/// tests pass fakes. Read only while a tour runs, on the framework thread.
/// </summary>
internal sealed record TourSeams
{
    public required Func<bool> PenumbraAvailable { get; init; }
    public required Func<bool> BlenderOnline { get; init; }
    public required Func<bool> IsGPosing { get; init; }

    /// <summary> Opens the main window. </summary>
    public required Action OpenMainWindow { get; init; }

    /// <summary> Switches the main window to a tab on its next frame. </summary>
    public required Action<MainTab> ShowTab { get; init; }

    /// <summary> On Screen lists textures (its Textures chip is picked). </summary>
    public required Func<bool> TexturesPicked { get; init; }

    /// <summary> The menu of a texture row of a character is open. </summary>
    public required Func<bool> TextureMenuOpen { get; init; }

    /// <summary> On Screen's Include vanilla is ticked. </summary>
    public required Func<bool> IncludeVanilla { get; init; }

    /// <summary> A <see cref="TourTargetIds"/> id was drawn this frame or just before. </summary>
    public required Func<string, bool> Marked { get; init; }

    /// <summary> Quick Actions shows a card of the automatic group (true) or the one-time group (false). </summary>
    public required Func<bool, bool> QuickGroupShown { get; init; }

    /// <summary> The physics editor window is open. </summary>
    public required Func<bool> PhysicsEditorOpen { get; init; }

    /// <summary> History lists a save that can be undone. </summary>
    public required Func<bool> HistoryHasRows { get; init; }

    /// <summary> A texture session is open (History lists it above the saves). </summary>
    public required Func<bool> TextureSessionsAny { get; init; }

    /// <summary> The local time, for the new mods' names. </summary>
    public required Func<DateTime> Now { get; init; }

    /// <summary> On Screen lists only this kind of file (picks its chip alone). </summary>
    public required Action<ResourceKinds> ShowOnly { get; init; }

    /// <summary> The menu of the texture row the tours picked (<see cref="TourTargetIds.OnScreenRowMorePick"/>) is open. </summary>
    public required Func<bool> PickedTextureMenuOpen { get; init; }

    /// <summary> Entries in the save history so far, and those undone so far. </summary>
    public required Func<int> HistorySaves { get; init; }
    public required Func<int> HistoryUndos { get; init; }

    // ---- The Texture Editor ----

    /// <summary> Edit here on a game texture asks for the new mod's name ("New texture mod"). </summary>
    public required Func<bool> TextureModNamePending { get; init; }

    /// <summary> Puts the tour's name in that field, when it's empty or still the name offered. </summary>
    public required Action<string> PrefillTextureModName { get; init; }

    public required Func<bool> TextureEditorOpen { get; init; }

    /// <summary> Opens the Texture Editor again when it was closed. </summary>
    public required Action ReopenTextureEditor { get; init; }

    /// <summary> Textures the editor began to open so far. </summary>
    public required Func<int> TextureEditorOpens { get; init; }

    public required Func<bool> TextureHasDocument { get; init; }
    public required Func<bool> TextureDirty { get; init; }
    public required Func<int> TextureStackCount { get; init; }

    /// <summary> Strokes and fills made so far. </summary>
    public required Func<int> TexturePaintSteps { get; init; }

    public required Func<bool> TextureSaving { get; init; }

    /// <summary> Saves that finished so far. </summary>
    public required Func<int> TextureSaves { get; init; }

    /// <summary> The session of the texture the editor shows. </summary>
    public required Func<Guid?> TextureSession { get; init; }

    /// <summary> That session has no mod yet: its first save writes a new mod. </summary>
    public required Func<bool> TextureSessionNeedsMod { get; init; }

    // ---- Blender ----

    /// <summary> Models sent to Blender so far, the last one's game path, and whether it was Game data. </summary>
    public required Func<int> ModelsSent { get; init; }
    public required Func<string?> LastSentGamePath { get; init; }
    public required Func<bool> LastSentWasGame { get; init; }

    /// <summary> Exports from Blender that made a new mod so far, and those written into the model's own mod. </summary>
    public required Func<int> NewModExports { get; init; }
    public required Func<int> ModExports { get; init; }

    /// <summary> On Screen marks the Source of this game path's row of your character (null for none). </summary>
    public required Action<string?> PointAtSource { get; init; }

    // ---- The material window the last material opened in ----

    /// <summary> Materials opened in a window so far. </summary>
    public required Func<int> MaterialOpens { get; init; }

    public required Func<bool> MaterialOpen { get; init; }

    /// <summary> Opens that window again when it was closed. </summary>
    public required Action ReopenMaterial { get; init; }

    /// <summary> The window shows its material, read. </summary>
    public required Func<bool> MaterialLoaded { get; init; }

    /// <summary> Edits, undos and redos so far. </summary>
    public required Func<int> MaterialEdits { get; init; }

    public required Func<bool> MaterialDirty { get; init; }

    /// <summary> The control the edit step points at: <see cref="TourTargetIds.MatRowBaseColour"/>, <see cref="TourTargetIds.MatFirstValue"/>, or null for nothing to edit. </summary>
    public required Func<string?> MaterialEditTarget { get; init; }

    /// <summary> The material comes from the game's files: Save writes a new mod. </summary>
    public required Func<bool> MaterialSourceIsGame { get; init; }

    /// <summary> The Presets button can open (a character shader). </summary>
    public required Func<bool> MaterialPresets { get; init; }

    /// <summary> Save asks for the new mod's name. </summary>
    public required Func<bool> MaterialNaming { get; init; }

    public required Func<bool> MaterialSaving { get; init; }

    /// <summary> Puts the tour's name in that field, when it's empty or still the name offered. </summary>
    public required Action<string> PrefillMaterialModName { get; init; }

    // ---- The Timeline window, on the workspace it shows ----

    public required Func<bool> TimelineOpen { get; init; }

    /// <summary> Opens the Timeline window as it is, or brings it to front. Never loads or closes a clip. </summary>
    public required Action ShowTimeline { get; init; }

    /// <summary> Unfolds the dock on its Animations tab, where the loader is. </summary>
    public required Action ShowTimelineLoader { get; init; }

    /// <summary> Scrolls the lanes back to the top. </summary>
    public required Action ResetTimelineScroll { get; init; }

    /// <summary> An editable clip is open. </summary>
    public required Func<bool> TimelineClipOpen { get; init; }

    /// <summary> On Screen reads your character and has nothing to list yet. </summary>
    public required Func<bool> OnScreenReading { get; init; }

    /// <summary> Which clip is open, the same through its edits; null with none open. </summary>
    public required Func<string?> TimelineClip { get; init; }

    /// <summary> The clips the user picked: a click in the Animations tab or on what plays now, never the clip the window opens on by itself. </summary>
    public required Func<int> TimelineClipPicks { get; init; }

    /// <summary> The Timeline asks whether to discard the open clip's edits for the one picked. </summary>
    public required Func<bool> TimelineAsksDiscard { get; init; }

    /// <summary> Edits an earlier run kept are read or asked about: they open their own clips. </summary>
    public required Func<bool> TimelineKeptHolds { get; init; }

    /// <summary> The clip's parts: each cut adds one. </summary>
    public required Func<int> TimelineCutParts { get; init; }

    /// <summary> The clip band's right-click menu is open. </summary>
    public required Func<bool> TimelineClipMenuOpen { get; init; }

    /// <summary> Sound events on the timeline. </summary>
    public required Func<int> TimelineSounds { get; init; }

    /// <summary> The picker for a sound is open. </summary>
    public required Func<bool> TimelineSoundPickerOpen { get; init; }

    /// <summary> What the preview shown was built from; null while none shows. </summary>
    public required Func<string?> TimelinePreviewPrint { get; init; }

    /// <summary> A preview is being built, or waits to be. </summary>
    public required Func<bool> TimelinePreviewBuilding { get; init; }

    /// <summary> Live is on for any actor. </summary>
    public required Func<bool> TimelineLive { get; init; }

    /// <summary> Why Live can't come on now (the greyed switch's reason); null while it is on or can come on. </summary>
    public required Func<string?> TimelineLiveBlocked { get; init; }

    /// <summary> The shown clip plays on its character and is paused. </summary>
    public required Func<bool> TimelinePaused { get; init; }

    /// <summary> A clip plays now, for any actor. </summary>
    public required Func<bool> TimelinePlaying { get; init; }

    /// <summary> The frame of the playhead the lanes show. </summary>
    public required Func<int> TimelinePlayhead { get; init; }

    /// <summary> The shown clip's length in frames, as its cuts play it. </summary>
    public required Func<int> TimelineLength { get; init; }

    /// <summary> The add-layer menu is open. </summary>
    public required Func<bool> TimelineAddLayerMenuOpen { get; init; }

    /// <summary> Offset layers on the timeline the lanes show. </summary>
    public required Func<int> TimelineOffsetLayers { get; init; }

    /// <summary> Layers of a kind on the timeline the lanes show. </summary>
    public required Func<MotionLayerKind, int> TimelineLayersOf { get; init; }

    /// <summary> Fix layers that smooth jitter on the timeline the lanes show. </summary>
    public required Func<int> TimelineJitterFixes { get; init; }

    /// <summary>
    /// What is under the mouse of the add-layer menu (a <see cref="TourTargetIds.LayerMenu"/> or <see cref="TourTargetIds.FixMenu"/> id);
    /// null for none.
    /// </summary>
    public required Func<string?> TimelineMenuHovered { get; init; }

    /// <summary> The selected layer's kind and strength; null with none selected. </summary>
    public required Func<MotionLayerKind?> TimelineLayerKind { get; init; }
    public required Func<float?> TimelineLayerAmount { get; init; }

    /// <summary> The bone the selected look-at layer follows; null for none, or for a spot. </summary>
    public required Func<string?> TimelineLookFollow { get; init; }

    /// <summary> The document the lanes show, compared by reference: every edit makes another. </summary>
    public required Func<object?> TimelineDocument { get; init; }

    /// <summary> The save popup is open. </summary>
    public required Func<bool> TimelineSavePopupOpen { get; init; }

    /// <summary> The clip's last save, set once it worked; null for none. </summary>
    public required Func<Guid?> TimelineLastSave { get; init; }

    /// <summary> A save or an undo runs. </summary>
    public required Func<bool> TimelineSaving { get; init; }

    /// <summary> Save to is New mod. </summary>
    public required Func<bool> TimelineSavesToNewMod { get; init; }

    /// <summary> The new mod's name as typed, and the one a save of the clip starts with. </summary>
    public required Func<string> TimelineModName { get; init; }
    public required Func<string> TimelineOfferedModName { get; init; }

    /// <summary>
    /// Save to New mod with this name; the sounds, effects and expressions the save copies go into that mod, never into a library.
    /// </summary>
    public required Action<string> KeepTimelineSaveInNewMod { get; init; }

    /// <summary> The clip's motion repeats: its end meets its start. </summary>
    public required Func<bool> TimelineLoops { get; init; }

    /// <summary> What is selected in the clip band; null for nothing. </summary>
    public required Func<TimelineCutTarget?> TimelineCutSelected { get; init; }

    /// <summary> The popup that changes the clip's length is open. </summary>
    public required Func<bool> TimelineLengthOpen { get; init; }

    /// <summary> The popup that spawns a partner is open. </summary>
    public required Func<bool> TimelineSpawnOpen { get; init; }

    /// <summary> How many partners are spawned. </summary>
    public required Func<int> TimelinePartners { get; init; }

    // ---- The Bones window ----

    public required Func<bool> BonesOpen { get; init; }

    /// <summary> Opens the Bones window or brings it to front. </summary>
    public required Action ShowBones { get; init; }

    /// <summary> The bone picked first; null for none. </summary>
    public required Func<string?> TimelineBone { get; init; }

    /// <summary> That bone has a key at the playhead in the selected layer. </summary>
    public required Func<bool> TimelineBoneKeyed { get; init; }

    // ---- The physics editor ----

    /// <summary> Opens the physics editor in Advanced or brings it to front there. </summary>
    public required Action ShowPhysics { get; init; }

    /// <summary> As <see cref="ShowPhysics"/>, in Simple. </summary>
    public required Action ShowPhysicsSimple { get; init; }

    /// <summary> The parts of the open file that Simple can set, and the one picked there. </summary>
    public required Func<int> PhysicsSimpleParts { get; init; }
    public required Func<PhysicsPart?> PhysicsSimplePart { get; init; }

    /// <summary> The picked part's slider can move; null when the part has no such slider. </summary>
    public required Func<PhysicsLook, bool?> PhysicsLookMoves { get; init; }

    /// <summary> It shows the body's physics. </summary>
    public required Func<bool> PhysicsBodyOpen { get; init; }

    /// <summary> It reads, measures, previews or saves something now. </summary>
    public required Func<bool> PhysicsBusy { get; init; }

    /// <summary> The open file's areas, and how many of them show their chains. </summary>
    public required Func<int> PhysicsAreas { get; init; }
    public required Func<int> PhysicsOpenAreas { get; init; }

    /// <summary> What is picked, compared by value, and its open tab, counted from 0; -1 for a pick without tabs. </summary>
    public required Func<PhysicsFocus> PhysicsFocus { get; init; }
    public required Func<int> PhysicsTab { get; init; }

    /// <summary> What is picked has another side, so Mirror L/R shows. </summary>
    public required Func<bool> PhysicsCanMirror { get; init; }

    /// <summary> Goes up with every change to the open physics. </summary>
    public required Func<int> PhysicsRevision { get; init; }

    /// <summary> The character shows the preview. </summary>
    public required Func<bool> PhysicsPreviewOn { get; init; }

    /// <summary> The character walks or runs in place for the editor. </summary>
    public required Func<bool> PhysicsWalking { get; init; }

    /// <summary> Fits to the body measured so far, and the popup one opens is open. A body that fits already opens none. </summary>
    public required Func<int> PhysicsFits { get; init; }
    public required Func<bool> PhysicsFitOpen { get; init; }

    /// <summary> The save popup is open. </summary>
    public required Func<bool> PhysicsSaveOpen { get; init; }

    /// <summary> The save goes into a mod of its own, not the one the file comes from. </summary>
    public required Func<bool> PhysicsSavesToNewMod { get; init; }

    /// <summary> Save as its own mod, which the popup names this as it opens. </summary>
    public required Action<string> KeepPhysicsSaveInNewMod { get; init; }

    /// <summary> Saves as a mod of their own that landed so far. </summary>
    public required Func<int> PhysicsSaves { get; init; }

    // ---- The Mod Browser's build window, on its draft ----

    public required Func<bool> BuildOpen { get; init; }

    /// <summary> Opens the build window or brings it to front. </summary>
    public required Action OpenBuild { get; init; }

    /// <summary> Items in the draft. </summary>
    public required Func<int> BuildItems { get; init; }

    /// <summary> The build window shows Add from game. </summary>
    public required Func<bool> BuildBrowsing { get; init; }

    /// <summary> Switches the build window to its Set-up view, and to its Overview. </summary>
    public required Action ShowBuildSetUp { get; init; }
    public required Action ShowBuildOverview { get; init; }

    /// <summary> The new mod's name as typed (empty for none), and the name the draft builds under while none is typed. </summary>
    public required Func<string> BuildModName { get; init; }
    public required Func<string> BuildDefaultModName { get; init; }

    public required Action<string> SetBuildModName { get; init; }

    public required Func<bool> BuildRunning { get; init; }

    /// <summary> Why Build mod can't start now; null when it can. </summary>
    public required Func<string?> BuildBlocked { get; init; }

    /// <summary> Builds that finished and succeeded so far. </summary>
    public required Func<int> BuildsSucceeded { get; init; }
}
