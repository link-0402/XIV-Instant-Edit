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

    /// <summary>
    /// The session's status after a save when the footer should show it: the texture was kept uncompressed, or Penumbra
    /// couldn't show the saved file. Empty for a plain save.
    /// </summary>
    public static string SaveNote(string status)
        => status.Contains("saved uncompressed", StringComparison.Ordinal) || status.Contains("attention", StringComparison.Ordinal) ? status : string.Empty;

    public static CloseAction OnClose(bool dirty) => dirty ? CloseAction.AskUnsaved : CloseAction.CloseNow;

    public const string FromOnScreen = "Open it from On Screen to use this.";

    /// <summary> Tools, adjustments, undo and redo wait while a save or a fill runs: both read the painted texture on a worker. </summary>
    public static bool CanEdit(bool saving, bool filling) => !saving && !filling;

    /// <summary>
    /// The canvas paints when edits can run, Before is off, the mask it should use is made and the overlay it paints on
    /// (if any) is turned on (<paramref name="targetOff"/>).
    /// </summary>
    public static bool CanPaint(bool saving, bool filling, bool before, bool maskPending, bool targetOff = false)
        => CanEdit(saving, filling) && !before && !maskPending && !targetOff;

    /// <summary> The "Paint on" choices: the texture, then each overlay by its file name, a repeated name numbered from (2). </summary>
    public static IReadOnlyList<string> PaintTargets(IReadOnlyList<string> overlayFiles)
    {
        var labels = new List<string>(overlayFiles.Count + 1) { "Texture" };
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in overlayFiles)
        {
            seen[file] = seen.GetValueOrDefault(file) + 1;
            labels.Add(seen[file] == 1 ? file : $"{file} ({seen[file]})");
        }
        return labels;
    }

    /// <summary> Under Add while an overlay's file is read. </summary>
    public static string ReadingOverlay(string fileName) => $"Reading {fileName}";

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
