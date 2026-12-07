using System.Collections.Immutable;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The sound and effect libraries' files for one picker, read on a task each time the picker opens: each library's
/// mappings (kept while its JSON files are unchanged), whether it is on in the clip's collection and which of its
/// files its options serve there. <see cref="Poll"/> takes a finished read on the draw thread.
/// </summary>
internal sealed class TimelineLibraryReader(TimelineSession session)
{
    private sealed record Wanted(string ModDirectory, string Name, bool Sounds, bool Effects);
    private sealed record Library(TimelineLibraryFiles Files, bool Sounds, bool Effects, bool Enabled, IReadOnlySet<string>? Served);
    private sealed record Parsed((DateTime Newest, int Count) Stamp, string Root, ImmutableDictionary<string, string> Files);

    // Used only by the running read; one runs at a time.
    private readonly Dictionary<string, Parsed> parsed = new(StringComparer.OrdinalIgnoreCase);
    private Task<ImmutableArray<Library>>? task;
    private (ImmutableArray<Wanted> Libraries, Guid Collection)? queued;
    private ImmutableArray<Library> read = [];
    private (TimelineAddKind Kind, int Revision, ImmutableArray<TimelineCatalogItem> Rows)? rows;

    /// <summary>The installed libraries the last read found.</summary>
    public ImmutableArray<TimelineLibraryFiles> Libraries { get; private set; } = [];
    /// <summary>The mod directories of the libraries off in the collection.</summary>
    public IReadOnlySet<string> Disabled { get; private set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    /// <summary>Counts finished reads.</summary>
    public int Revision { get; private set; }
    public bool Busy => task != null || queued != null;

    /// <summary>Reads <paramref name="libraries"/> for <paramref name="collection"/>; after the running read when one runs.</summary>
    public void Start(IReadOnlyList<TimelineLibrarySetting> libraries, Guid collection)
    {
        ImmutableArray<Wanted> wanted = [.. libraries.Select(setting => new Wanted(setting.ModDirectory, setting.Name, setting.Sounds, setting.Effects))];
        if (task != null)
            queued = (wanted, collection);
        else
            Begin(wanted, collection);
    }

    /// <summary>Takes a finished read, and starts the one asked for meanwhile.</summary>
    public void Poll()
    {
        if (task is not { IsCompleted: true } done)
            return;
        task = null;
        if (done.IsCompletedSuccessfully)
        {
            read = done.Result;
            Libraries = [.. read.Select(library => library.Files)];
            Disabled = read.Where(library => !library.Enabled).Select(library => library.Files.ModDirectory).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        else
            session.Log.Debug(done.Exception!, "Could not read the sound and effect libraries.");
        Revision++;
        if (queued is { } next)
        {
            queued = null;
            Begin(next.Libraries, next.Collection);
        }
    }

    /// <summary>The installed libraries ticked for <paramref name="kind"/>.</summary>
    public IEnumerable<TimelineLibraryFiles> Of(TimelineAddKind kind) => read.Where(library => Ticked(library, kind)).Select(library => library.Files);

    /// <summary>One row per file of <paramref name="kind"/> in the libraries ticked for it (<see cref="TimelineLibraries.Rows"/>).</summary>
    public ImmutableArray<TimelineCatalogItem> Rows(TimelineAddKind kind)
    {
        if (kind is not (TimelineAddKind.Sound or TimelineAddKind.Effect))
            return [];
        if (rows is { } kept && kept.Kind == kind && kept.Revision == Revision)
            return kept.Rows;
        ImmutableArray<TimelineCatalogItem> made = [.. read.Where(library => Ticked(library, kind))
            .SelectMany(library => TimelineLibraries.Rows(library.Files, kind, library.Enabled, library.Served))];
        rows = (kind, Revision, made);
        return made;
    }

    private static bool Ticked(Library library, TimelineAddKind kind) =>
        kind == TimelineAddKind.Sound ? library.Sounds : kind == TimelineAddKind.Effect && library.Effects;

    private void Begin(ImmutableArray<Wanted> wanted, Guid collection)
    {
        if (session.Animations is not { } service)
            return;
        task = Task.Run(() => ReadAsync(service, wanted, collection));
    }

    private async Task<ImmutableArray<Library>> ReadAsync(AnimationEditService service, ImmutableArray<Wanted> wanted, Guid collection)
    {
        if (!wanted.Any(library => library.Sounds || library.Effects))
            return [];
        var mods = await service.InstalledModsAsync().ConfigureAwait(false);
        var found = ImmutableArray.CreateBuilder<Library>();
        foreach (var library in wanted)
        {
            if (!library.Sounds && !library.Effects ||
                mods.FirstOrDefault(mod => string.Equals(mod.Directory, library.ModDirectory, StringComparison.OrdinalIgnoreCase)) is not { Directory: not null } mod)
                continue;
            // Without the collection's answer the files are listed as on.
            var enabled = true;
            var known = false;
            IReadOnlyDictionary<string, IReadOnlyList<string>>? settings = null;
            if (collection != Guid.Empty)
            {
                try
                {
                    enabled = await service.ModEnabledAsync(collection, mod.Directory).ConfigureAwait(false);
                    settings = await service.ModSettingsAsync(collection, mod.Directory).ConfigureAwait(false);
                    known = true;
                }
                catch (Exception e)
                {
                    session.Log.Debug(e, $"Could not tell whether {mod.Directory} is on.");
                }
            }
            var name = TimelineLibraries.DisplayName(mod.Name, library.Name, mod.Directory);
            try
            {
                // The settings may come back on the framework thread: the mod's files are read off it.
                found.Add(await Task.Run(() => ReadOne(mod.Directory, name, mod.Root, library, enabled, known ? settings : null, known)).ConfigureAwait(false));
            }
            catch (Exception e)
            {
                session.Log.Debug(e, $"Could not read the files of {mod.Directory}.");
            }
        }
        return found.ToImmutable();
    }

    private Library ReadOne(string directory, string name, string root, Wanted wanted, bool enabled,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? settings, bool known)
    {
        var stamp = Stamp(root);
        if (!parsed.TryGetValue(directory, out var files) || files.Stamp != stamp || files.Root != root)
            parsed[directory] = files = new Parsed(stamp, root, TimelineCatalogBuilder.ModFiles(root));
        IReadOnlySet<string>? served = null;
        if (enabled && known)
        {
            try { served = new HashSet<string>(PropModelSources.ModFiles(root, settings).Keys, StringComparer.OrdinalIgnoreCase); }
            // An older mod layout (no FileVersion 4 meta.json) is listed as served.
            catch (Exception e)
            {
                session.Log.Debug(e, $"Could not tell which files {directory} serves.");
            }
        }
        return new Library(new TimelineLibraryFiles(directory, name, root, files.Files), wanted.Sounds, wanted.Effects, enabled, served);
    }

    /// <summary>The newest write time of the mod's meta.json, default_mod.json and group_*.json, and how many group files there are.</summary>
    private static (DateTime Newest, int Count) Stamp(string root)
    {
        var newest = DateTime.MinValue;
        var count = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "group_*.json"))
            {
                count++;
                newest = Max(newest, File.GetLastWriteTimeUtc(file));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        foreach (var file in new[] { "meta.json", "default_mod.json" })
            newest = Max(newest, File.GetLastWriteTimeUtc(Path.Combine(root, file)));
        return (newest, count);
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
