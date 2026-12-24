using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using InstantEdit.Services.Painter;
using InstantEdit.Services.Previews;

namespace InstantEdit.Services.TextureEditor;

/// <summary> The mod file a Texture Editor save wrote, and its hash. </summary>
internal sealed record EditorSave(string Target, string ModRoot, string ModDirectory, string RelativePath, string Hash);

/// <summary> A saved texture's layers, read back: what <see cref="TextureEditorDocument"/> opens with. </summary>
internal sealed record TextureProject(RgbaImage Original, string OriginalHash, IReadOnlyList<TextureAdjustment> Stack, RgbaImage? Painted);

/// <summary>
/// A texture as the Texture Editor opens it. <paramref name="OriginalHash"/>: the hash of the file <paramref name="Original"/> was read from, empty
/// for a working TGA. <paramref name="LayersLost"/>: it was saved with layers that can't be read.
/// </summary>
internal sealed record EditorOpening(RgbaImage Original, string OriginalHash, IReadOnlyList<TextureAdjustment> Stack, RgbaImage? Painted, string? Variant,
    bool LayersLost);

/// <summary> An overlay image of a project: the tiles file with its texels. </summary>
internal sealed record ProjectLayer(string FileName, bool FaceSide, string Tiles);

/// <summary> The project file. <see cref="Original"/> and the tiles files are named after their hashes, which tells a damaged one. </summary>
internal sealed record ProjectRecord
{
    public const int CurrentVersion = 1;

    public int Version { get; init; }
    public required string Target { get; init; }
    public required string ModRoot { get; init; }
    public required string ModDirectory { get; init; }
    public required string RelativePath { get; init; }
    /// <summary> The hash of the file the save wrote: the project belongs to a file with this hash and to no other. </summary>
    public required string SavedHash { get; init; }
    public DateTimeOffset Saved { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public required string Original { get; init; }
    /// <summary> The painted texels, where they differ from the original's; null when nothing was painted. </summary>
    public string? Paint { get; init; }
    public required IReadOnlyList<ProjectLayer> Layers { get; init; }
    public required IReadOnlyList<LayerCard> Cards { get; init; }
}

/// <summary>
/// Keeps the layers of saved textures, so the Texture Editor opens them again: in the cache, a folder per written file with a
/// project file per save (<c>&lt;hash of the saved file&gt;.json</c>), the original as the texture file it was
/// (<c>&lt;hash&gt;.tex</c>) and the painted tiles of the texture and of each overlay (<c>&lt;hash&gt;.tiles</c>, compressed). Saves of
/// one file share what they have in common. Every member reads or writes files: never on the game thread.
/// </summary>
internal sealed partial class TextureProjectStore(Func<string> cacheRoot, Action<Exception, string> log)
{
    /// <summary> Also in TextureFiles.OwnedRootDirectories and OWNED_ROOT_DIRECTORIES of the Blender add-on's cache.py. </summary>
    public const string FolderName = "texture-projects";
    /// <summary> What clean-up knows of a folder; without it the time each project is lost for starts over. </summary>
    internal const string StateName = "state.json";
    private const string TileSuffix = ".tiles";
    private const string OriginalSuffix = ".tex";
    // Ends a tiles file; no tile has this key.
    private const int NoTile = -1;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter(null, allowIntegerValues: false) },
    };

    // One at a time: a clean-up between a save's files and its project file would take them for unused.
    private readonly object gate = new();

    /// <summary> What clean-up knows of a folder: the saved file as last read, and since when each project's hash isn't the file's. </summary>
    private sealed record State
    {
        public long Length { get; init; }
        public DateTime WrittenUtc { get; init; }
        public string Hash { get; init; } = string.Empty;
        public Dictionary<string, DateTimeOffset> Lost { get; init; } = [];
    }

    // ---- Writing ----

    /// <summary>
    /// Keeps a save's layers; throws when it can't. Returns the hash the original is kept under, for the next save.
    /// <paramref name="originalHash"/> is the hash of the file <paramref name="original"/> was read from (empty when it came from none)
    /// and <paramref name="copies"/> the files that may still hold it; without one the original's pixels are written, uncompressed.
    /// </summary>
    public string Keep(EditorSave save, IReadOnlyList<TextureAdjustment> stack, RgbaImage original, RgbaImage? painted, string originalHash,
        IEnumerable<string> copies)
    {
        lock (gate)
        {
            var folder = FolderFor(save.Target);
            TextureFiles.EnsureLocalPath(folder);
            Directory.CreateDirectory(folder);
            var file = ProjectFile(folder, save.Hash);
            if (File.Exists(file) && VersionOf(file) is { } version && version != ProjectRecord.CurrentVersion)
                throw new IOException("A project of another version is kept for this texture.");
            var layers = stack.OfType<OverlayAdjustment>().Select(card => card.Layer).Distinct().ToList();
            var record = new ProjectRecord
            {
                Version = ProjectRecord.CurrentVersion, Target = Path.GetFullPath(save.Target), ModRoot = save.ModRoot, ModDirectory = save.ModDirectory,
                RelativePath = save.RelativePath, SavedHash = save.Hash, Saved = DateTimeOffset.UtcNow, Width = original.Width, Height = original.Height,
                Original = KeepOriginal(folder, original, originalHash, copies),
                Paint = painted is null ? null : WriteTiles(folder, painted, original),
                Layers = layers.Select(layer => new ProjectLayer(layer.FileName, layer.FaceSide, WriteTiles(folder, layer.Full, null))).ToList(),
                Cards = stack.Select(card => LayerCard.Of(card, layers.IndexOf)).ToList(),
            };
            // Last, so a project file always has the files it names.
            WriteJson(file, record);
            return record.Original;
        }
    }

    private static string KeepOriginal(string folder, RgbaImage original, string originalHash, IEnumerable<string> copies)
    {
        if (originalHash.Length > 0)
        {
            var kept = Path.Combine(folder, originalHash + OriginalSuffix);
            if (Holds(kept, originalHash))
                return originalHash;
            foreach (var copy in copies)
                if (Holds(copy, originalHash))
                {
                    var bytes = TextureFiles.Read(copy);
                    if (TextureFiles.Hash(bytes) == originalHash && WriteHashed(folder, OriginalSuffix, stream => stream.Write(bytes)) == originalHash)
                        return originalHash;
                }
        }
        return WriteHashed(folder, OriginalSuffix, stream =>
        {
            stream.Write(TextureFiles.BgraTexHeader(original.Width, original.Height));
            var row = new byte[original.Width * 4];
            for (var y = 0; y < original.Height; y++)
            {
                original.Pixels.AsSpan(y * row.Length, row.Length).CopyTo(row);
                SwapRedAndBlue(row);
                stream.Write(row);
            }
        });
    }

    /// <summary> The tiles of an image that differ from <paramref name="under"/> (from a clear image without one): a key and the texels, each. </summary>
    private static string WriteTiles(string folder, RgbaImage image, RgbaImage? under) => WriteHashed(folder, TileSuffix, stream =>
    {
        using var packed = new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true);
        Span<byte> number = stackalloc byte[4];
        foreach (var key in TileKeys(image.Width, image.Height))
        {
            var tile = PaintStroke.CopyTile(image, key & 0xFFFF, key >> 16);
            if (under is null ? tile.AsSpan().IndexOfAnyExcept((byte)0) < 0 : tile.AsSpan().SequenceEqual(PaintStroke.CopyTile(under, key & 0xFFFF, key >> 16)))
                continue;
            BinaryPrimitives.WriteInt32LittleEndian(number, key);
            packed.Write(number);
            packed.Write(tile);
        }
        BinaryPrimitives.WriteInt32LittleEndian(number, NoTile);
        packed.Write(number);
    });

    /// <summary> Writes a file named after the hash of what <paramref name="write"/> puts in it. </summary>
    private static string WriteHashed(string folder, string suffix, Action<Stream> write)
    {
        var temporary = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp");
        try
        {
            string name;
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var sha = SHA256.Create();
                using (var hashed = new CryptoStream(file, sha, CryptoStreamMode.Write, leaveOpen: true))
                    write(hashed);
                file.Flush(true);
                name = Convert.ToHexString(sha.Hash!);
            }
            File.Move(temporary, Path.Combine(folder, name + suffix), true);
            return name;
        }
        finally { File.Delete(temporary); }
    }

    private static void WriteJson(string path, object value)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        try
        {
            DurableFile.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    // ---- Reading ----

    /// <summary>
    /// The layers kept for the file at <paramref name="target"/> with this <paramref name="savedHash"/>; null when there are none. Lost: there are
    /// some, but they can't be read (damaged, or of another version); they stay on disk.
    /// </summary>
    public (TextureProject? Project, bool Lost) Load(string target, string savedHash)
    {
        lock (gate)
        {
            var kept = false;
            try
            {
                var folder = FolderFor(target);
                var file = ProjectFile(folder, savedHash);
                if (!File.Exists(file))
                    return (null, false);
                kept = true;
                return (Read(folder, ReadRecord(file)), false);
            }
            catch (Exception error)
            {
                log(error, "The Texture Editor's layers of a saved texture couldn't be read; the texture opens as it is.");
                return (null, kept);
            }
        }
    }

    private static TextureProject Read(string folder, ProjectRecord record)
    {
        var tex = TextureFiles.Read(Path.Combine(folder, Hashed(record.Original) + OriginalSuffix));
        if (TextureFiles.Hash(tex) != record.Original)
            throw new InvalidDataException("The project's original texture is damaged.");
        var original = Decode(tex);
        if (original.Width != record.Width || original.Height != record.Height)
            throw new InvalidDataException("The project's original texture has another size.");
        RgbaImage? painted = null;
        if (record.Paint is { } paint)
        {
            painted = new RgbaImage(original.Width, original.Height, (byte[])original.Pixels.Clone());
            ReadTiles(folder, paint, painted);
        }
        var layers = new List<OverlayLayer>();
        foreach (var layer in record.Layers)
        {
            var full = new RgbaImage(original.Width, original.Height);
            ReadTiles(folder, layer.Tiles, full);
            layers.Add(new OverlayLayer(layer.FileName, full, layer.FaceSide));
        }
        return new TextureProject(original, record.Original, record.Cards.Select(card => card.ToAdjustment(layers)).ToList(), painted);
    }

    private static void ReadTiles(string folder, string hash, RgbaImage image)
    {
        using var file = WrittenFile.Open(Path.Combine(folder, Hashed(hash) + TileSuffix));
        if (Convert.ToHexString(SHA256.HashData(file)) != hash)
            throw new InvalidDataException("The project's painted tiles are damaged.");
        file.Position = 0;
        using var packed = new DeflateStream(file, CompressionMode.Decompress);
        var keys = TileKeys(image.Width, image.Height).ToHashSet();
        var number = new byte[4];
        while (true)
        {
            packed.ReadExactly(number);
            var key = BinaryPrimitives.ReadInt32LittleEndian(number);
            if (key == NoTile)
                return;
            if (!keys.Remove(key))
                throw new InvalidDataException("The project's painted tiles don't fit the texture.");
            var rect = PaintStroke.TileRect(key).Intersect(new PixelRect(0, 0, image.Width, image.Height));
            var tile = new byte[rect.Width * rect.Height * 4];
            packed.ReadExactly(tile);
            PaintStroke.WriteTile(image, key, tile);
        }
    }

    private static ProjectRecord ReadRecord(string file)
    {
        var bytes = File.ReadAllBytes(file);
        if ((VersionIn(bytes) ?? throw new InvalidDataException("The project file gives no version.")) != ProjectRecord.CurrentVersion)
            throw new NotSupportedException("The project is of another version.");
        var record = JsonSerializer.Deserialize<ProjectRecord>(bytes, Json) ?? throw new InvalidDataException("The project file is empty.");
        if (record.SavedHash != Path.GetFileNameWithoutExtension(file) || record.Layers is null || record.Cards is null ||
            !string.Equals(Path.GetFileName(Path.GetDirectoryName(file)), NameFor(record.Target), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The project file belongs to another texture.");
        return record;
    }

    /// <summary> The version a project file gives; null when it can't be read as one. </summary>
    private static int? VersionOf(string file)
    {
        try { return VersionIn(File.ReadAllBytes(file)); }
        catch (JsonException) { return null; }
    }

    private static int? VersionIn(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(nameof(ProjectRecord.Version), out var version) &&
               version.TryGetInt32(out var number) ? number : null;
    }

    /// <summary> A texture file's largest level as RGBA. </summary>
    public static RgbaImage Decode(byte[] tex)
    {
        var decoded = TextureDecoder.Decode(TextureFiles.NormalizeMipOffsets(tex), int.MaxValue);
        SwapRedAndBlue(decoded.Bgra);
        return new RgbaImage(decoded.Width, decoded.Height, decoded.Bgra);
    }

    // ---- Clean-up ----

    /// <summary>
    /// Deletes the projects whose file no longer is what they were saved with, once that has been so for <paramref name="keepFor"/> and no backup can
    /// bring it back (<paramref name="comesBack"/>), and the originals and tiles nothing uses any more. A file that can't be looked at says nothing.
    /// </summary>
    public void CleanUp(TimeSpan keepFor, DateTimeOffset now, Func<ProjectRecord, bool> comesBack)
    {
        var root = Path.Combine(cacheRoot(), FolderName);
        if (!Directory.Exists(root))
            return;
        foreach (var folder in Directory.GetDirectories(root))
        {
            if (!FolderNames().IsMatch(Path.GetFileName(folder)) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                continue;
            lock (gate)
            {
                try { CleanUp(folder, keepFor, now, comesBack); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    log(error, "The Texture Editor's layers of a saved texture couldn't be cleaned up; they were kept.");
                }
            }
        }
    }

    private static void CleanUp(string folder, TimeSpan keepFor, DateTimeOffset now, Func<ProjectRecord, bool> comesBack)
    {
        var records = new List<(string File, ProjectRecord Record)>();
        var damaged = 0;
        foreach (var file in Directory.GetFiles(folder, "*.json"))
        {
            if (Path.GetFileName(file) == StateName)
                continue;
            try { records.Add((file, ReadRecord(file))); }
            // Another version's: that version looks after the folder.
            catch (NotSupportedException) { return; }
            catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
            {
                if (now - File.GetLastWriteTimeUtc(file) >= keepFor)
                    File.Delete(file);
                else
                    damaged++;
            }
        }
        if (records.Count > 0)
        {
            var before = ReadState(folder);
            var state = before;
            var (target, modRoot) = (records[0].Record.Target, records[0].Record.ModRoot);
            var presence = WrittenFile.Read(target, modRoot, stream =>
            {
                var written = File.GetLastWriteTimeUtc(target);
                if (state.Hash.Length == 0 || state.Length != stream.Length || state.WrittenUtc != written)
                    state = state with { Length = stream.Length, WrittenUtc = written, Hash = Convert.ToHexString(SHA256.HashData(stream)) };
            });
            if (presence == WrittenFile.Presence.Unknown)
                return;
            var lost = new Dictionary<string, DateTimeOffset>();
            foreach (var (file, record) in records.ToArray())
            {
                if (presence == WrittenFile.Presence.There && state.Hash == record.SavedHash)
                    continue;
                var since = before.Lost.TryGetValue(record.SavedHash, out var known) ? known : now;
                if (now - since >= keepFor)
                {
                    if (!comesBack(record))
                    {
                        File.Delete(file);
                        records.Remove((file, record));
                        continue;
                    }
                    since = now;
                }
                lost[record.SavedHash] = since;
            }
            if (state != before || lost.Count != before.Lost.Count || lost.Any(pair => !before.Lost.TryGetValue(pair.Key, out var known) || known != pair.Value))
                WriteJson(Path.Combine(folder, StateName), state with { Lost = lost });
        }
        // A damaged project may name files the others don't.
        if (damaged > 0)
            return;
        var used = records.SelectMany(pair => pair.Record.Layers.Select(layer => layer.Tiles).Append(pair.Record.Paint ?? string.Empty)
            .Select(hash => hash + TileSuffix).Append(pair.Record.Original + OriginalSuffix)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.GetFiles(folder))
        {
            var name = Path.GetFileName(file);
            if (HashedNames().IsMatch(name) && !used.Contains(name) || TemporaryNames().IsMatch(name) || name == StateName && records.Count == 0)
                File.Delete(file);
        }
        if (records.Count == 0 && !Directory.EnumerateFileSystemEntries(folder).Any())
            Directory.Delete(folder);
    }

    private static State ReadState(string folder)
    {
        var file = Path.Combine(folder, StateName);
        if (!File.Exists(file))
            return new State();
        // Without it the clean-up reads the file again and the time starts over.
        try { return JsonSerializer.Deserialize<State>(File.ReadAllBytes(file), Json) is { Hash: not null, Lost: not null } state ? state : new State(); }
        catch (JsonException) { return new State(); }
    }

    // ---- Names ----

    private string FolderFor(string target) => Path.Combine(cacheRoot(), FolderName, NameFor(target));

    // Short: a mod's paths can be long already, and the cache folder's too.
    private static string NameFor(string target) => TextureFiles.Hash(Encoding.UTF8.GetBytes(Path.GetFullPath(target).ToUpperInvariant()))[..32];

    private static string ProjectFile(string folder, string savedHash) => Path.Combine(folder, Hashed(savedHash) + ".json");

    /// <summary> A hash as a file name; one that isn't a hash is refused. </summary>
    private static string Hashed(string hash) => Hashes().IsMatch(hash) ? hash : throw new InvalidDataException("The project names a file that isn't its own.");

    private static bool Holds(string file, string hash)
    {
        try
        {
            using var stream = WrittenFile.Open(file);
            return Convert.ToHexString(SHA256.HashData(stream)) == hash;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static IEnumerable<int> TileKeys(int width, int height)
    {
        for (var y = 0; y * PaintStroke.TileSize < height; y++)
        for (var x = 0; x * PaintStroke.TileSize < width; x++)
            yield return PaintStroke.TileKey(x, y);
    }

    private static void SwapRedAndBlue(byte[] pixels)
    {
        for (var i = 0; i < pixels.Length; i += 4)
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
    }

    [GeneratedRegex("^[0-9A-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Hashes();

    [GeneratedRegex("^[0-9A-F]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex FolderNames();

    [GeneratedRegex(@"^[0-9A-F]{64}\.(tex|tiles)$", RegexOptions.CultureInvariant)]
    private static partial Regex HashedNames();

    [GeneratedRegex(@"^[0-9a-f]{32}\.tmp$", RegexOptions.CultureInvariant)]
    private static partial Regex TemporaryNames();
}
