namespace InstantEdit.Services.TextureEditor;

/// <summary> Debounces live updates: one is due once no change has come for the delay. </summary>
internal sealed class LiveUpdateSchedule(long delayMs = 1000)
{
    private long lastChange;

    public bool Pending { get; private set; }

    public void Changed(long nowMs)
    {
        lastChange = nowMs;
        Pending = true;
    }

    public bool TakeDue(long nowMs)
    {
        if (!Pending || nowMs - lastChange < delayMs)
            return false;
        Pending = false;
        return true;
    }

    public void Cancel() => Pending = false;
}
