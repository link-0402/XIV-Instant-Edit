using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Library;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Studio.Services.Check;

/// <summary>Item names for a model and IMC variant, for reports such as "variant 1: Birdsong Coat". Safe to call from a worker.</summary>
internal interface IItemVariants
{
    IReadOnlyList<string> Names(GameModelKind kind, ushort primaryId, ushort secondaryId, EquipSlot? slot, int variant);
}

/// <summary>
/// The player's collection as a check saw it: its name, and whether (and at what priority) the mod is on in it.
/// <paramref name="EnabledAnywhere"/>: whether any collection has it on, looked up when this one doesn't. Null where Penumbra didn't say.
/// </summary>
internal sealed record CollectionContext(string Name, bool? ModEnabled, int? Priority, string? Note, bool? EnabledAnywhere = null)
{
    /// <summary>Whether any of these collections has the mod on; false only when every one of them could be read (null: it couldn't).</summary>
    public static bool? Anywhere(IEnumerable<bool?> collections)
    {
        bool? any = false;
        foreach (var enabled in collections)
        {
            if (enabled == true)
                return true;
            if (enabled is null)
                any = null;
        }
        return any;
    }

    /// <summary>"My Collection, priority 3", for the summary and the copied report.</summary>
    public string Describe()
        => $"{Name}{(ModEnabled == false ? " (mod disabled)" : Priority is { } priority ? $", priority {priority}" : string.Empty)}";
}

/// <summary>
/// The player's Penumbra collection, for finding what other mods provide and which of this mod's
/// files another mod overrides. Captured on the framework thread before a check starts.
/// </summary>
internal interface ICollectionView
{
    CollectionContext Context { get; }

    /// <summary>For each game path, the file or game path the collection resolves it to, or null when nothing redirects it.</summary>
    IReadOnlyDictionary<string, string?> Resolve(IReadOnlyList<string> gamePaths);

    /// <summary>The mod folder a resolved file belongs to, or null when it is not inside Penumbra's mod folder.</summary>
    string? ModOf(string resolvedPath);
}

/// <summary>Everything a check reads, copied on the render thread so the check can run on a worker.</summary>
internal sealed record CheckInput
{
    public required string Folder { get; init; }

    /// <summary>A copy of the mod's meta.json; the check never writes it.</summary>
    public required PenumbraModMeta Meta { get; init; }

    /// <summary>meta.json's fingerprint when <see cref="Meta"/> was copied, so an edit made before the check runs makes its report stale.</summary>
    public MetaFingerprint? Fingerprint { get; init; }

    public required IVanillaFiles Game { get; init; }
    public IItemVariants? Items { get; init; }

    /// <summary>The player's race code (101 for c0101), for highlighting it.</summary>
    public ushort? PlayerRace { get; init; }

    public ICollectionView? Collection { get; init; }

    /// <summary>The check was to use the player's collection, so a report without one says why.</summary>
    public bool CollectionWanted { get; init; }

    /// <summary>Whether Penumbra could be asked for the player's collection at all.</summary>
    public bool PenumbraAvailable { get; init; } = true;

    /// <summary>The installed mods that share this mod's name or id, itself included, to find identical copies among (see <see cref="SimilarTo"/>).</summary>
    public IReadOnlyList<InstalledMod> Similar { get; init; } = Array.Empty<InstalledMod>();

    /// <summary>What the files of those mods hashed to before, so only changed ones are read again; null reads all of them.</summary>
    public FileHashes? Hashes { get; init; }

    /// <summary>The installed mods with the name or the id of the one in <paramref name="folder"/>, that one included; none when it isn't installed.</summary>
    public static IReadOnlyList<InstalledMod> SimilarTo(IReadOnlyList<InstalledMod> installed, string folder)
    {
        var own = installed.FirstOrDefault(mod => ModLibrary.IsModFolder(folder, Path.GetDirectoryName(mod.FullPath), mod.FolderName));
        return own is null
            ? Array.Empty<InstalledMod>()
            : installed.Where(mod => DuplicateModScan.NameKey(mod.Name) == DuplicateModScan.NameKey(own.Name) || mod.Id != Guid.Empty && mod.Id == own.Id).ToArray();
    }

    /// <summary>Files this plugin wrote into the mod (the sidecar's ledger), as comparison keys: never offered for deletion.</summary>
    public IReadOnlySet<string> LedgerRelKeys { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// The custom hair skeleton IDs other mods in the library use, each with those mods' folder names. Called on
    /// the worker, and only when the mod maps a custom hair skeleton.
    /// </summary>
    public Func<IReadOnlyDictionary<int, IReadOnlyList<string>>>? HairSkeletonUsers { get; init; }

    /// <summary>The same input, checked against a collection; null when it was asked for but there is none.</summary>
    public CheckInput WithCollection(ICollectionView? collection) => this with { Collection = collection, CollectionWanted = true };

    public static CheckInput From(ModProject project, IVanillaFiles game, IItemVariants? items, ushort? player, ICollectionView? collection,
        Func<IReadOnlyDictionary<int, IReadOnlyList<string>>>? hairSkeletonUsers = null)
    {
        // An open mod is read again when meta.json changes, which its split files and a damaged one put right don't do.
        if (project.Meta.WasLegacy || project.Meta.UnreadableFiles.Count > 0)
            project.RefreshFromDisk(force: true);
        var ledger = UnusedFiles.LedgerKeys(project.Sidecar.Ledger.Files);
        return new CheckInput
        {
            Folder        = project.FolderPath,
            Meta          = project.Meta.Clone(),
            Fingerprint   = MetaFingerprint.Of(project.FolderPath),
            Game          = game,
            Items         = items,
            PlayerRace    = player,
            Collection    = collection,
            LedgerRelKeys = ledger,
            HairSkeletonUsers = hairSkeletonUsers,
        };
    }

    /// <summary>A check of a mod folder as it is on disk (tests, and the parity harness).</summary>
    public static CheckInput ForFolder(string folder, IVanillaFiles game, IItemVariants? items = null, ushort? player = null,
        ICollectionView? collection = null, Func<IReadOnlyDictionary<int, IReadOnlyList<string>>>? hairSkeletonUsers = null)
        => new()
        {
            Folder      = folder,
            Fingerprint = MetaFingerprint.Of(folder),
            Meta        = PenumbraModMeta.Load(folder),
            Game       = game,
            Items      = items,
            PlayerRace = player,
            Collection = collection,
            HairSkeletonUsers = hairSkeletonUsers,
        };
}
