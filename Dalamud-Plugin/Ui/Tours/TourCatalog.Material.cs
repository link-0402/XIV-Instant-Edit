using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string MaterialKey = "material";
    private const string MaterialTitle = "Tweak a material";

    /// <summary>
    /// Tour 4, the material window: the material of your best shown gear (<see cref="TourPicks"/>) opened with its palette, its
    /// shader, a value changed, the presets, then Save. A Game data material's save writes a new mod; a modded one's writes into its
    /// mod, and the tour ends in History, where that save's Undo is pressed.
    /// </summary>
    private static TourDefinition Material(TourSeams s)
    {
        var prepare = ShowOnScreen(s, ResourceKinds.Material);
        var openFirst = Lost("Open a material with its palette.", OnScreenRowPalettePick, prepare);
        var ticked = false;
        // A save into the material's own mod made a History entry, which the last steps undo.
        var savedIntoMod = false;
        // An edit step passed; a material with nothing to edit has nothing to save either.
        var changed = false;
        // The saves in History before the Save step; more than any before it.
        var saves = int.MaxValue;
        // The undos in History as that save landed: one more, from the window's menu, leaves nothing of it to undo.
        var undos = int.MaxValue;
        var showHistory = ShowMain(s, MainTab.TextureEdits);
        // A real edit, left unsaved.
        Func<Func<bool>> edited = () =>
        {
            var edits = s.MaterialEdits();
            return () =>
            {
                if (s.MaterialEdits() <= edits || !s.MaterialDirty())
                    return false;
                changed = true;
                return true;
            };
        };
        return new(MaterialKey, MaterialTitle, TourIcon.Palette, 2, TourNeeds.None,
        [
            // Only when On Screen shows no material of your gear: Include vanilla lists the game's own.
            VanillaStep(s, OnScreenRowPalettePick, () => ticked = true, prepare),
            new(OnScreenRowPalettePick, "Open a material", "The palette opens the material editor.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                YourTurnLabel = "Press the palette",
                Prepare = prepare,
                Arm = () =>
                {
                    var opens = s.MaterialOpens();
                    return () => s.MaterialOpens() > opens && s.MaterialLoaded();
                },
                Lost = RowLost(s, "material"),
            },
            new(MatShader, "Shader", "Decides what the material can do.")
            {
                Window = s.MaterialOpen,
                Prepare = s.ReopenMaterial,
                Lost = openFirst,
            },
            // One of these two shows, for what the material has; the colour rows step counts for either.
            new(MatFirstValue, "Values", "Change the highlighted value.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                Extra = true,
                YourTurnLabel = "Change the value",
                Clear = true,
                Window = s.MaterialOpen,
                Prepare = s.ReopenMaterial,
                SkipIf = () => s.MaterialEditTarget() != MatFirstValue,
                Linger = true,
                Arm = edited,
                Lost = Lost("Open the Values tab.", MatValuesTab),
            },
            new(MatRowBaseColour, "Colour rows", "Click Base colour and pick a new colour. Close the picker when you like it.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                YourTurnLabel = "Pick a new colour",
                Clear = true,
                Window = s.MaterialOpen,
                Prepare = s.ReopenMaterial,
                SkipIf = () => s.MaterialEditTarget() != MatRowBaseColour,
                Linger = true,
                Arm = edited,
                Lost = Lost("Open the Colour rows tab.", MatRowsTab),
            },
            new(MatPresets, "Presets", "Ready-made looks for this shader.")
            {
                Window = s.MaterialOpen,
                Prepare = s.ReopenMaterial,
                SkipIf = () => !s.MaterialPresets(),
            },
            // In place of the next one for a material from a mod: its save writes into that mod, and History lists it.
            new(MatSave, "Save", "Saves into its mod. You can undo it in History.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                Extra = true,
                YourTurnLabel = "Press Save",
                Window = s.MaterialOpen,
                Prepare = s.ReopenMaterial,
                // Also with the change undone, which greys Save; not while a save runs, nor once it landed.
                SkipIf = () => !changed || s.MaterialSourceIsGame() || !s.MaterialDirty() && !s.MaterialSaving() && s.HistorySaves() <= saves,
                Arm = () =>
                {
                    saves = s.HistorySaves();
                    return () =>
                    {
                        if (s.MaterialSaving() || s.MaterialDirty() || s.HistorySaves() <= saves)
                            return false;
                        savedIntoMod = true;
                        undos = s.HistoryUndos();
                        return true;
                    };
                },
            },
            // Only for a material from the game's files: its save writes a new mod.
            new(MatSave, "Save", "Writes a new mod with your material.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Press Save",
                Window = s.MaterialOpen,
                Prepare = s.ReopenMaterial,
                SkipIf = () => !changed || !s.MaterialSourceIsGame() || !s.MaterialDirty() && !s.MaterialNaming() && !s.MaterialSaving(),
                Arm = () => s.MaterialNaming,
            },
            // Goes once the save made the material the new mod's, and when the name is cancelled.
            new(MatNewModName, "Name your mod", "Press Save to write it.", TourStepKind.Pointer)
            {
                InPopup = true,
                Window = s.MaterialOpen,
                SkipIf = () => !s.MaterialSourceIsGame() || !s.MaterialNaming() && !s.MaterialSaving(),
                Arm = () =>
                {
                    s.PrefillMaterialModName(NewModName(MaterialTitle, s.Now()));
                    return () => !s.MaterialSourceIsGame() && !s.MaterialDirty();
                },
            },
            // The rest only after a save into the material's own mod: a new mod's first save has nothing to undo and no History entry.
            new(MatMenu, "Undo", "Undo last save lives in this menu.")
            {
                Window = s.MaterialOpen,
                Prepare = s.ReopenMaterial,
                SkipIf = () => !savedIntoMod,
            },
            new(HistoryFirstRow, "Your save", "The newest save is your material.")
            {
                Prepare = showHistory,
                SkipIf = () => !savedIntoMod || s.HistoryUndos() > undos,
            },
            new(HistoryRowUndo, "Undo", "Puts the material back as it was.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Press Undo",
                Prepare = showHistory,
                SkipIf = () => !savedIntoMod || s.HistoryUndos() > undos,
                Arm = () =>
                {
                    var before = s.HistoryUndos();
                    return () => s.HistoryUndos() > before;
                },
            },
        ])
        {
            Started = () =>
            {
                ticked = false;
                savedIntoMod = false;
                undos = int.MaxValue;
                changed = false;
                saves = int.MaxValue;
            },
            TickedVanilla = () => ticked,
        };
    }
}
