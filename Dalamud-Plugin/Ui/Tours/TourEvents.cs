using InstantEdit.Models;

namespace InstantEdit.Ui.Tours;

/// <summary>
/// What happened outside the windows that a tour waits for: a model sent to Blender, an export landing back. Counts, so a step
/// takes its baseline on entry and goes on only for what came after. The plugin calls these on the framework thread (the
/// sends and exports finish on workers and are posted there), where the seams read them. Dalamud-free.
/// </summary>
internal sealed class TourEvents
{
    /// <summary> Models sent to Blender, the last one's game path, and whether it was Game data (its export makes a new mod). </summary>
    public int ModelsSent { get; private set; }
    public string? LastSentGamePath { get; private set; }
    public bool LastSentWasGame { get; private set; }

    /// <summary> Exports that made a new mod, and exports written into the model's own mod. </summary>
    public int NewModExports { get; private set; }
    public int ModExports { get; private set; }

    /// <summary> Builds of the draft that finished and succeeded. </summary>
    public int BuildsSucceeded { get; private set; }

    /// <summary> A build of the draft finished; only one that succeeded counts. </summary>
    public void BuildFinished(bool succeeded)
    {
        if (succeeded)
            BuildsSucceeded++;
    }

    /// <summary> A model row's send finished; only one that reached Blender counts. </summary>
    public void ModelSent(bool success, string gamePath, bool gameData)
    {
        if (!success)
            return;
        ModelsSent++;
        LastSentGamePath = gamePath;
        LastSentWasGame = gameData;
    }

    /// <summary> An export from Blender landed; only one that made a new mod, or was written into its mod, counts. </summary>
    public void ExportLanded(bool success, ResultCode code)
    {
        if (!success)
            return;
        if (TourCatalog.IsNewModCode(code))
            NewModExports++;
        else if (code is ResultCode.ExportApplied or ResultCode.ExportAppliedWithWarnings)
            ModExports++;
    }
}
