using System.Collections.Immutable;
using InstantEdit.Services.Audio;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>A sound or effect library the user registered: a mod, and what its files are used for.</summary>
public sealed class TimelineLibrarySetting
{
    public string ModDirectory { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Sounds { get; set; }
    public bool Effects { get; set; }
}

/// <summary>A library's files: game path to full file path.</summary>
internal sealed record TimelineLibraryFiles(string ModDirectory, string Name, string Root, ImmutableDictionary<string, string> Files);

/// <summary>
/// One file a save writes into a library; <paramref name="Main"/> is the import's own .scd or .avfx, false for an effect's dependencies.
/// <paramref name="Replaces"/>, when set, is the hash of the library's file at that path the save writes over (a sound edited on it).
/// </summary>
internal sealed record TimelineLibraryFile(string ModDirectory, string Name, string GamePath, byte[] Bytes, bool Main, string? Replaces = null);

/// <summary>A library whose sound a save writes over: its mod folder, its name for the question, and its folder when the collection's read gave it.</summary>
internal sealed record TimelineLibraryTarget(string ModDirectory, string Name, string? ModRoot);

/// <summary>The rules for sound and effect libraries: listing their files, naming new ones and what a save adds.</summary>
internal static class TimelineLibraries
{
    private static string Extension(TimelineAddKind kind) => kind == TimelineAddKind.Sound ? ".scd" : ".avfx";

    /// <summary>One row per file of the kind; Off when the library is off in the collection or the file is only in options switched off.</summary>
    public static ImmutableArray<TimelineCatalogItem> Rows(TimelineLibraryFiles library, TimelineAddKind kind, bool enabled, IReadOnlySet<string>? served)
    {
        var extension = Extension(kind);
        return library.Files.Keys
            .Where(path => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            .Select(path => new TimelineCatalogItem(Path.GetFileNameWithoutExtension(path), path, TimelineCatalogOrigin.Library, library.Name)
            {
                Off = !enabled || served != null && !served.Contains(path),
            })
            .OrderBy(row => row.Label, StringComparer.OrdinalIgnoreCase)
            .ToImmutableArray();
    }

    /// <summary>The folder most of the library's files of the kind are in; a new library gets the kind's root plus its name.</summary>
    public static string DefaultFolder(IEnumerable<string> gamePaths, TimelineAddKind kind, string modDirectory)
    {
        var extension = Extension(kind);
        var best = gamePaths
            .Where(path => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) && path.Contains('/'))
            .GroupBy(path => path[..path.LastIndexOf('/')])
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key.Length)
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .FirstOrDefault();
        return best?.Key ?? $"{(kind == TimelineAddKind.Sound ? "sound" : "vfx")}/{TimelineImports.Slug(modDirectory)}";
    }

    /// <summary>A game path in <paramref name="folder"/> named after the file, with _2, _3 and so on until <paramref name="taken"/> is false.</summary>
    public static string FreePath(string folder, string fileName, TimelineAddKind kind, Func<string, bool> taken)
    {
        var slug = TimelineImports.Slug(fileName);
        var extension = Extension(kind);
        var path = $"{folder}/{slug}{extension}";
        for (var n = 2; taken(path); n++) path = $"{folder}/{slug}_{n}{extension}";
        TimelineImports.RequireSafe(path);
        return path;
    }

    /// <summary>A library's name: Penumbra's name for the mod, else the one in the settings, else its folder.</summary>
    public static string DisplayName(string? modName, string? settingName, string modDirectory) =>
        !string.IsNullOrEmpty(modName) ? modName : !string.IsNullOrEmpty(settingName) ? settingName : modDirectory;

    /// <summary>The libraries Save to offers: all but the animation's own mod, which "This animation's mod" already is.</summary>
    public static IEnumerable<TimelineLibraryFiles> SaveToChoices(IEnumerable<TimelineLibraryFiles> libraries, string? ownMod) =>
        libraries.Where(library => !string.Equals(library.ModDirectory, ownMod, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a new path in <paramref name="library"/> is taken: mapped there, a file on disk under its folder, a game file or a pending import.</summary>
    public static Func<string, bool> Taken(TimelineLibraryFiles library, IEnumerable<string> pending, Func<string, bool> gameHas)
    {
        var waiting = new HashSet<string>(pending, StringComparer.OrdinalIgnoreCase);
        return path => library.Files.ContainsKey(path) || waiting.Contains(path) || gameHas(path) ||
                       File.Exists(Path.Combine(library.Root, path.Replace('/', Path.DirectorySeparatorChar)));
    }

    /// <summary>The import with its own file moved to <paramref name="gamePath"/> in the library; its dependencies keep their paths.</summary>
    public static TimelineImport Retarget(TimelineImport import, string gamePath, string modDirectory)
    {
        var files = import.Files.Remove(import.GamePath).SetItem(gamePath, import.Files[import.GamePath]);
        return new TimelineImport(gamePath, files, import.Seconds, Library: modDirectory);
    }

    /// <summary>The import with its own file moved into the animation's mod, at a content-named path under instant_edit/; its dependencies keep their paths.</summary>
    public static TimelineImport IntoOwnMod(TimelineImport import, TimelineAddKind kind)
    {
        var bytes = import.Files[import.GamePath];
        var name = FileName(import) + Extension(kind);
        var gamePath = kind == TimelineAddKind.Sound ? TimelineImports.SoundPath(name, bytes) : TimelineImports.EffectPath(name, bytes);
        return new TimelineImport(gamePath, import.Files.Remove(import.GamePath).SetItem(gamePath, bytes), import.Seconds);
    }

    /// <summary>
    /// An import's file name without its extension, nor the content hash its path in the animation's mod ends in
    /// (<see cref="TimelineImports.SoundPath"/>): a move into a library and back keeps its name and path.
    /// </summary>
    public static string FileName(TimelineImport import)
    {
        var name = Path.GetFileNameWithoutExtension(import.GamePath);
        var hash = "_" + TimelineImports.Hash8(import.Files[import.GamePath]);
        return name.Length > hash.Length && name.EndsWith(hash, StringComparison.OrdinalIgnoreCase) ? name[..^hash.Length] : name;
    }

    /// <summary>
    /// The sounds or effects (<paramref name="kind"/>, by the import's own file) a save of <paramref name="doc"/> writes that no library holds
    /// yet: the animation's own imports and the pending library imports an event plays as it is (<see cref="Saved"/>). Not those that go as
    /// copies: played only with a pin, a cut or a look, or an edited copy mapped beside its original. Nor the own imports an In place save
    /// wrote into <paramref name="savedIn"/> already (<see cref="MarkInMod"/>), the mod an In place save writes now.
    /// </summary>
    public static ImmutableArray<TimelineImport> Unsaved(TimelineDocument doc, IEnumerable<TimelineImport> imports, TimelineAddKind kind,
        string? savedIn = null)
    {
        var extension = Extension(kind);
        var played = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!doc.Events.IsDefault)
            foreach (var ev in doc.Events)
                if (PlaysAsIs(doc, ev))
                    played.Add(ev.Path);
        return [.. imports.Where(import => (import is { Library: null, Beside: null } && !InModAlready(import, savedIn) || Pending(import)) &&
                                           played.Contains(import.GamePath) && import.GamePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase))];
    }

    private static bool InModAlready(TimelineImport import, string? mod) =>
        mod != null && string.Equals(import.InMod, mod, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The own imports at <paramref name="written"/> marked as in <paramref name="mod"/>, which an In place save wrote them into: a later
    /// In place save there counts them as no new file (<see cref="Unsaved"/>). An edit that changes an import's bytes makes a new import.
    /// Returns the paths it marked that weren't in that mod yet: the files that save itself wrote, which its undo takes out (<see cref="ClearInMod"/>).
    /// </summary>
    public static List<string> MarkInMod(IDictionary<string, TimelineImport> imports, IEnumerable<string> written, string mod)
    {
        var marked = new List<string>();
        foreach (var path in written)
            if (imports.TryGetValue(path, out var import) && import.Library == null && !InModAlready(import, mod))
            {
                imports[import.GamePath] = import with { InMod = mod };
                marked.Add(import.GamePath);
            }
        return marked;
    }

    /// <summary>
    /// The own imports at <paramref name="paths"/> count as new in <paramref name="mod"/> again: Undo last save took out the files the save
    /// that marked them (<see cref="MarkInMod"/>) wrote there. Those an earlier save wrote stay marked.
    /// </summary>
    public static void ClearInMod(IDictionary<string, TimelineImport> imports, string mod, IEnumerable<string> paths)
    {
        foreach (var path in paths)
            if (imports.TryGetValue(path, out var import) && InModAlready(import, mod))
                imports[import.GamePath] = import with { InMod = null };
    }

    /// <summary>
    /// A Sounds to or Effects to pick (a library's mod folder, null for this mod) for one actor: its own mod (<paramref name="ownMod"/>), a
    /// library for the actor whose Save was pressed, is this mod for this one.
    /// </summary>
    public static string? PickFor(string? pick, string? ownMod) =>
        pick != null && string.Equals(pick, ownMod, StringComparison.OrdinalIgnoreCase) ? null : pick;

    /// <summary>
    /// The library imports a save of <paramref name="doc"/> writes into their libraries: those an event plays as it is. A sound
    /// edit is written into the import itself (<see cref="SoundRoute"/>); an event with a pin, a cut or an effect look plays a copy
    /// the save makes, which goes with the animation instead.
    /// </summary>
    public static ImmutableArray<TimelineImport> Saved(TimelineDocument doc, IEnumerable<TimelineImport> imports)
    {
        var played = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!doc.Events.IsDefault)
            foreach (var ev in doc.Events)
                if (PlaysAsIs(doc, ev))
                    played.Add(ev.Path);
        return [.. imports.Where(import => Pending(import) && played.Contains(import.GamePath))];
    }

    /// <summary>
    /// Whether <paramref name="ev"/>, playing a pending library import, plays that file: no pin, cut or effect look makes it play a
    /// copy. A sound edit doesn't, as the save writes it into the import.
    /// </summary>
    public static bool PlaysAsIs(TimelineDocument doc, TimelineEvent ev) =>
        ev.Path.Length > 0 && ev.Pin == null && !TimelineSoundEdits.CutChosen(doc, ev) && !TimelineEffectLooks.Bakes(ev);

    /// <summary>A library import no save has written into its library yet.</summary>
    public static bool Pending(TimelineImport import) => import is { Library: not null, InLibrary: false };

    /// <summary>
    /// <paramref name="route"/>, with the sound of a pending library import written over in place: the edit goes into the file
    /// the save adds to the library (<see cref="IntoImports"/>), not into a copy beside it.
    /// </summary>
    public static Func<TimelineSoundKey, TimelineSoundRoute> SoundRoute(Func<TimelineSoundKey, TimelineSoundRoute> route,
        IReadOnlyDictionary<string, TimelineImport> imports) =>
        key => imports.TryGetValue(key.Path, out var import) && Pending(import) ? TimelineSoundRoute.InPlace : route(key);

    /// <summary>
    /// A bake's files written over in place, split: the pending library imports among them as they are now edited, and the rest,
    /// the mod's own files.
    /// </summary>
    public static (ImmutableDictionary<string, TimelineSoundReplacement> InPlace, ImmutableDictionary<string, TimelineImport> Edited) IntoImports(
        ImmutableDictionary<string, TimelineSoundReplacement> inPlace, IReadOnlyDictionary<string, TimelineImport> imports)
    {
        var rest = inPlace;
        var edited = ImmutableDictionary.CreateBuilder<string, TimelineImport>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, replacement) in inPlace)
            if (imports.TryGetValue(path, out var import) && Pending(import) && import.Files.ContainsKey(path))
            {
                rest = rest.Remove(path);
                edited[path] = import with
                {
                    Files = import.Files.SetItem(path, replacement.Bytes),
                    Seconds = ScdFile.TrySeconds(replacement.Bytes) ?? import.Seconds,
                };
            }
        return (rest, edited.ToImmutable());
    }

    /// <summary>
    /// A bake's files written over in place, split: the library sounds the save writes over (<paramref name="targets"/>, answered
    /// Everywhere), each as a library file replacing the bytes the edit was made on, and the rest, the mod's own files.
    /// </summary>
    public static (ImmutableDictionary<string, TimelineSoundReplacement> InPlace, ImmutableArray<TimelineLibraryFile> Files) Overwrites(
        ImmutableDictionary<string, TimelineSoundReplacement> inPlace, IReadOnlyDictionary<string, TimelineLibraryTarget> targets, Func<string, string> nameOf)
    {
        var rest = inPlace;
        var files = ImmutableArray.CreateBuilder<TimelineLibraryFile>();
        foreach (var (path, replacement) in inPlace)
            if (targets.TryGetValue(path, out var target))
            {
                rest = rest.Remove(path);
                files.Add(new TimelineLibraryFile(target.ModDirectory, nameOf(target.ModDirectory), path, replacement.Bytes, true, replacement.BaseHash));
            }
        return (rest, files.ToImmutable());
    }

    /// <summary>
    /// The imports an earlier save wrote into a library, once <paramref name="files"/> wrote over them there: each holds the bytes
    /// its library has now.
    /// </summary>
    public static void MarkOverwritten(IDictionary<string, TimelineImport> imports, IEnumerable<TimelineLibraryFile> files)
    {
        foreach (var file in files)
            if (file.Replaces != null && imports.TryGetValue(file.GamePath, out var import) && import is { InLibrary: true } &&
                string.Equals(import.Library, file.ModDirectory, StringComparison.OrdinalIgnoreCase) && import.Files.ContainsKey(file.GamePath))
                imports[file.GamePath] = import with
                {
                    Files = import.Files.SetItem(file.GamePath, file.Bytes),
                    Seconds = ScdFile.TrySeconds(file.Bytes) ?? import.Seconds,
                };
    }

    /// <summary><paramref name="used"/> with each import <paramref name="edited"/> holds (see <see cref="IntoImports"/>) as edited.</summary>
    public static List<TimelineImport> WithEdited(IEnumerable<TimelineImport> used, IReadOnlyDictionary<string, TimelineImport> edited) =>
        [.. used.Select(import => Pending(import) && edited.TryGetValue(import.GamePath, out var now) ? now : import)];

    /// <summary>The library a save writes the file <paramref name="ev"/> plays into, for its hint; null when it plays a copy or no pending library import.</summary>
    public static string? SavesInto(TimelineDocument doc, TimelineEvent ev, IReadOnlyDictionary<string, TimelineImport> imports) =>
        imports.TryGetValue(ev.Path, out var import) && Pending(import) && PlaysAsIs(doc, ev) ? import.Library : null;

    /// <summary>
    /// The imports with those at <paramref name="written"/> marked as in their library (a save wrote them), each as the save wrote it:
    /// with its sound edits when <paramref name="edited"/> holds it (see <see cref="IntoImports"/>).
    /// </summary>
    public static void MarkWritten(IDictionary<string, TimelineImport> imports, IEnumerable<string> written,
        IReadOnlyDictionary<string, TimelineImport>? edited = null)
    {
        foreach (var path in written)
            if (imports.TryGetValue(path, out var import) && Pending(import))
                imports[path] = (edited != null && edited.TryGetValue(path, out var now) &&
                                 string.Equals(now.Library, import.Library, StringComparison.OrdinalIgnoreCase) ? now : import) with { InLibrary = true };
    }

    /// <summary>
    /// The pending library imports of <paramref name="imports"/> their library, found in <paramref name="installed"/>, already holds
    /// (<see cref="Holds"/>): a save wrote them though the window didn't hear it, or kept edits predate that save. Reads files: off the framework thread.
    /// </summary>
    public static ImmutableArray<TimelineImport> Held(IEnumerable<TimelineImport> imports, IEnumerable<(string Directory, string Name, string Root)> installed)
    {
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in installed)
            if (mod.Directory.Length > 0 && mod.Root.Length > 0)
                roots.TryAdd(mod.Directory, mod.Root);
        return [.. imports.Where(import => Pending(import) && roots.TryGetValue(import.Library!, out var root) && Holds(root, import))];
    }

    /// <summary>
    /// Whether the library at <paramref name="root"/> holds every file of <paramref name="import"/> with the same bytes, as a save that
    /// wrote them leaves it: it maps each file's game path, only to files inside it with those bytes (the save's own rule for a file
    /// already there). Reads files: off the framework thread.
    /// </summary>
    public static bool Holds(string root, TimelineImport import) =>
        !import.Files.IsEmpty && import.Files.All(file => file.Value != null && SameMapped(root, file.Key, AnimationPap.Hash(file.Value)));

    private static bool SameMapped(string root, string gamePath, string hash)
    {
        try
        {
            var mapped = ModMetadata.AnimationMappedFiles(root, gamePath);
            return mapped.Count > 0 && mapped.All(relative =>
            {
                var path = Path.GetFullPath(Path.Combine(root, relative));
                if (!PathRules.IsPathWithin(path, root) || !File.Exists(path))
                    return false;
                TextureFiles.EnsureLocalPath(path);
                return AnimationPap.Hash(File.ReadAllBytes(path)) == hash;
            });
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Marks each of <paramref name="held"/> (see <see cref="Held"/>) as in its library while it is still the import at its path in
    /// <paramref name="imports"/>; true when one was.
    /// </summary>
    public static bool MarkHeld(IDictionary<string, TimelineImport> imports, IEnumerable<TimelineImport> held)
    {
        var marked = false;
        foreach (var import in held)
            if (imports.TryGetValue(import.GamePath, out var now) && ReferenceEquals(now, import) && Pending(now))
            {
                imports[import.GamePath] = now with { InLibrary = true };
                marked = true;
            }
        return marked;
    }

    /// <summary>
    /// <paramref name="kept"/>, an import kept edits bring back, as written when <paramref name="imports"/> already holds it at its path as
    /// written with the same files: the kept copy may predate the save that wrote it.
    /// </summary>
    public static TimelineImport Restored(TimelineImport kept, IReadOnlyDictionary<string, TimelineImport> imports) =>
        Pending(kept) && imports.TryGetValue(kept.GamePath, out var now) && now is { InLibrary: true } &&
        string.Equals(now.Library, kept.Library, StringComparison.OrdinalIgnoreCase) && SameFiles(now.Files, kept.Files)
            ? kept with { InLibrary = true } : kept;

    private static bool SameFiles(ImmutableDictionary<string, byte[]> a, ImmutableDictionary<string, byte[]> b) =>
        a.Count == b.Count && a.All(file => b.TryGetValue(file.Key, out var other) && file.Value.AsSpan().SequenceEqual(other));

    /// <summary>Every file of every used import that belongs to a library.</summary>
    public static ImmutableArray<TimelineLibraryFile> SaveFiles(IEnumerable<TimelineImport> used, Func<string, string> nameOf) =>
        used.Where(import => import.Library != null)
            .SelectMany(import => import.Files.Select(file =>
                new TimelineLibraryFile(import.Library!, nameOf(import.Library!), file.Key, file.Value,
                    string.Equals(file.Key, import.GamePath, StringComparison.OrdinalIgnoreCase))))
            .ToImmutableArray();

    /// <summary>
    /// The list with the mod added, its Sounds ticked when it maps any .scd and Effects when any .avfx (both when neither, unless it is an
    /// <paramref name="expressionLibrary"/>, which is added for its faces); <paramref name="current"/> itself when the mod is already on it.
    /// </summary>
    public static IReadOnlyList<TimelineLibrarySetting> Added(IReadOnlyList<TimelineLibrarySetting> current, string directory, string name,
        IReadOnlyDictionary<string, string> files, bool expressionLibrary = false)
    {
        if (current.Any(setting => string.Equals(setting.ModDirectory, directory, StringComparison.OrdinalIgnoreCase)))
            return current;
        var sounds = files.Keys.Any(path => path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase));
        var effects = files.Keys.Any(path => path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase));
        var neither = !sounds && !effects && !expressionLibrary;
        return [.. current, new TimelineLibrarySetting { ModDirectory = directory, Name = name, Sounds = sounds || neither, Effects = effects || neither }];
    }

    /// <summary>
    /// Settings' library rows: <paramref name="current"/>, then the chosen expression library with nothing else ticked when it isn't
    /// on the list (a setting from before the two were one list).
    /// </summary>
    public static IReadOnlyList<TimelineLibrarySetting> WithExpressionLibrary(IReadOnlyList<TimelineLibrarySetting> current, ExpressionLibrarySetting expression) =>
        expression.ModDirectory.Length == 0 || current.Any(setting => string.Equals(setting.ModDirectory, expression.ModDirectory, StringComparison.OrdinalIgnoreCase))
            ? current
            : [.. current, new TimelineLibrarySetting { ModDirectory = expression.ModDirectory, Name = FaceLibraryMod.LibraryName(expression) }];

    /// <summary>
    /// Whether the row of <paramref name="directory"/> has Expressions ticked: it is the chosen library, or the automatic one
    /// (<paramref name="automaticDirectory"/>) while none is chosen.
    /// </summary>
    public static bool ExpressionTicked(ExpressionLibrarySetting expression, string directory, string? automaticDirectory) =>
        string.Equals(expression.ModDirectory.Length > 0 ? expression.ModDirectory : automaticDirectory, directory, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The expression library once the row of <paramref name="directory"/> leaves the list or has Expressions unticked: the default
    /// (the automatic library) when it was the chosen one, else <paramref name="expression"/> itself.
    /// </summary>
    public static ExpressionLibrarySetting WithoutExpressionRow(ExpressionLibrarySetting expression, string directory) =>
        expression.ModDirectory.Length > 0 && string.Equals(expression.ModDirectory, directory, StringComparison.OrdinalIgnoreCase)
            ? new ExpressionLibrarySetting() : expression;

    /// <summary>
    /// The rows once the expression library moves from <paramref name="old"/> to <paramref name="next"/>: a new library no save has
    /// made yet (<paramref name="made"/> false) is only a name, so its row goes with the choice.
    /// </summary>
    public static IReadOnlyList<TimelineLibrarySetting> ExpressionMoved(IReadOnlyList<TimelineLibrarySetting> rows, ExpressionLibrarySetting old,
        ExpressionLibrarySetting next, Func<string, bool> made) =>
        old is { New: true, ModDirectory.Length: > 0 } && !string.Equals(old.ModDirectory, next.ModDirectory, StringComparison.OrdinalIgnoreCase) && !made(old.ModDirectory)
            ? [.. rows.Where(row => !string.Equals(row.ModDirectory, old.ModDirectory, StringComparison.OrdinalIgnoreCase))]
            : rows;

    /// <summary>The expression library when the row of an installed library is ticked: the default for the automatic one, which saves make again when it is gone.</summary>
    public static ExpressionLibrarySetting ExpressionChosen(string directory, string name, bool automatic) =>
        automatic ? new ExpressionLibrarySetting() : new ExpressionLibrarySetting { ModDirectory = directory, Name = name };

    /// <summary>"84 sounds", "120 sounds, 40 effects", "1 effect"; only the kinds the library is ticked for, "No sounds or effects" when there are none.</summary>
    public static string CountText(TimelineLibrarySetting setting, IReadOnlyDictionary<string, string> files)
    {
        var sounds = setting.Sounds ? files.Keys.Count(path => path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)) : 0;
        var effects = setting.Effects ? files.Keys.Count(path => path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)) : 0;
        var parts = new List<string>();
        if (sounds > 0) parts.Add($"{sounds} {(sounds == 1 ? "sound" : "sounds")}");
        if (effects > 0) parts.Add($"{effects} {(effects == 1 ? "effect" : "effects")}");
        return parts.Count == 0 ? "No sounds or effects" : string.Join(", ", parts);
    }

    /// <summary>"Also saves 2 sounds and 1 effect into Spell Pack."; null when no file goes into a library.</summary>
    public static string? SaveNote(IReadOnlyList<TimelineLibraryFile> files)
    {
        var clauses = new List<string>();
        foreach (var library in files.Where(file => file.Main).GroupBy(file => file.ModDirectory))
        {
            var sounds = library.Count(file => file.GamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase));
            var effects = library.Count(file => file.GamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase));
            var parts = new List<string>();
            if (sounds > 0) parts.Add($"{sounds} {(sounds == 1 ? "sound" : "sounds")}");
            if (effects > 0) parts.Add($"{effects} {(effects == 1 ? "effect" : "effects")}");
            if (parts.Count > 0) clauses.Add($"{string.Join(" and ", parts)} into {library.First().Name}");
        }
        return clauses.Count == 0 ? null : $"Also saves {string.Join("; ", clauses)}.";
    }
}
