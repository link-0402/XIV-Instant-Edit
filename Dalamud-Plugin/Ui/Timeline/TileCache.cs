namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The pictures loaded for a browser's tiles, by source. A picture starts to load when its tile is drawn, <paramref name="loading"/> at
/// a time; past <paramref name="kept"/>, the ones not drawn for <paramref name="grace"/> frames are let go. No ImGui or Dalamud
/// dependencies. Drawing thread only.
/// </summary>
/// <param name="load">Loads the picture of a path; with true, the one the pose file at that path holds.</param>
internal sealed class TileCache<T>(Func<string, bool, Task<T?>> load, int loading, int kept, int grace) where T : class, IDisposable
{
    private sealed class Picture
    {
        public Task<T?>? Reading;
        public T? Wrap;
        // Read, with nothing to show: an image that failed, or a pose file holding no picture.
        public bool None;
        public int Used;
    }

    // By source: an image file's path, or a pose file's for the picture it holds.
    private readonly Dictionary<string, Picture> pictures = new(StringComparer.OrdinalIgnoreCase);
    // The pictures loading now, at most `loading` of them.
    private readonly List<Picture> reading = [];

    /// <summary>
    /// The picture of <paramref name="path"/> (with <paramref name="pose"/>, the one the pose file holds) for a tile drawn in
    /// <paramref name="frame"/>, or null while it loads or when there is none.
    /// </summary>
    public T? Get(string path, bool pose, int frame)
    {
        Collect();
        if (!pictures.TryGetValue(path, out var picture))
            pictures[path] = picture = new Picture();
        picture.Used = frame;
        if (picture.Wrap == null && !picture.None && picture.Reading == null && reading.Count < loading)
        {
            picture.Reading = Task.Run(() => load(path, pose));
            reading.Add(picture);
            LetGo(frame);
        }
        return picture.Wrap;
    }

    /// <summary>
    /// Takes in every picture that has loaded, whether its tile is still drawn or not: one scrolled away while it loaded would keep
    /// its place for good, and two of those would stop all loading.
    /// </summary>
    private void Collect()
    {
        for (var i = reading.Count - 1; i >= 0; i--)
        {
            var picture = reading[i];
            if (picture.Reading is not { IsCompleted: true } done)
                continue;
            reading.RemoveAt(i);
            picture.Reading = null;
            if (done.IsCompletedSuccessfully && done.Result is { } wrap)
                picture.Wrap = wrap;
            else
                picture.None = true;
        }
    }

    /// <summary>Lets go of the pictures not drawn for a while, oldest first, while more than <c>kept</c> are held.</summary>
    private void LetGo(int frame)
    {
        var held = pictures.Count(pair => pair.Value.Wrap != null);
        if (held <= kept)
            return;
        foreach (var (path, picture) in pictures.Where(pair => pair.Value.Wrap != null && frame - pair.Value.Used > grace)
                     .OrderBy(pair => pair.Value.Used).Take(held - kept).ToList())
        {
            picture.Wrap!.Dispose();
            pictures.Remove(path);
        }
    }

    /// <summary>Lets go of every picture, and of the ones still loading once they are made.</summary>
    public void Clear()
    {
        foreach (var picture in pictures.Values)
        {
            picture.Wrap?.Dispose();
            picture.Reading?.ContinueWith(task =>
            {
                if (task.IsCompletedSuccessfully)
                    task.Result?.Dispose();
            }, TaskScheduler.Default);
        }
        pictures.Clear();
        reading.Clear();
    }
}
