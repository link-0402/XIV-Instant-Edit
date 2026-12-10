using System.Collections.Immutable;
using System.Text.Json;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// Bone layers saved by name to load onto any clip later: as they were on a clip <paramref name="Length"/> frames long, in the workspace
/// of partner preset <paramref name="Workspace"/> (null for yours).
/// </summary>
internal sealed record LayerPreset(string Name, int Length, Guid? Workspace, ImmutableArray<MotionLayer> Layers, DateTime SavedUtc)
{
    public ImmutableArray<MotionLayer> Layers { get; init; } = Layers.IsDefault ? [] : Layers;
}

/// <summary>A saved preset as the menus list it: its name and how many layers it holds.</summary>
internal readonly record struct LayerPresetEntry(string Name, int Layers);

/// <summary>
/// The layer presets the user saved, one JSON file each in a folder of the config folder. A file is named after its preset, the name
/// kept inside it; names match ignoring case. The folder is read on first use. A file that can't be read is left out with a warning,
/// and so is a layer in it of a kind this version doesn't know. Used on the UI thread only.
/// </summary>
internal sealed class LayerPresetLibrary
{
    /// <summary>The file version this build writes and reads.</summary>
    public const int Format = 1;
    /// <summary>The longest name a preset keeps.</summary>
    public const int MaxName = 60;
    // A copy motion layer carries its donor's tracks: the autosave's own cap.
    private const long MaxBytes = 512L * 1024 * 1024;
    // As the Timeline's autosave and edit records, unindented as the records for those tracks.
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    // Windows keeps these names for devices, with any extension.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private sealed record Stored(int Format, string Name, DateTime SavedUtc, int Length, Guid? Workspace, ImmutableArray<MotionLayer> Layers);

    // Each layer read on its own, so one that doesn't read leaves the others.
    private sealed record StoredRead(int Format, string? Name, DateTime SavedUtc, int Length, Guid? Workspace, JsonElement[]? Layers);

    private readonly string? folder;
    private readonly Action<string>? warn;
    // By name, case ignored: each preset and its file. Null until first read.
    private Dictionary<string, (LayerPreset Preset, string? Path)>? presets;
    private IReadOnlyList<LayerPresetEntry>? listed;

    /// <param name="folder">Where the presets are kept; null keeps them in memory only.</param>
    public LayerPresetLibrary(string? folder, Action<string>? warn = null)
    {
        this.folder = folder;
        this.warn = warn;
    }

    /// <summary>The saved presets, sorted by name ignoring case.</summary>
    public IReadOnlyList<LayerPresetEntry> List =>
        listed ??= [.. Loaded().Values.Select(item => new LayerPresetEntry(item.Preset.Name, item.Preset.Layers.Length)).OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>The preset called <paramref name="name"/> (case ignored), or null when there is none.</summary>
    public LayerPreset? Get(string name) => Loaded().TryGetValue(name.Trim(), out var item) ? item.Preset : null;

    /// <summary>Whether a preset is called <paramref name="name"/> (case ignored).</summary>
    public bool Contains(string name) => Loaded().ContainsKey(name.Trim());

    /// <summary>
    /// Keeps <paramref name="preset"/> under its name, trimmed; one of that name (case ignored) is replaced only with <paramref name="replace"/>.
    /// False, with a message for the user, when it can't be kept.
    /// </summary>
    public bool Save(LayerPreset preset, bool replace, out string? error)
    {
        var name = preset.Name.Trim();
        error = name.Length == 0 ? "Give the preset a name."
            : name.Length > MaxName ? $"Preset names can be at most {MaxName} characters."
            // ImGui hides what follows ## in a menu label.
            : name.Contains("##", StringComparison.Ordinal) ? "Preset names can't contain ##."
            : preset.Layers.IsEmpty ? "No layers to save."
            : !replace && Contains(name) ? "A preset with this name exists."
            : null;
        // What wouldn't read back after a restart isn't saved.
        if (error == null && !Readable(preset.Length, preset.Layers.Length))
            error = "These layers can't be saved.";
        foreach (var layer in preset.Layers)
            if (error == null && Unreadable(layer) is { } why)
                error = why;
        if (error != null)
            return false;
        var all = Loaded();
        var kept = preset with { Name = name };
        string? path = null;
        if (folder != null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Stored(Format, name, kept.SavedUtc, kept.Length, kept.Workspace, kept.Layers), Json);
            if (bytes.LongLength > MaxBytes)
            {
                error = "This preset is too large to save.";
                return false;
            }
            path = all.TryGetValue(name, out var old) && old.Path != null ? old.Path : FreePath(name);
            try
            {
                Directory.CreateDirectory(folder);
                AnimationJournalStore.WriteAtomic(path, bytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                error = "Could not save the preset: " + e.Message;
                return false;
            }
        }
        // Removed first so the name takes the new case.
        all.Remove(name);
        all[name] = (kept, path);
        listed = null;
        return true;
    }

    /// <summary>Removes the preset called <paramref name="name"/> (case ignored) and its file; false when there was none or its file stays.</summary>
    public bool Delete(string name)
    {
        var all = Loaded();
        if (!all.TryGetValue(name.Trim(), out var item))
            return false;
        if (item.Path != null)
        {
            try { File.Delete(item.Path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                warn?.Invoke($"Could not delete the layer preset {item.Preset.Name}: {e.Message}");
                return false;
            }
        }
        all.Remove(name.Trim());
        listed = null;
        return true;
    }

    /// <summary><paramref name="name"/> as a file name without its extension: characters a file name can't hold become '_', a device name gets one in front.</summary>
    internal static string FileStem(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var stem = new string([.. name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c)]).Trim().TrimEnd('.', ' ');
        if (stem.Length == 0)
            return "preset";
        return Reserved.Contains(stem.Split('.')[0].TrimEnd(' ')) ? "_" + stem : stem;
    }

    /// <summary>A file for a new preset called <paramref name="name"/>: its stem, numbered when another preset or file has it.</summary>
    private string FreePath(string name)
    {
        var used = presets!.Values.Select(item => item.Path).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stem = FileStem(name);
        var path = Path.Combine(folder!, stem + ".json");
        for (var n = 2; used.Contains(path) || File.Exists(path); n++)
            path = Path.Combine(folder!, $"{stem} ({n}).json");
        return path;
    }

    private Dictionary<string, (LayerPreset Preset, string? Path)> Loaded()
    {
        if (presets != null)
            return presets;
        presets = new(StringComparer.OrdinalIgnoreCase);
        if (folder == null || !Directory.Exists(folder))
            return presets;
        string[] files;
        try { files = [.. Directory.EnumerateFiles(folder, "*.json").Where(file => file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase)]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            warn?.Invoke("Could not read the layer presets: " + e.Message);
            return presets;
        }
        foreach (var file in files)
        {
            var preset = Read(file, out var dropped, out var why);
            if (preset == null)
                warn?.Invoke($"Skipped the layer preset file {Path.GetFileName(file)}: {why}");
            else if (presets.ContainsKey(preset.Name))
                warn?.Invoke($"Skipped the layer preset file {Path.GetFileName(file)}: another file has the name {preset.Name}.");
            else
            {
                if (dropped > 0)
                    warn?.Invoke($"Left out {dropped} unreadable layer(s) of the layer preset {preset.Name}.");
                presets[preset.Name] = (preset, file);
            }
        }
        return presets;
    }

    private static LayerPreset? Read(string path, out int dropped, out string? why)
    {
        dropped = 0;
        try
        {
            if (new FileInfo(path).Length > MaxBytes)
            {
                why = "it is over 512 MiB.";
                return null;
            }
            var read = JsonSerializer.Deserialize<StoredRead>(File.ReadAllBytes(path), Json);
            var name = read?.Name?.Trim();
            if (read is not { Format: Format, Layers: { } elements } || string.IsNullOrEmpty(name) || name.Length > MaxName || !Readable(read.Length, elements.Length))
            {
                why = "it isn't a layer preset this version can read.";
                return null;
            }
            var layers = ImmutableArray.CreateBuilder<MotionLayer>(elements.Length);
            foreach (var element in elements)
                if (Layer(element) is { } layer)
                    layers.Add(layer);
                else
                    dropped++;
            if (layers.Count == 0)
            {
                why = "none of its layers can be read.";
                return null;
            }
            why = null;
            return new LayerPreset(name, read.Length, read.Workspace, layers.ToImmutable(), read.SavedUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            why = e.Message;
            return null;
        }
    }

    /// <summary>Whether a preset of a clip <paramref name="length"/> frames long with <paramref name="layers"/> layers can be kept and read.</summary>
    private static bool Readable(int length, int layers) =>
        length is >= TimelineDocument.MinLength and <= TimelineDocument.MaxFrames && layers <= MotionEvaluator.MaxLayers;

    /// <summary>Why <paramref name="layer"/> can't be kept and read back: of a kind this version doesn't know or a removed one, or not valid. Null when it can.</summary>
    private static string? Unreadable(MotionLayer layer)
    {
        if (layer == null || !Enum.IsDefined(layer.Kind) || MotionLayerKinds.IsRemoved(layer.Kind))
            return "A bone layer can't be read.";
        try
        {
            MotionEvaluator.Validate(layer);
            return null;
        }
        catch (InvalidDataException e)
        {
            return e.Message;
        }
    }

    /// <summary>One stored layer, or null when it doesn't read or can't be kept (<see cref="Unreadable"/>).</summary>
    private static MotionLayer? Layer(JsonElement element)
    {
        try
        {
            return element.Deserialize<MotionLayer>(Json) is { } layer && Unreadable(layer) == null ? layer : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }
}
