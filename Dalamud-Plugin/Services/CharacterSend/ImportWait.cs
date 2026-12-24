namespace InstantEdit.Services.CharacterSend;

/// <summary>
/// The wait until Blender has run a character send's imports, so the pose sent next finds the armature they built. A count
/// that stops falling (Blender held up by a dialog, say) ends the wait after <paramref name="stall"/>: Blender keys the pose
/// once the imports are done either way. A question Blender asks about the send is no stall: Blender gives it up on its own.
/// </summary>
internal sealed class ImportWait(TimeSpan stall)
{
    private int _fewest = int.MaxValue;
    private TimeSpan _progressAt;

    public string Progress { get; private set; } = "Waiting for Blender to import the models";

    /// <summary> Whether the wait is over, with Blender's status <paramref name="now"/> into it. </summary>
    public bool Over(BlenderStatus status, TimeSpan now)
    {
        // Blender answers slowly while an import holds its main thread; no answer counts as no progress.
        if (status.Reachable)
        {
            if (status.PendingImports <= 0)
                return true;
            if (status.WaitingForAnswer || status.PendingImports < _fewest)
            {
                _fewest = Math.Min(_fewest, status.PendingImports);
                _progressAt = now;
            }
            Progress = status.WaitingForAnswer
                ? BlenderStatus.WaitingText
                : $"Blender is importing the models: {status.PendingImports} to go";
        }
        return now - _progressAt >= stall;
    }
}
