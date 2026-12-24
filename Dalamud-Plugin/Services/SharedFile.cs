using InstantEdit.Services.Animations;

namespace InstantEdit.Services;

/// <summary>
/// A file in the config folder that a store keeps in memory and writes whole, as another game client may too: read again before each
/// change (<see cref="Reread"/>), so the change goes onto what is there now. The store holds its own lock around both.
/// </summary>
internal sealed class SharedFile(string path)
{
    // The file as last read or written here; null before it was read.
    private (DateTime Written, long Length)? seen;
    // The file couldn't be opened: writing would put what the store keeps over what another client saved.
    private bool blocked;

    /// <summary>
    /// The file when it isn't as last seen here, else null: nothing new, no file, or one that can't be opened, with why in
    /// <paramref name="problem"/>.
    /// </summary>
    public byte[]? Reread(out string? problem)
    {
        problem = null;
        blocked = false;
        if (Stamp() is not { } now || now == seen)
            return null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            seen = now;
            return bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            blocked = true;
            problem = e.Message;
            return null;
        }
    }

    /// <summary>
    /// Writes the file whole; false, writing nothing, when the last <see cref="Reread"/> couldn't open it. Throws what
    /// <see cref="AnimationJournalStore.WriteAtomic"/> does.
    /// </summary>
    public bool Write(byte[] bytes)
    {
        if (blocked)
            return false;
        AnimationJournalStore.WriteAtomic(path, bytes);
        seen = Stamp();
        return true;
    }

    private (DateTime Written, long Length)? Stamp() =>
        new FileInfo(path) is { Exists: true } file ? (file.LastWriteTimeUtc, file.Length) : null;
}
