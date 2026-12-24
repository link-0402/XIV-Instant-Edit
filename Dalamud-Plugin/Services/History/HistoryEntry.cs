using System.Text.Json.Serialization;

namespace InstantEdit.Services.History;

/// <summary>The feature whose write a history entry records.</summary>
internal enum HistorySource
{
    TextureSession, TextureCopy, TextureVariant, Compression, Refit, Material, NeckSeam, SkinSeam, FaceAsymmetry, Heels,
    Animation, AnimationBatch, ModelImport, RaceExport, SizesExport, ModBrowser, ImportedBackup, SoundLibrary, Physics, BodyParts,
}

/// <summary>The group a history entry is listed under.</summary>
internal enum HistoryKind { Textures, Materials, Animations, Models, Fixes }

internal enum HistoryState { Done, Undone }

/// <summary>One mod file a history entry changed.</summary>
internal sealed record HistoryFile
{
    public string ModDirectory { get; init; } = string.Empty;
    public string ModName { get; init; } = string.Empty;
    /// <summary>The folder that holds the mod's folder (Penumbra's mod folder).</summary>
    public string ModRoot { get; init; } = string.Empty;
    /// <summary>Where the after-state lives, relative to the mod's folder.</summary>
    public string RelativePath { get; init; } = string.Empty;
    /// <summary>Where the file was before, for a move.</summary>
    public string? PreviousRelativePath { get; init; }
    public string GamePath { get; init; } = string.Empty;
    public Guid? ModStableId { get; init; }
    public string BeforeHash { get; init; } = string.Empty;
    /// <summary>Empty when the file is absent after the save, on an imported entry too.</summary>
    public string AfterHash { get; init; } = string.Empty;
    /// <summary>The backup's target in a <see cref="ModelBackupStore"/>.</summary>
    public string BackupTargetId { get; init; } = string.Empty;
    public string BackupName { get; init; } = string.Empty;
    /// <summary>A full path, for stores keyed by content (compression).</summary>
    public string BackupPath { get; init; } = string.Empty;
    /// <summary>When an undo took this copy, for an entry's <see cref="HistoryEntry.Kept"/> copies; null for any other file.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? KeptAt { get; init; }

    [JsonIgnore]
    public string FullPath => Path.Combine(ModRoot, ModDirectory, RelativePath.Replace('/', Path.DirectorySeparatorChar));
}

/// <summary>One save of a texture row.</summary>
internal sealed record HistorySave
{
    public DateTimeOffset At { get; init; }
    public string BeforeHash { get; init; } = string.Empty;
    public string AfterHash { get; init; } = string.Empty;
    public string BackupTargetId { get; init; } = string.Empty;
    public string BackupName { get; init; } = string.Empty;
    public bool Replaced { get; init; }
}

/// <summary>One write to mod files that the history lists and can undo.</summary>
internal sealed class HistoryEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public HistorySource Source { get; set; }
    public string Label { get; set; } = string.Empty;
    public string ModDirectory { get; set; } = string.Empty;
    public string ModName { get; set; } = string.Empty;
    public DateTimeOffset At { get; set; }
    public DateTimeOffset LastAt { get; set; }
    public List<HistoryFile> Files { get; set; } = [];
    public List<HistorySave> Saves { get; set; } = [];
    /// <summary>
    /// The feature's own id: journal, batch, session (plus "/variant"), Mod Browser entry, compression run or refit time; for a physics save,
    /// the edit its undo takes back, as JSON; for added body parts, their on/off options, as JSON.
    /// </summary>
    public string Record { get; set; } = string.Empty;
    public HistoryState State { get; set; }
    public DateTimeOffset? UndoneAt { get; set; }
    public bool Imported { get; set; }
    /// <summary>Copies taken before an undo overwrote a file changed since.</summary>
    public List<HistoryFile> Kept { get; set; } = [];

    /// <summary>A copy with its own lists (the files and saves are immutable records).</summary>
    public HistoryEntry Copy()
    {
        var copy = (HistoryEntry)MemberwiseClone();
        copy.Files = [.. Files];
        copy.Saves = [.. Saves];
        copy.Kept = [.. Kept];
        return copy;
    }

    public static HistoryKind KindOf(HistorySource source, string firstFileExtension) => source switch
    {
        HistorySource.TextureSession or HistorySource.TextureCopy or HistorySource.TextureVariant => HistoryKind.Textures,
        HistorySource.Material => HistoryKind.Materials,
        HistorySource.Animation or HistorySource.AnimationBatch or HistorySource.SoundLibrary => HistoryKind.Animations,
        HistorySource.ModelImport or HistorySource.RaceExport or HistorySource.SizesExport => HistoryKind.Models,
        HistorySource.ImportedBackup => firstFileExtension.ToLowerInvariant() switch
        {
            ".tex" => HistoryKind.Textures,
            ".mtrl" => HistoryKind.Materials,
            ".mdl" => HistoryKind.Models,
            _ => HistoryKind.Fixes,
        },
        _ => HistoryKind.Fixes,
    };
}

internal sealed class HistoryJournal
{
    public int Version { get; set; } = 1;
    public bool ImportedOldStores { get; set; }
    public List<HistoryEntry> Entries { get; set; } = [];
}
