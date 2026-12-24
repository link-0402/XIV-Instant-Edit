using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using InstantEdit.Services.Previews;

namespace InstantEdit.Services.Painter;

/// <summary> A model whose meshes a texture set covers, re-read on sends of projects without saved UVs (<see cref="PainterJobStore.LoadCoverage"/>). </summary>
/// <param name="Source">Absolute file for modded models; the game path for vanilla ones.</param>
/// <param name="AttributeMasks">The character's enabled attributes for the model when the project was made; empty when unknown.</param>
internal sealed record PainterCoverageModel(string Source, bool Vanilla, IReadOnlyList<int> Meshes, IReadOnlyList<uint>? AttributeMasks = null)
{
    /// <summary> Whether the project drew this submesh: all of its attributes were enabled. </summary>
    public bool Draws(ModelSubmesh submesh) => PainterVisibility.Draws(AttributeMasks, submesh);
}

/// <summary> One texture a Painter project sends back, and the session that applies it. </summary>
internal sealed record PainterTarget
{
    public string Key { get; init; } = "";
    public string TextureSet { get; init; } = "";
    public string GamePath { get; init; } = "";
    public Guid SessionId { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary> Size of Painter's file: the texture is its top-left corner, all of it unless the set was made square. 0 for older projects. </summary>
    public int ExportWidth { get; init; }
    public int ExportHeight { get; init; }
    /// <summary> The texture's own size when it was too small to paint on, so <see cref="Width"/> × <see cref="Height"/> is its set's; 0 otherwise. </summary>
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
    /// <summary> Pixel hash of Painter's first, untouched export; a send that matches it means "the original". </summary>
    public string BaselineHash { get; set; } = "";
    /// <summary>
    /// The mod's texture holds something painted in this project, so a send that matches the first export undoes it.
    /// Null in projects saved before this was kept.
    /// </summary>
    public bool? Sent { get; set; }
    /// <summary> Only this project's UV area is taken from Painter. Always set now; false only in older projects, whose sends are refused. </summary>
    public bool Protect { get; init; }
    /// <summary>
    /// The texture was already open in a session when the project started, and the project uses that
    /// session: discarding the project leaves it, and its original predates the project.
    /// </summary>
    public bool SessionReused { get; init; }
    public List<PainterCoverageModel> Coverage { get; init; } = [];
}

/// <summary> A Substance Painter project opened from On Screen. Kept in the config folder, not the cache. </summary>
internal sealed record PainterJob
{
    public Guid Id { get; init; }
    public string Capability { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string ActorName { get; init; } = "";
    public string ModelGamePath { get; init; } = "";
    public string NewModName { get; init; } = "";
    public DateTimeOffset Created { get; init; }
    public List<PainterTarget> Targets { get; init; } = [];
    public string State { get; set; } = PainterJobState.Sent;
    public string Message { get; set; } = "";
    public string ProjectPath { get; set; } = "";
    public DateTimeOffset? LastSent { get; set; }
}

internal static class PainterJobState
{
    public const string Sent = "sent";
    public const string Ready = "ready";
    public const string Failed = "failed";
}

/// <summary>
/// Durable list of Painter projects, rewritten atomically on each change, and beside it one file per project
/// with the UVs it drew, so an edited, moved or deleted model doesn't change what its sends cover.
/// </summary>
internal sealed class PainterJobStore
{
    private const string Schema = "instant-edit.painter-jobs";
    private const int Version = 1;
    private const int CoverageVersion = 1;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _path;
    private readonly string _coverageFolder;
    private readonly object _lock = new();
    private List<PainterJob> _jobs = [];

    private sealed record Document(
        [property: JsonPropertyName("schema")] string Schema,
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("jobs")] List<PainterJob> Jobs);

    public PainterJobStore(string configDirectory)
    {
        _path = Path.Combine(configDirectory, "PainterJobs.json");
        _coverageFolder = Path.Combine(configDirectory, "PainterCoverage");
    }

    public string LoadError { get; private set; } = "";

    public void Load()
    {
        lock (_lock)
        {
            if (!File.Exists(_path))
                return;
            try
            {
                var document = JsonSerializer.Deserialize<Document>(File.ReadAllBytes(_path), Options);
                if (document is null || document.Schema != Schema || document.Version != Version)
                    throw new InvalidDataException("Unsupported Painter project list.");
                _jobs = document.Jobs.Where(job => job.Id != Guid.Empty && job.Capability.Length > 0).ToList();
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                LoadError = "Couldn't load Painter projects; the file was kept. " + error.Message;
                _jobs = [];
            }
        }
    }

    public IReadOnlyList<PainterJob> Jobs
    {
        get { lock (_lock) return _jobs.ToArray(); }
    }

    public PainterJob? Find(Guid id)
    {
        lock (_lock) return _jobs.FirstOrDefault(job => job.Id == id);
    }

    /// <summary> The job, when the caller holds its capability. </summary>
    public PainterJob? Authorize(string jobId, string capability)
    {
        if (!Guid.TryParseExact(jobId, "N", out var id) || string.IsNullOrEmpty(capability))
            return null;
        var job = Find(id);
        if (job is null)
            return null;
        var expected = System.Text.Encoding.UTF8.GetBytes(job.Capability);
        var actual = System.Text.Encoding.UTF8.GetBytes(capability);
        return CryptographicOperations.FixedTimeEquals(expected, actual) ? job : null;
    }

    public bool LinksSession(Guid sessionId)
    {
        lock (_lock) return _jobs.Any(job => job.Targets.Any(target => target.SessionId == sessionId));
    }

    /// <summary> Whether a project other than <paramref name="jobId"/> links the session. </summary>
    public bool LinksSession(Guid sessionId, Guid jobId)
    {
        lock (_lock) return _jobs.Any(job => job.Id != jobId && job.Targets.Any(target => target.SessionId == sessionId));
    }

    /// <param name="coverage">The UV corners a new project drew, three per triangle, by texture set.</param>
    public void Save(PainterJob job, IReadOnlyDictionary<string, Vector2[]>? coverage = null)
    {
        lock (_lock)
        {
            if (coverage is not null)
                WriteCoverage(job.Id, coverage);
            _jobs.RemoveAll(existing => existing.Id == job.Id);
            _jobs.Add(job);
            try { Write(); }
            catch when (coverage is not null)
            {
                DeleteCoverage(job.Id);
                throw;
            }
        }
    }

    /// <summary> The UV corners the project drew, three per triangle, by texture set; null for projects saved before they were kept. </summary>
    public IReadOnlyDictionary<string, Vector2[]>? LoadCoverage(Guid id)
    {
        var path = CoveragePath(id);
        if (!File.Exists(path))
            return null;
        try
        {
            using var reader = new BinaryReader(new MemoryStream(File.ReadAllBytes(path)));
            if (reader.ReadInt32() != CoverageVersion)
                throw new InvalidDataException("Unknown version.");
            var coverage = new Dictionary<string, Vector2[]>(StringComparer.Ordinal);
            for (var sets = reader.ReadInt32(); sets > 0; sets--)
            {
                var name = reader.ReadString();
                var bytes = reader.ReadInt32() * 8L;
                if (bytes < 0 || bytes > reader.BaseStream.Length - reader.BaseStream.Position)
                    throw new InvalidDataException("Cut off.");
                var corners = new Vector2[bytes / 8];
                reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(corners.AsSpan()));
                coverage[name] = corners;
            }
            return coverage;
        }
        catch (Exception error) when (error is EndOfStreamException or InvalidDataException or FormatException)
        {
            throw new InvalidDataException("The project's saved UVs are damaged. Start the Painter project again.", error);
        }
    }

    private void WriteCoverage(Guid id, IReadOnlyDictionary<string, Vector2[]> coverage)
    {
        var path = CoveragePath(id);
        TextureFiles.EnsureLocalPath(path);
        Directory.CreateDirectory(_coverageFolder);
        using var bytes = new MemoryStream();
        using (var writer = new BinaryWriter(bytes))
        {
            writer.Write(CoverageVersion);
            writer.Write(coverage.Count);
            foreach (var (name, corners) in coverage)
            {
                writer.Write(name);
                writer.Write(corners.Length);
                writer.Write(MemoryMarshal.AsBytes(corners.AsSpan()));
            }
        }
        var temp = path + ".tmp";
        DurableFile.WriteAllBytes(temp, bytes.ToArray());
        File.Move(temp, path, true);
    }

    private void DeleteCoverage(Guid id)
    {
        try { File.Delete(CoveragePath(id)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Nothing reads a file whose project is gone.
        }
    }

    private string CoveragePath(Guid id) => Path.Combine(_coverageFolder, id.ToString("N") + ".bin");

    /// <summary> Records a change made to a job returned by this store. </summary>
    public void Update(Action change)
    {
        lock (_lock)
        {
            change();
            Write();
        }
    }

    public bool Remove(Guid id)
    {
        lock (_lock)
        {
            var removed = _jobs.RemoveAll(job => job.Id == id) > 0;
            if (removed)
            {
                Write();
                DeleteCoverage(id);
            }
            return removed;
        }
    }

    public static string NewCapability() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private void Write()
    {
        if (LoadError.Length > 0)
            throw new IOException(LoadError);
        TextureFiles.WriteJson(_path, new Document(Schema, Version, _jobs));
    }
}
