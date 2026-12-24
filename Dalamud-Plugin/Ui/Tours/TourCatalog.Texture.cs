using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string TextureKey = "texture";
    private const string TextureTitle = "Change a texture in game";

    /// <summary>
    /// Tour 2, the Texture Editor: the texture of your best shown gear (<see cref="TourPicks"/>) opened with Edit here, its views,
    /// the brush, an adjustment, Undo, then Save. A Game data texture opens into a new mod, which its first save writes; a modded one
    /// saves into its mod, which History then lists. Save is asked for only on the session the tour opened with nothing unsaved;
    /// any other gets Revert pointed at in its place, never pressed.
    /// </summary>
    private static TourDefinition Texture(TourSeams s)
    {
        // Edit here asked for the new mod's name; a texture opened without asking, whose session is taken once it shows; the session
        // the tour opened, and whether its save writes a new mod; whether that session was saved.
        var asked = false;
        var opening = false;
        Guid? tourSession = null;
        var newMod = false;
        var saved = false;
        // The saves before the Save step; more than any before it.
        var saves = int.MaxValue;
        var ticked = false;
        // A texture opened without the name: a modded one with nothing unsaved is the tour's; a Game data one with earlier work isn't.
        bool TourSession()
        {
            if (opening && s.TextureHasDocument() && s.TextureSession() is { } shown)
            {
                opening = false;
                if (shown != tourSession)
                {
                    var own = !s.TextureSessionNeedsMod() && !s.TextureDirty();
                    tourSession = own ? shown : null;
                    newMod = false;
                }
            }
            return tourSession is { } id && s.TextureSession() == id;
        }
        // Nothing painted, or all of it undone: Save is greyed. Not while a save runs, nor once it landed.
        bool NothingToSave() => !s.TextureDirty() && !s.TextureSaving() && s.TextureSaves() <= saves;
        Func<bool> Save()
        {
            saves = s.TextureSaves();
            return SavedCheck(s, () => saved = true);
        }
        // The editor's first steps take the session as soon as it shows, before a stroke makes it unsaved.
        Func<Func<bool>> take = () =>
        {
            TourSession();
            return () => false;
        };
        var prepare = ShowOnScreen(s, ResourceKinds.Texture);
        var openFirst = Lost("Open a texture with Edit here.", OnScreenRowMorePick, prepare);
        // The index of "Pick a texture".
        const int pickStep = 1;
        return new(TextureKey, TextureTitle, TourIcon.Image, 3, TourNeeds.None,
        [
            // Only when On Screen shows no texture of your gear that Edit here can open: Include vanilla lists the game's own.
            VanillaStep(s, OnScreenRowMorePick, () => ticked = true, prepare),
            new(OnScreenRowMorePick, "Pick a texture", "Open the menu of this texture.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                YourTurnLabel = "Open the menu",
                Prepare = prepare,
                Arm = () => s.PickedTextureMenuOpen,
                Lost = RowLost(s, "texture"),
            },
            new(OnScreenEditHere, "Edit here", "Opens the texture in the Texture Editor.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                InPopup = true,
                YourTurnLabel = "Press Edit here",
                Arm = () =>
                {
                    var opens = s.TextureEditorOpens();
                    return () =>
                    {
                        // A Game data texture asks for a new mod's name; a modded one, or one with earlier work, opens at once.
                        asked = s.TextureModNamePending();
                        if (asked || s.TextureEditorOpens() <= opens)
                            return asked;
                        opening = true;
                        return true;
                    };
                },
                Lost = Lost("Open the menu again and press Edit here.", OnScreenRowMorePick),
            },
            new(TexNewModName, "Name your mod", "Your edits go into a new mod.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                InPopup = true,
                YourTurnLabel = "Press Open texture",
                SkipIf = () => !asked,
                Arm = () =>
                {
                    s.PrefillTextureModName(NewModName(TextureTitle, s.Now()));
                    var naming = true;
                    var opens = s.TextureEditorOpens();
                    return () =>
                    {
                        // Again when the name was cancelled and Edit here asks once more.
                        if (s.TextureModNamePending() && !naming)
                            s.PrefillTextureModName(NewModName(TextureTitle, s.Now()));
                        naming = s.TextureModNamePending();
                        if (s.TextureEditorOpens() <= opens || !s.TextureHasDocument())
                            return false;
                        // A session without a mod yet: its first save writes a new mod, and nothing else.
                        tourSession = s.TextureSessionNeedsMod() ? s.TextureSession() : null;
                        newMod = tourSession is not null;
                        opening = false;
                        return true;
                    };
                },
                // Also while the texture opens, once the name is in.
                Lost = Lost("Your texture opens now. If you cancelled, open this menu and press Edit here again.", OnScreenRowMorePick, prepare),
            },
            new(TexViewRow, "View", "Look at one channel at a time.")
            {
                Window = s.TextureEditorOpen,
                Prepare = s.ReopenTextureEditor,
                Arm = take,
                Lost = openFirst,
            },
            new(TexToolBrush, "Brush", "Paint straight onto the texture.")
            {
                Window = s.TextureEditorOpen,
                Prepare = s.ReopenTextureEditor,
                Arm = take,
                Lost = openFirst,
            },
            new(TexCanvas, "Paint", "With the brush, drag on the texture. Your character updates as you paint.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Paint a stroke",
                Window = s.TextureEditorOpen,
                Prepare = s.ReopenTextureEditor,
                Linger = true,
                Arm = () =>
                {
                    var strokes = s.TexturePaintSteps();
                    return () =>
                    {
                        // Takes the session before the stroke makes it unsaved, however long the texture took to load.
                        TourSession();
                        return s.TexturePaintSteps() > strokes;
                    };
                },
                Lost = openFirst,
            },
            new(TexViewBefore, "Before", "Shows the texture without your edits. Press it again to go back.")
            {
                Window = s.TextureEditorOpen,
                Prepare = s.ReopenTextureEditor,
                Arm = take,
                Lost = openFirst,
            },
            new(TexAdjustmentAdd, "Adjustments", "These change colours without painting. Press Add and pick Hue, then drag its sliders.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Press Add",
                Window = s.TextureEditorOpen,
                Prepare = s.ReopenTextureEditor,
                Linger = true,
                Arm = () =>
                {
                    var count = s.TextureStackCount();
                    return () => s.TextureStackCount() > count;
                },
                Lost = openFirst,
            },
            new(TexUndo, "Undo", "Steps back one stroke or change.")
            {
                Window = s.TextureEditorOpen,
                Prepare = s.ReopenTextureEditor,
                Lost = openFirst,
            },
            // In place of the next one on a modded texture the tour opened: its save writes into that mod.
            new(TexSave, "Save", "Saves into its mod. You can undo it in History.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                Extra = true,
                YourTurnLabel = "Press Save",
                Window = s.TextureEditorOpen,
                Prepare = s.ReopenTextureEditor,
                SkipIf = () => !TourSession() || newMod || NothingToSave(),
                Arm = Save,
            },
            // Only on the tour's own new mod.
            new(TexSave, "Save", "Writes your new mod.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Press Save",
                Window = s.TextureEditorOpen,
                Prepare = s.ReopenTextureEditor,
                SkipIf = () => !TourSession() || !newMod || NothingToSave(),
                Arm = Save,
            },
            // In place of Save on any other texture: only points.
            new(TexRevert, "Revert", "Drops all unsaved edits. You had some before the tour, so it doesn't ask you to save.")
            {
                Extra = true,
                Window = s.TextureEditorOpen,
                Prepare = s.ReopenTextureEditor,
                SkipIf = TourSession,
            },
            // Only after a save into the texture's own mod: a new mod's first save has no History entry.
            new(MainTabHistory, "Undo a save", "Your save is in History.")
            {
                Prepare = ShowMain(s, MainTab.TextureEdits),
                SkipIf = () => !saved || newMod,
            },
        ])
        {
            // Kept over a pause, so Go on still knows the tour's own session when its texture is opened again.
            Started = () =>
            {
                asked = false;
                opening = false;
                tourSession = null;
                newMod = false;
                saved = false;
                saves = int.MaxValue;
                ticked = false;
            },
            TickedVanilla = () => ticked,
            // The editor's steps need its texture: with none left, go back to picking one.
            ResumeAt = index => index > pickStep && !s.TextureHasDocument() ? pickStep : index,
        };
    }

    /// <summary> A Save step's check: a save that finished after the step began, with nothing left unsaved; calls <paramref name="saved"/>. </summary>
    private static Func<bool> SavedCheck(TourSeams s, Action saved)
    {
        var saves = s.TextureSaves();
        return () =>
        {
            if (s.TextureSaves() <= saves || s.TextureSaving() || s.TextureDirty())
                return false;
            saved();
            return true;
        };
    }
}
