using System.Text.Json.Serialization;
using Penumbra.Api.Enums;

namespace InstantEdit.Models;

/// <param name="JobId">The Substance Painter project this texture belongs to; its vanilla textures share one new mod.</param>
/// <param name="CollectionObjectIndex">
/// For a vanilla texture edited without an actor (from Game Files): the object whose collection
/// gets the new mod. The session keeps no actor, so the texture needn't be one the object renders.
/// </param>
/// <param name="Copy">
/// Set to edit a copy of the texture that only this material uses: the session's first save writes the
/// copy into the material's mod under a new game path and points the material at it.
/// </param>
public sealed record TextureEditRequest(string GamePath, string ActualPath, string ModDirectory,
    string ModRoot, string RelativePath, int? ObjectIndex, long ActorAddress, string NewModName = "", Guid? JobId = null,
    int? CollectionObjectIndex = null, TextureCopyMaterial? Copy = null);

/// <summary>The material a texture copy is made for, as the mod file the actor draws it from.</summary>
public sealed record TextureCopyMaterial(string GamePath, string ModDirectory, string ModRoot, string RelativePath);

/// <summary>
/// A texture copy that the session's first save makes. Until then the session already carries the copy's
/// game path and mod file; this keeps the texture it was copied from and the material that will use it.
/// </summary>
public sealed record TextureCopyPlan
{
    /// <summary>The texture's game path as the actor requested it before the copy.</summary>
    public string SourceGamePath { get; init; } = "";
    /// <summary>The copied texture's file: a mod file on disk, or a game path for a game texture.</summary>
    public string SourceFile { get; init; } = "";
    public string MaterialGamePath { get; init; } = "";
    public string MaterialRelativePath { get; init; } = "";
    /// <summary>
    /// The material file's hash when the session opened. Not checked any more: the first save only needs the
    /// material to still name <see cref="MaterialTexture"/>, so a second copy from one material can be saved too.
    /// </summary>
    public string MaterialHash { get; init; } = "";
    /// <summary>The texture path the material names, and the one it names after the copy.</summary>
    public string MaterialTexture { get; init; } = "";
    public string CopyTexture { get; init; } = "";
    /// <summary>The game paths the copy is mapped to: the material's new path, and its DirectX 11 form when the material asks for it.</summary>
    public List<string> CopyGamePaths { get; init; } = [];
}

public sealed record TextureEditSession
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string CacheRoot { get; init; } = "";
    public string GamePath { get; init; } = "";
    public string ResolvedGamePath { get; init; } = "";
    public string ModDirectory { get; set; } = "";
    public string ModRoot { get; set; } = "";
    public string RelativePath { get; set; } = "";
    /// <summary>
    /// The game paths the mod maps to the destination file, hashed. A save stops with a conflict
    /// when they change; the rest of the mod's metadata may change freely.
    /// </summary>
    public string MappingFingerprint { get; set; } = "";
    public string NewModName { get; init; } = "";
    /// <summary>
    /// The Substance Painter project that opened this session. Its vanilla sessions share one new mod,
    /// whose Penumbra identifier is this id; the first commit creates it and later ones add their file.
    /// </summary>
    public Guid? JobId { get; init; }
    public bool NeedsMod { get; set; }
    public bool SetupPending { get; set; }
    public int? ObjectIndex { get; init; }
    public long ActorAddress { get; init; }
    public ulong ActorId { get; init; }
    public string ActorName { get; init; } = "";
    public Guid? CollectionId { get; init; }
    public string CollectionName { get; init; } = "";
    /// <summary>Format captured when the session opened; recompressed saves keep it.</summary>
    public uint Format { get; init; }
    /// <summary>Format of the texture currently committed to the destination.</summary>
    public uint SavedFormat { get; set; }
    /// <summary>Dimensions of the texture currently committed to the destination.</summary>
    public int Width { get; set; }
    public int Height { get; set; }
    public bool MipMaps { get; set; }
    public string LastCommittedHash { get; set; } = "";
    public string PixelHash { get; set; } = "";
    public string WorkingHash { get; set; } = "";
    /// <summary>
    /// Set by a Restore, which keeps the working TGA: the destination holds an earlier file, while <see cref="PixelHash"/> and
    /// <see cref="WorkingHash"/> still describe the save it replaced, so that image counts as a change again. The value is the
    /// working TGA's write time then: Resume leaves the TGA alone, and a later save of it goes through even unedited. Null otherwise.
    /// </summary>
    public long? RestoredWorkingWrite { get; set; }
    public bool Paused { get; set; }
    public bool Conflict { get; set; }
    /// <summary>The last save could not go through yet and is tried again; Status says why.</summary>
    [JsonIgnore]
    public bool Waiting { get; set; }
    public string Status { get; set; } = "Watching for saves";
    public string LastBackup { get; set; } = "";
    public DateTimeOffset? LastSaved { get; set; }
    /// <summary>
    /// The texture's earlier saves that Restore offers besides the captured original, newest first. Each
    /// commit swaps in a new list, so the UI can read it while a save runs.
    /// </summary>
    public List<TextureVersion> Versions { get; set; } = [];
    /// <summary>The destination holds the file a reconnect took as it was, not a save of this session.</summary>
    public bool ExternalBaseline { get; set; }
    /// <summary>
    /// The session took one of the plugin's own writes as its last save while in conflict, and the check that ends the conflict
    /// had to wait (for Penumbra, say). It is tried again later, after a restart too.
    /// </summary>
    public bool OwnWriteRebaseOwed { get; set; }
    /// <summary>The Single group holding this texture's variants, once the first variant is saved.</summary>
    public Guid? VariantGroupId { get; set; }
    /// <summary>The group's option that maps nothing, so the edited texture itself shows.</summary>
    public Guid? OriginalOptionId { get; set; }
    public List<TextureVariant> Variants { get; set; } = [];
    /// <summary>The image last dropped over this texture, kept until it is undone.</summary>
    public TextureReplacement? Replacement { get; set; }
    /// <summary>The copy the first save makes, while that save is pending; null for every other session.</summary>
    public TextureCopyPlan? PendingCopy { get; set; }
    public string Directory => Path.Combine(CacheRoot, "texture-edits", Id.ToString("N"));
    public string WorkingFile => Path.Combine(Directory, Path.ChangeExtension(Path.GetFileName(GamePath), ".tga"));
    public string TargetFile => Path.Combine(ModRoot, RelativePath.Replace('/', Path.DirectorySeparatorChar));
    public string VariantWorkingFile(TextureVariant variant) => Path.Combine(Directory, variant.Name + ".tga");
    public string VariantTargetFile(TextureVariant variant) => Path.Combine(ModRoot, variant.RelativePath.Replace('/', Path.DirectorySeparatorChar));
}

/// <summary>
/// A TGA saved beside the working image under another name. It is committed to its own TEX in the
/// mod and published as an option, named after the file, that maps the session's game path to it (in the group of the
/// texture's own option: every game path that option maps).
/// </summary>
public sealed record TextureVariant
{
    /// <summary>The TGA file name without extension, which is also the Penumbra option name.</summary>
    public string Name { get; init; } = "";
    public string RelativePath { get; set; } = "";
    public Guid? OptionId { get; set; }
    public string LastCommittedHash { get; set; } = "";
    public string PixelHash { get; set; } = "";
    public string WorkingHash { get; set; } = "";
    public uint SavedFormat { get; set; }
    public string Status { get; set; } = "";
    public DateTimeOffset? LastSaved { get; set; }
    /// <summary>The file holds what the plugin's own tools or a reconnect left, not a save of this session.</summary>
    public bool ExternalBaseline { get; set; }
}

/// <summary>
/// An earlier save of a session's texture: the managed backup the next commit took of the file it replaced.
/// </summary>
public sealed record TextureVersion
{
    public string Backup { get; init; } = "";
    /// <summary>When the session saved it; null for a file a reconnect took as it was.</summary>
    public DateTimeOffset? Saved { get; init; }
    /// <summary>When the next commit replaced it.</summary>
    public DateTimeOffset Replaced { get; init; }
}

/// <summary>
/// An image file dropped over a texture in On Screen, or a resize or dummy from its menu. Undo puts back
/// what it replaced while the destination still holds what the drop committed (<see cref="Hash"/>); any later save ends that.
/// </summary>
public sealed record TextureReplacement
{
    /// <summary>The dropped file's name, or what replaced the texture ("a white dummy").</summary>
    public string File { get; init; } = "";
    /// <summary>The backup of the texture the drop replaced; empty when the drop created the mod, so the captured original was there.</summary>
    public string Backup { get; init; } = "";
    public string Hash { get; init; } = "";
    public DateTimeOffset At { get; init; }
}

internal sealed record TextureSource(byte[] Bytes, TextureEditSession Session);
/// <param name="CopyBackup">For a save that made the session's copy: the backup of the material it pointed at the copy.</param>
/// <param name="CopyMaterialRelativePath">That material's mod file, and its hashes before and after the copy.</param>
internal sealed record TextureCommit(string Hash, string Backup, string Message, string CopyBackup = "", string CopyMaterialRelativePath = "",
    string CopyBeforeHash = "", string CopyAfterHash = "");
/// <summary>The destination as it is now, which a conflicted session takes as its last save when it reconnects.</summary>
/// <param name="VariantHashes">The hash of each variant's file by variant name; a variant whose file is gone is left out.</param>
internal sealed record TextureRebase(string Hash, string MappingFingerprint, uint Format, int Width, int Height,
    IReadOnlyDictionary<string, string> VariantHashes);
/// <param name="ShowOption">The variant-group option to select in the session's collection, if any.</param>
internal sealed record TextureRefresh(TextureEditSession Session, Guid? ShowOption);

/// <summary>
/// A texture Substance Painter exported for a session: a 32-bit TGA, or null to go back to the captured original.
/// <paramref name="DroppedFile"/> names the image file instead when the TGA is one dropped over the texture.
/// </summary>
internal sealed record ExternalTextureSave(Guid SessionId, byte[]? Tga, string? DroppedFile = null);

internal enum ExternalTextureOutcome { Applied, Unchanged, Restored, Failed }

internal sealed record ExternalTextureResult(Guid SessionId, ExternalTextureOutcome Outcome, string Message);
internal sealed record TextureVariantCommit(string Hash, string Backup, string RelativePath,
    Guid GroupId, Guid OriginalOptionId, Guid OptionId, string MappingFingerprint);

internal interface ITextureEditBackend
{
    Task<TextureSource> CaptureAsync(TextureEditRequest request, CancellationToken token);
    /// <summary>
    /// Checks, before an image is encoded, that a save can go through now. Throws a
    /// <c>TextureConflictException</c> when it never will, and a <c>TextureWaitException</c> when it can later.
    /// </summary>
    Task CheckAsync(TextureEditSession session, CancellationToken token);
    /// <summary>Validates a conflicted session's destination again and reads it as it is now.</summary>
    Task<TextureRebase> RebaseAsync(TextureEditSession session, CancellationToken token);
    Task ConvertAsync(string input, string output, TextureType format, bool mipMaps);
    Task<TextureCommit> CommitAsync(TextureEditSession session, byte[] tex, Func<bool> stillCurrent, CancellationToken token);
    /// <summary>Writes a variant TEX into the session's existing mod and maps it in the session's variant group.</summary>
    Task<TextureVariantCommit> CommitVariantAsync(TextureEditSession session, TextureVariant variant, byte[] tex,
        Func<bool> stillCurrent, CancellationToken token);
    /// <summary>
    /// Reloads each affected mod once, applies collection setup and option selections, then redraws
    /// every captured actor and the player's entities once.
    /// </summary>
    Task<string> RefreshAsync(IReadOnlyList<TextureRefresh> items, CancellationToken token);
}
