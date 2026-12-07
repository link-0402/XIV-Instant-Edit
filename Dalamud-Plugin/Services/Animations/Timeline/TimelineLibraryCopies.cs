using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Audio;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// A library sound or effect a save copies into the animation's mod: its game path and kind, and the library it comes from (a mod
/// folder) and its name for messages. <paramref name="Import"/> is set for a session import a save already wrote into that library, read
/// from its own bytes; otherwise <paramref name="Root"/> and <paramref name="FullPath"/> are the library's folder and its file there.
/// </summary>
internal sealed record LibrarySource(string GamePath, TimelineAddKind Kind, string Library, string Name, string? Root, string? FullPath, TimelineImport? Import);

/// <summary>
/// Copies of the library sounds and effects a save's events play as they are, so the saved mod plays them without the library:
/// which files, read at content-named paths in the animation's mod, and the events moved onto them.
/// </summary>
internal static class TimelineLibraryCopies
{
    /// <summary>
    /// The library files the events of <paramref name="doc"/> play as they are, of <paramref name="kinds"/>, one per path in first-event
    /// order: a session import a save wrote into its library, else the first of <paramref name="libraries"/> that maps the path. Not the
    /// animation's own imports, pending library imports (the save writes those itself), a path the game has (<paramref name="gameHas"/>),
    /// nor a path <paramref name="ownMod"/> holds: its import, or a library listing of it that maps the path, wherever else it is too.
    /// </summary>
    internal static ImmutableArray<LibrarySource> Wanted(TimelineDocument doc, IEnumerable<TimelineLibraryFiles> libraries,
        IReadOnlySet<TimelineAddKind> kinds, string? ownMod, IReadOnlyDictionary<string, TimelineImport> imports, Func<string, bool> gameHas)
    {
        if (doc.Events.IsDefault)
            return [];
        var listed = libraries.ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wanted = ImmutableArray.CreateBuilder<LibrarySource>();
        foreach (var ev in doc.Events)
        {
            if (!TimelineLibraries.PlaysAsIs(doc, ev) || KindOf(ev.Path) is not { } kind || !kinds.Contains(kind) || !seen.Add(ev.Path))
                continue;
            if (gameHas(ev.Path) || listed.Any(library => Same(library.ModDirectory, ownMod) && library.Files.ContainsKey(ev.Path)))
                continue;
            if (imports.TryGetValue(ev.Path, out var import))
            {
                if (import.Library != null && !TimelineLibraries.Pending(import) && !Same(import.Library, ownMod))
                    wanted.Add(new LibrarySource(ev.Path, kind, import.Library,
                        listed.FirstOrDefault(library => Same(library.ModDirectory, import.Library))?.Name ?? import.Library, null, null, import));
                continue;
            }
            if (listed.FirstOrDefault(library => library.Files.ContainsKey(ev.Path)) is { } from)
                wanted.Add(new LibrarySource(ev.Path, kind, from.ModDirectory, from.Name, from.Root, from.Files[ev.Path], null));
        }
        return wanted.ToImmutable();
    }

    /// <summary>
    /// The copy of <paramref name="source"/>: its file at a content-named path in the animation's mod, with, for an effect, the textures
    /// and sounds it names that the game lacks (<paramref name="gameHas"/>), at their own paths, from the import or the library's mapping
    /// (the option the effect is in first); one neither has is left out and stays as it is. Reads files: off the framework thread.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// A file can't be read, the effect isn't readable or names a file a mod can't hold; the message is for the user.
    /// </exception>
    internal static TimelineImport Read(LibrarySource source, Func<string, bool> gameHas)
    {
        var name = Path.GetFileName(source.GamePath);
        var main = source.Import != null
            ? source.Import.Files.TryGetValue(source.GamePath, out var held) ? held : throw Unreadable(name, source.Name)
            : ReadFile(source.FullPath, source.Root, name, source.Name);
        var gamePath = source.Kind == TimelineAddKind.Sound ? TimelineImports.SoundPath(name, main) : TimelineImports.EffectPath(name, main);
        TimelineImports.RequireSafe(gamePath);
        var files = ImmutableDictionary.CreateBuilder<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        files.Add(gamePath, main);
        if (source.Kind == TimelineAddKind.Effect)
        {
            AnimationVfxPaths paths;
            try { paths = AnimationDependencies.ReadVfxPaths(main); }
            catch (InvalidDataException) { throw new InvalidDataException($"{name} is not a readable effect file."); }
            var metadataRead = false;
            foreach (var dependency in paths.Textures.Concat(paths.Sounds).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Same(dependency, source.GamePath) || files.ContainsKey(dependency))
                    continue;
                if (!AnimationDependencies.SafeGamePath(dependency))
                    throw new InvalidDataException($"{name} references {dependency}, which can't be added to a mod.");
                if (gameHas(dependency))
                    continue;
                // Only files the save adds need a kind a mod can hold; one the game has stays as it is.
                if (!AnimationCommitService.AddedGamePath(dependency))
                    throw new InvalidDataException($"{name} references {dependency}, which can't be added to a mod.");
                if (source.Import != null && source.Import.Files.TryGetValue(dependency, out var bytes))
                    files.Add(dependency, bytes);
                else if (source is { Root: { } root, FullPath: { } effectFile })
                {
                    if (!metadataRead)
                    {
                        RequireMetadata(root, Path.GetFileName(dependency), source.Name);
                        metadataRead = true;
                    }
                    if (ModMetadata.MappedFileBeside(root, source.GamePath, Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(effectFile)), dependency)
                        is { } relative)
                        files.Add(dependency, ReadFile(Path.Combine(root, relative), root, Path.GetFileName(dependency), source.Name));
                }
            }
        }
        var seconds = (source.Kind == TimelineAddKind.Sound ? ScdFile.TrySeconds(main) : null) ?? source.Import?.Seconds ?? 0;
        return new TimelineImport(gamePath, files.ToImmutable(), seconds);
    }

    /// <summary>
    /// The copies of <paramref name="wanted"/>, by the library's game path (see <see cref="Read"/>). A sound this save writes over in its
    /// library (<paramref name="overwritten"/>, the edited bytes by game path) is copied from the edited bytes. Reads files: off the framework thread.
    /// </summary>
    /// <exception cref="InvalidDataException">As <see cref="Read"/>.</exception>
    internal static ImmutableDictionary<string, TimelineImport> Copies(IEnumerable<LibrarySource> wanted, IReadOnlyDictionary<string, byte[]> overwritten,
        Func<string, bool> gameHas) =>
        wanted.ToImmutableDictionary(source => source.GamePath,
            source => source.Kind == TimelineAddKind.Sound && overwritten.TryGetValue(source.GamePath, out var bytes) ? Edited(source, bytes) : Read(source, gameHas),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>The copy of sound <paramref name="source"/> as <paramref name="bytes"/>, its edit, at the path those bytes name.</summary>
    private static TimelineImport Edited(LibrarySource source, byte[] bytes)
    {
        var gamePath = TimelineImports.SoundPath(Path.GetFileName(source.GamePath), bytes);
        TimelineImports.RequireSafe(gamePath);
        return new TimelineImport(gamePath, ImmutableDictionary<string, byte[]>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase).Add(gamePath, bytes),
            ScdFile.TrySeconds(bytes) ?? source.Import?.Seconds ?? 0);
    }

    /// <summary>
    /// <paramref name="saved"/> with each event that plays a library file as it is moved onto its copy (<paramref name="copies"/>, by the
    /// library's game path); <paramref name="saved"/> itself when none moves.
    /// </summary>
    internal static TimelineDocument Apply(TimelineDocument saved, IReadOnlyDictionary<string, TimelineImport> copies)
    {
        if (saved.Events.IsDefault || copies.Count == 0)
            return saved;
        var events = saved.Events.Select(ev => TimelineLibraries.PlaysAsIs(saved, ev) && copies.TryGetValue(ev.Path, out var copy) ? ev with { Path = copy.GamePath } : ev)
            .ToImmutableArray();
        return events.SequenceEqual(saved.Events) ? saved : saved with { Events = events };
    }

    /// <summary>
    /// The kinds of library files one actor's save to <paramref name="d"/> copies, by the save popup's Sounds to and Effects to
    /// <paramref name="picks"/>: each kind without a pick, or whose pick is this mod for the actor (<see cref="TimelineLibraries.PickFor"/>
    /// with its own mod, <paramref name="ownMod"/>). A kind picked into a library plays its library files from there. None for a library save.
    /// </summary>
    internal static IReadOnlySet<TimelineAddKind> Kinds(IReadOnlyDictionary<TimelineAddKind, string?> picks, string? ownMod, AnimationDestination d) =>
        d == AnimationDestination.Library ? new HashSet<TimelineAddKind>()
            : new[] { TimelineAddKind.Sound, TimelineAddKind.Effect }
                .Where(kind => !picks.TryGetValue(kind, out var pick) || TimelineLibraries.PickFor(pick, ownMod) == null).ToHashSet();

    /// <summary>
    /// Every file of the copies, each one's own and the textures and sounds the effects need: the saved mod holds them all itself,
    /// whatever another mod gives at their paths.
    /// </summary>
    internal static ImmutableHashSet<string> OwnFiles(IEnumerable<TimelineImport> copies) =>
        copies.SelectMany(copy => copy.Files.Keys).ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// <see cref="Wanted"/> from the libraries of both kinds <paramref name="libraries"/> gives (the last read, each library once), for
    /// the save popup's count and the save alike; none without libraries.
    /// </summary>
    internal static ImmutableArray<LibrarySource> WantedFrom(TimelineDocument doc, Func<TimelineAddKind, IReadOnlyList<TimelineLibraryFiles>>? libraries,
        IReadOnlySet<TimelineAddKind> kinds, string? ownMod, IReadOnlyDictionary<string, TimelineImport> imports, Func<string, bool> gameHas) =>
        Wanted(doc, (libraries?.Invoke(TimelineAddKind.Sound) ?? []).Concat(libraries?.Invoke(TimelineAddKind.Effect) ?? [])
            .DistinctBy(found => found.ModDirectory, StringComparer.OrdinalIgnoreCase), kinds, ownMod, imports, gameHas);

    /// <summary>A save with library copies: the document it saves, its added files, the lips' sounds and the files the mod holds itself.</summary>
    internal sealed record Copied(TimelineDocument Document, ImmutableDictionary<string, byte[]> Added, ImmutableDictionary<string, byte[]> LipSounds,
        ImmutableHashSet<string>? Owned);

    /// <summary>
    /// The save of <paramref name="saved"/> with the copies of <paramref name="wanted"/> (<see cref="Copies"/>): its events moved onto them
    /// (<see cref="Apply"/>), their files added to <paramref name="added"/>, the lips' sounds (<paramref name="lipSounds"/>) following them,
    /// and every file of theirs (<see cref="OwnFiles"/>). As it is, with no own files, when nothing is wanted. Reads files: off the framework thread.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// A copy can't be read (<see cref="Read"/>), or an import needs other bytes at one of its paths; the message is for the user.
    /// </exception>
    internal static Copied Into(TimelineDocument saved, ImmutableDictionary<string, byte[]> added, ImmutableDictionary<string, byte[]> lipSounds,
        IReadOnlyList<LibrarySource> wanted, IReadOnlyDictionary<string, byte[]> overwritten, Func<string, bool> gameHas)
    {
        if (wanted.Count == 0)
            return new Copied(saved, added, lipSounds, null);
        var copies = Copies(wanted, overwritten, gameHas);
        var document = Apply(saved, copies);
        var files = added;
        foreach (var (path, bytes) in global::InstantEdit.Ui.TimelineWindowViews.AddedFiles(document, copies.Values))
        {
            if (files.TryGetValue(path, out var other) && !other.AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException($"Two imports need different files at {path}. Remove one of them.");
            files = files.SetItem(path, bytes);
        }
        var lips = global::InstantEdit.Ui.Timeline.LipSyncLinks.LipSounds(document, copies.Values, null, path => lipSounds.GetValueOrDefault(path));
        return new Copied(document, files, lips, OwnFiles(copies.Values));
    }

    private static TimelineAddKind? KindOf(string path) =>
        path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) ? TimelineAddKind.Sound :
        path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase) ? TimelineAddKind.Effect : null;

    private static bool Same(string? a, string? b) => a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static InvalidDataException Unreadable(string name, string library) => new($"{name} could not be read from {library}.");

    /// <summary>
    /// Refuses a library whose meta.json can't be read, naming the file <paramref name="name"/> it was read for:
    /// <see cref="ModMetadata.MappedFileBeside"/> reads that as nothing mapped.
    /// </summary>
    private static void RequireMetadata(string root, string name, string library)
    {
        try { ModMetadata.LoadV4ModMetadata(root); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            throw Unreadable(name, library);
        }
    }

    /// <summary>The bytes of <paramref name="path"/>, a local file inside <paramref name="root"/> no larger than an import may be.</summary>
    private static byte[] ReadFile(string? path, string? root, string name, string library)
    {
        if (path == null || root == null)
            throw Unreadable(name, library);
        try
        {
            var full = Path.GetFullPath(path);
            if (!PathRules.IsPathWithin(full, root))
                throw Unreadable(name, library);
            TextureFiles.EnsureLocalPath(full);
            var info = new FileInfo(full);
            if (!info.Exists || info.Length > TimelineImports.MaxFileSize)
                throw Unreadable(name, library);
            return File.ReadAllBytes(full);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw Unreadable(name, library);
        }
    }
}
