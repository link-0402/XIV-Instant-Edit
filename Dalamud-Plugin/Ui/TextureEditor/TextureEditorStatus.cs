using InstantEdit.Services.TextureEditor;

namespace InstantEdit.Ui.TextureEditing;

/// <summary> What closing the Texture Editor does first. </summary>
internal enum CloseAction { CloseNow, AskUnsaved }

/// <summary> The Texture Editor's footer and close decisions, free of ImGui and Dalamud. </summary>
internal static class TextureEditorStatus
{
    /// <summary>
    /// The footer's live status: a change waiting for the character, or whether the character shows the edit.
    /// <paramref name="failed"/>: the last live update failed, so the character doesn't show the latest change.
    /// </summary>
    public static string LiveText(bool pending, LiveSwapState state, bool failed)
        => pending ? "Character updates 1 second after your last change"
            : state == LiveSwapState.Lost || failed ? "Not shown on the character"
            : "Character up to date";

    public static CloseAction OnClose(bool dirty) => dirty ? CloseAction.AskUnsaved : CloseAction.CloseNow;

    public const string FromOnScreen = "Open it from On Screen to use this.";

    /// <summary> Tools, adjustments, undo and redo wait while a save or a fill runs: both read the painted texture on a worker. </summary>
    public static bool CanEdit(bool saving, bool filling) => !saving && !filling;

    /// <summary> The canvas paints when edits can run, Before is off and the mask it should use is made. </summary>
    public static bool CanPaint(bool saving, bool filling, bool before, bool maskPending) => CanEdit(saving, filling) && !before && !maskPending;

    /// <summary> Undo or redo: a step to take, edits can run, and no stroke is under way. </summary>
    public static bool CanStep(bool hasStep, bool saving, bool filling, bool stroking) => hasStep && CanEdit(saving, filling) && !stroking;

    /// <summary> Why the rows mask can't be used; null when it can. </summary>
    public static string? RowsMaskHint(bool fromOnScreen, bool reading, bool available)
        => !fromOnScreen ? FromOnScreen : reading ? "Reading the material" : available ? null : "This material has no index map.";

    /// <summary> Why the UV mask and UV lines can't be used; null when they can. </summary>
    public static string? UvMaskHint(bool fromOnScreen, bool reading, bool available)
        => !fromOnScreen ? FromOnScreen : reading ? "Reading the model" : available ? null : "No model on screen uses this texture.";

    /// <summary> The fill's tolerance slider (0 to 100) as the largest channel difference it accepts (0 to 255). </summary>
    public static int FillTolerance(int percent) => (Math.Clamp(percent, 0, 100) * 255 + 50) / 100;
}
