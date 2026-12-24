using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Services.Animations;

/// <summary>
/// The hand shapes the user captured from a posed hand, by name, kept in the config folder. A shape is each finger
/// bone's name and its turn from rest, as <see cref="HandShapes.Capture"/> gives them. The Timeline reads the list
/// on the UI thread while a bake may read a shape, so every member takes the lock. Another game client may write the
/// file too: a change goes onto what is there now (<see cref="SharedFile"/>).
/// </summary>
internal sealed class HandShapeLibrary
{
    private const string FileName = "HandShapes.json";
    // NaN has to read back so one bad shape is skipped, not the whole file.
    private static readonly JsonSerializerOptions Json = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    private readonly string? path;
    private readonly SharedFile? shared;
    private readonly Action<string>? warn;
    private readonly object gate = new();
    private Dictionary<string, ImmutableDictionary<string, Quaternion>> shapes = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct Turn(float X, float Y, float Z, float W);

    /// <param name="configDirectory">Where the shapes are kept; null keeps them in memory only.</param>
    public HandShapeLibrary(string? configDirectory, Action<string>? warn = null)
    {
        this.warn = warn;
        if (configDirectory == null)
            return;
        path = Path.Combine(configDirectory, FileName);
        shared = new SharedFile(path);
        Refresh();
    }

    /// <summary>Reads the file when it isn't as last seen here; the caller holds the lock, or is the constructor.</summary>
    private void Refresh()
    {
        string? problem = null;
        var bytes = shared?.Reread(out problem);
        if (problem != null)
            warn?.Invoke("Could not read saved hand shapes: " + problem);
        if (bytes == null)
            return;
        try
        {
            if (JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(bytes, Json) is not { } saved)
                return;
            var skipped = 0;
            var read = new Dictionary<string, ImmutableDictionary<string, Quaternion>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in saved)
            {
                if (Read(value) is { } turns && Check(name, turns, out var trimmed) == null && !read.ContainsKey(trimmed))
                    read[trimmed] = turns;
                else
                    skipped++;
            }
            shapes = read;
            if (skipped > 0)
            {
                Backup();
                warn?.Invoke($"Skipped {skipped} unreadable hand shape(s); backed up the file as {FileName}.bak.");
            }
        }
        catch (JsonException e)
        {
            Backup();
            warn?.Invoke("Could not read saved hand shapes: " + e.Message);
        }
    }

    /// <summary>Copies a file that didn't read whole beside it, so the next save, which writes only what was read, loses nothing.</summary>
    private void Backup()
    {
        try { File.Copy(path!, path + ".bak", true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            warn?.Invoke("Could not back up saved hand shapes: " + e.Message);
        }
    }

    /// <summary>The saved shapes' names, sorted ignoring case.</summary>
    public IReadOnlyList<string> Names
    {
        get { lock (gate) return shapes.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray(); }
    }

    /// <summary>The turns of the shape called <paramref name="name"/> (case ignored), or null when there is none.</summary>
    public ImmutableDictionary<string, Quaternion>? Get(string name)
    {
        lock (gate) return shapes.GetValueOrDefault(name.Trim());
    }

    /// <summary>
    /// Keeps <paramref name="turns"/> as <paramref name="name"/>, replacing a shape of the same name (case ignored).
    /// False, with a message for the user, when the name or the turns can't be kept or the file can't be written; the shapes stay as they were then.
    /// </summary>
    public bool Save(string name, ImmutableDictionary<string, Quaternion> turns, out string? error)
    {
        error = Check(name, turns, out var trimmed);
        if (error != null)
            return false;
        lock (gate)
        {
            Refresh();
            var changed = new Dictionary<string, ImmutableDictionary<string, Quaternion>>(shapes, StringComparer.OrdinalIgnoreCase);
            // Removed first so the name takes the new case.
            changed.Remove(trimmed);
            changed[trimmed] = turns;
            error = Write(changed);
            return error == null;
        }
    }

    /// <summary>Removes the shape called <paramref name="name"/> (case ignored); false when there was none or the file can't be written, and it stays then.</summary>
    public bool Delete(string name)
    {
        lock (gate)
        {
            Refresh();
            var changed = new Dictionary<string, ImmutableDictionary<string, Quaternion>>(shapes, StringComparer.OrdinalIgnoreCase);
            return changed.Remove(name.Trim()) && Write(changed) == null;
        }
    }

    /// <summary>
    /// Saves <paramref name="changed"/> to the file and keeps it as the shapes; the caller holds the lock. A failed save leaves the shapes
    /// as they were and gives a message for the user, else null.
    /// </summary>
    private string? Write(Dictionary<string, ImmutableDictionary<string, Quaternion>> changed)
    {
        if (shared != null)
        {
            var file = new SortedDictionary<string, Dictionary<string, Turn>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, turns) in changed)
                file[name] = turns.ToDictionary(pair => pair.Key, pair => new Turn(pair.Value.X, pair.Value.Y, pair.Value.Z, pair.Value.W), StringComparer.Ordinal);
            try
            {
                // Refresh, which couldn't open the file, has warned of it.
                if (!shared.Write(JsonSerializer.SerializeToUtf8Bytes(file, Json)))
                    return "Could not save the shape: the file is in use.";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                warn?.Invoke("Could not save hand shapes: " + e.Message);
                return "Could not save the shape: " + e.Message;
            }
        }
        shapes = changed;
        return null;
    }

    private static ImmutableDictionary<string, Quaternion>? Read(JsonElement value)
    {
        try
        {
            return value.Deserialize<Dictionary<string, Turn>>(Json)?.ToImmutableDictionary(pair => pair.Key, pair => new Quaternion(pair.Value.X, pair.Value.Y, pair.Value.Z, pair.Value.W));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Why a shape of this name and these turns can't be kept, or null; <paramref name="trimmed"/> is the name as kept.</summary>
    private static string? Check(string name, ImmutableDictionary<string, Quaternion> turns, out string trimmed)
    {
        var kept = trimmed = name.Trim();
        if (kept.Length == 0)
            return "Give the shape a name.";
        if (kept.Length > MotionEvaluator.MaxHandShapeName)
            return $"Shape names can be at most {MotionEvaluator.MaxHandShapeName} characters.";
        if (HandShapes.Order.Any(id => string.Equals(id, kept, StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(HandShapes.BuiltIn[id].Name, kept, StringComparison.OrdinalIgnoreCase)))
            return "A built-in shape already has that name.";
        if (turns.Count is 0 or > MotionEvaluator.MaxHandTurns || turns.Any(pair => string.IsNullOrEmpty(pair.Key) ||
                !float.IsFinite(pair.Value.LengthSquared()) || pair.Value.LengthSquared() < 1e-6f))
            return "The hand has no finger rotations to save.";
        return null;
    }
}
