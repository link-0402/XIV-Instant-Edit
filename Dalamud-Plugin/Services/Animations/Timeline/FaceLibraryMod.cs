using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// The marker an Instant Edit expression library keeps in its mod root: its name and the pack it plays as.
/// <paramref name="Automatic"/> marks the one timeline saves copy faces from several sets into (<see cref="FaceLibraryMod.AutoLibraryName"/>).
/// </summary>
internal sealed record FaceLibraryMarker(int Version, string Name, string Pack, bool Automatic = false)
{
    /// <summary>The lips made from sounds the library holds, which sound made each, so a reopened timeline links them again; null for none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<GeneratedLip>? GeneratedLips { get; init; }

    // By value: a marker read twice holds two arrays of the same records, and a save checks the library is still the one it read.
    public bool Equals(FaceLibraryMarker? other) =>
        other is not null && Version == other.Version && Name == other.Name && Pack == other.Pack && Automatic == other.Automatic &&
        (GeneratedLips ?? []).SequenceEqual(other.GeneratedLips ?? []);

    public override int GetHashCode() => HashCode.Combine(Version, Name, Pack, Automatic, GeneratedLips?.Length ?? 0);
}

/// <summary>
/// Lips made from a sound, as a library records them: the clip's <paramref name="Name"/>, the sound file the saved timeline plays
/// (<paramref name="SoundPath"/>), its sound entry and pin, a hash of the audio and the Mouth open they were made with.
/// <paramref name="Weights"/> are the lips' weight points as text (<c>LipWeights.Encode</c>); null for none, as in records written before them.
/// </summary>
internal sealed record GeneratedLip(string Name, string SoundPath, int SoundEntry, string? Pin, string AudioHash, float MouthOpen, string? Weights = null);

/// <summary>
/// The expression library timeline saves copy faces from several sets into (Settings): the default when
/// <see cref="ModDirectory"/> is empty, else one of your libraries, or with <see cref="New"/> one the next such save makes.
/// </summary>
public sealed class ExpressionLibrarySetting
{
    /// <summary>The library's mod folder; a new library's folder is its name.</summary>
    public string ModDirectory { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The next save that mixes sets makes it when it isn't installed.</summary>
    public bool New { get; set; }
}

/// <summary>
/// The rules for the expression libraries Instant Edit makes: the marker that tells them apart from other mods,
/// the pack a library name plays as, and the names of the faces saved into one.
/// </summary>
internal static class FaceLibraryMod
{
    public const string MarkerFile = "instant-edit-expressions.json";
    public const int Version = 1;

    /// <summary>The library a timeline save makes, or adds to, for faces from several sets.</summary>
    public const string AutoLibraryName = "Instant Edit Expressions";
    private const long MaxMarkerBytes = 64 * 1024;
    // A PAP entry's name field is 32 bytes with its terminator.
    private const int MaxMotionBytes = 31;
    private const string FacePrefix = "cfxf_";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Reads the marker in <paramref name="modRoot"/>; false when there is none or it isn't a valid one.</summary>
    public static bool TryRead(string modRoot, out FaceLibraryMarker marker)
    {
        marker = null!;
        try
        {
            var path = Path.Combine(modRoot, MarkerFile);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxMarkerBytes) return false;
            if (JsonSerializer.Deserialize<FaceLibraryMarker>(File.ReadAllText(path), Json) is not { Version: Version } read ||
                string.IsNullOrWhiteSpace(read.Name) || read.Pack is null || Clean(read.Pack) != read.Pack || !TmbFile.IsSafePackName(read.Pack))
                return false;
            marker = read;
            return true;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether the mod in <paramref name="modRoot"/> (null: none) is an Instant Edit library that plays as <paramref name="pack"/>, by its marker.</summary>
    public static bool PlaysAs(string? modRoot, string pack) =>
        !string.IsNullOrEmpty(modRoot) && TryRead(modRoot, out var marker) && string.Equals(marker.Pack, pack, StringComparison.OrdinalIgnoreCase);

    public static string Serialize(FaceLibraryMarker marker) => JsonSerializer.Serialize(marker, Json);

    // Well under MaxMarkerBytes, which a marker must fit to be read at all.
    private const int MaxLipRecordBytes = 48 * 1024;

    /// <summary>
    /// <paramref name="marker"/> with <paramref name="records"/> added to its generated lips, each record once, the newest last. The
    /// oldest go first while the marker would outgrow what <see cref="TryRead"/> reads: a lost record only stops that lip linking again.
    /// </summary>
    public static FaceLibraryMarker WithLips(FaceLibraryMarker marker, IEnumerable<GeneratedLip> records)
    {
        var added = records.ToList();
        var kept = (marker.GeneratedLips ?? []).Where(r => !added.Contains(r)).Concat(added.Distinct()).ToList();
        var result = marker with { GeneratedLips = [.. kept] };
        while (kept.Count > 0 && Encoding.UTF8.GetByteCount(Serialize(result)) > MaxLipRecordBytes)
        {
            kept.RemoveRange(0, Math.Max(1, kept.Count / 8));
            result = marker with { GeneratedLips = [.. kept] };
        }
        return result;
    }

    /// <summary>
    /// Adds <paramref name="records"/> to the marker of the library in <paramref name="root"/> (<see cref="WithLips"/>). While another program
    /// holds the marker open (a search indexer or a virus scan reads it for a moment) its replace fails: it is tried again after each of
    /// <paramref name="waits"/>. True when the marker holds the records; false when it isn't a library's or stayed held, left as it was.
    /// </summary>
    public static async Task<bool> AddLipsAsync(string root, IReadOnlyCollection<GeneratedLip> records, IReadOnlyList<TimeSpan> waits)
    {
        if (!TryRead(root, out var marker))
            return false;
        var next = WithLips(marker, records);
        if (next == marker)
            return true;
        var bytes = Encoding.UTF8.GetBytes(Serialize(next));
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                AnimationJournalStore.WriteAtomic(Path.Combine(root, MarkerFile), bytes);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= waits.Count)
                    return false;
            }
            await Task.Delay(waits[attempt]).ConfigureAwait(false);
        }
    }

    /// <summary>The name texts give the library <paramref name="setting"/> chooses for faces from several sets.</summary>
    public static string LibraryName(ExpressionLibrarySetting? setting) =>
        setting is not { ModDirectory.Length: > 0 } chosen ? AutoLibraryName : chosen.Name.Length > 0 ? chosen.Name : chosen.ModDirectory;

    /// <summary>The pack a library named <paramref name="libraryName"/> plays as, or null when the name has nothing usable.</summary>
    public static string? PackName(string libraryName) => Clean(libraryName) is { Length: > 0 } pack && TmbFile.IsSafePackName(pack) ? pack : null;

    /// <summary>
    /// Why a new library can't use <paramref name="pack"/>, or null: the game has it in some race's face folder
    /// (<paramref name="gamePackAnywhere"/>) or an installed library uses it.
    /// </summary>
    public static string? PackProblem(string pack, Func<string, bool> gamePackAnywhere, IEnumerable<string> installedPacks)
    {
        if (PackName(pack) != pack) return "Use letters or numbers in the name.";
        if (gamePackAnywhere(pack)) return "The game already uses that name.";
        if (installedPacks.Contains(pack, StringComparer.OrdinalIgnoreCase)) return "An installed expression set already uses that name.";
        return null;
    }

    /// <summary>The face motion for <paramref name="stem"/> (cfxf_ and the stem cleaned like a pack), or null when too long or empty.</summary>
    public static string? FaceName(string stem) =>
        Clean(stem) is { Length: > 0 } clean && FacePrefix.Length + clean.Length <= MaxMotionBytes ? FacePrefix + clean : null;

    /// <summary>
    /// Why a face can't be saved as <paramref name="motion"/>, or null. The game having that face for the folder
    /// (<paramref name="gameHasForFolder"/>) refuses it, except for faces copied in from other sets.
    /// </summary>
    public static string? FaceNameProblem(string motion, Func<string, bool> gameHasForFolder, bool copy)
    {
        if (copy) return null;
        if (!motion.StartsWith(FacePrefix, StringComparison.Ordinal) || FaceName(motion[FacePrefix.Length..]) != motion) return "Use letters or numbers in the name.";
        if (gameHasForFolder(motion)) return "The game already has a face with that name.";
        return null;
    }

    /// <summary>
    /// <paramref name="motion"/> when it isn't taken, otherwise the first free name_2, name_3, and so on, with the
    /// name shortened (never its cfxf_, cfxb_ or cfxl_ prefix) so it stays within 31 bytes.
    /// </summary>
    public static string FreeName(string motion, IReadOnlySet<string> taken)
    {
        if (!taken.Contains(motion)) return motion;
        var prefix = motion.StartsWith("cfx", StringComparison.Ordinal) && motion.Length > 5 && motion[4] == '_' ? motion[..5] : "";
        for (var n = 2; ; n++)
        {
            var suffix = "_" + n;
            var stem = motion[prefix.Length..];
            while (stem.Length > 0 && Encoding.UTF8.GetByteCount(prefix + stem + suffix) > MaxMotionBytes)
                stem = stem[..(char.IsLowSurrogate(stem[^1]) && stem.Length > 1 ? ^2 : ^1)];
            var name = prefix + stem + suffix;
            if (!taken.Contains(name)) return name;
        }
    }

    // Lowercase a-z, 0-9 and _; every other run of characters becomes one _, and none are left at the ends.
    private static string Clean(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') result.Append(c);
            else if (result.Length > 0 && result[^1] != '_') result.Append('_');
        }
        return result.ToString().TrimEnd('_');
    }
}
