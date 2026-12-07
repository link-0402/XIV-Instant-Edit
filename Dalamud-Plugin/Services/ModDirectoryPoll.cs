namespace InstantEdit.Services;

/// <summary>
/// Penumbra's mod folder, read through <paramref name="read"/> (on the framework thread) until it answers. No answer, a failed
/// read or an empty one means "not known yet", and it is read again every <see cref="Interval"/>. Dalamud-free.
/// </summary>
internal sealed class ModDirectoryPoll(Func<Task<string?>> read)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private Task<string?>? _read;
    private DateTime _next = DateTime.MinValue;

    /// <summary>Penumbra's mod folder; null while not known yet.</summary>
    public string? Directory { get; private set; }

    public bool Known => Directory is not null;

    /// <summary>Forgets the folder, so the next <see cref="Poll"/> reads it again at once.</summary>
    public void Restart()
    {
        Directory = null;
        _read = null;
        _next = DateTime.MinValue;
    }

    /// <summary>Starts or finishes a read; true when the folder just became known.</summary>
    public bool Poll(DateTime now)
    {
        if (Known)
            return false;
        if (_read is null)
        {
            if (now < _next)
                return false;
            _next = now + Interval;
            try { _read = read(); }
            catch (Exception) { return false; }
        }
        if (!_read.IsCompleted)
            return false;
        var done = _read;
        _read = null;
        if (!done.IsCompletedSuccessfully)
        {
            _ = done.Exception;
            return false;
        }
        if (string.IsNullOrWhiteSpace(done.Result))
            return false;
        Directory = done.Result;
        return true;
    }
}
