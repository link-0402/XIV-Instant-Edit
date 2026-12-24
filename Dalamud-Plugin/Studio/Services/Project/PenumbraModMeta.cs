using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Project;

/// <summary>One file of a mod: the game path it replaces, the file inside the mod folder, and which option carries it.</summary>
internal sealed record ModFileEntry(string GamePath, string RelPath, OptionRef Option, bool IsAbsolute);

/// <summary>One file swap of a mod: a game path redirected to another game path.</summary>
internal sealed record ModSwapEntry(string GamePath, string TargetGamePath, OptionRef Option);

internal enum ModGroupType { Single, Multi, Imc, Combining, Unknown }

/// <summary>One option of a group, or one file set of a Combining group, as the editor lists it.</summary>
internal sealed record ModOptionView(OptionRef Ref, string Name, int Index);

/// <summary>
/// One option group of a mod. <see cref="Options"/> are what the user picks between;
/// <see cref="FileSets"/> are what actually carries files — the options themselves, except for a
/// Combining group, whose files sit in one container per combination of its options, and a group of
/// a type this version does not know, whose options and containers both count.
/// </summary>
internal sealed record ModGroupView(string Id, string Name, ModGroupType Type, int Index,
    IReadOnlyList<ModOptionView> Options, IReadOnlyList<ModOptionView> FileSets);

/// <summary>How a meta.json is laid out, so a rewrite only changes what was edited.</summary>
internal sealed record JsonStyle(char IndentChar, int Indentation, string NewLine, bool TrailingNewLine)
{
    /// <summary>What Penumbra writes: tabs, LF, no newline at the end.</summary>
    public static readonly JsonStyle Penumbra = new('\t', 1, "\n", false);

    public static JsonStyle Detect(string text)
    {
        var newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        char indentChar = '\t';
        int indentation = 1;
        int at = text.IndexOf('\n');
        if (at >= 0 && at + 1 < text.Length)
        {
            if (text[at + 1] == ' ')
            {
                indentChar = ' ';
                int n = 0;
                while (at + 1 + n < text.Length && text[at + 1 + n] == ' ') n++;
                indentation = Math.Max(1, n);
            }
        }
        return new JsonStyle(indentChar, indentation, newLine, text.EndsWith('\n'));
    }
}

/// <summary>
/// A Penumbra mod's meta.json, held as a JSON document so that everything this plugin does not
/// edit — option groups it never touches, manipulations of every kind, tags, the mod image, keys a
/// newer Penumbra adds — is written back exactly as it was read. Typed accessors cover what the
/// editor reads and writes; everything else stays in <see cref="Root"/>.
///
/// Not thread-safe: the render thread owns it, and a build works on a <see cref="Clone"/>.
/// </summary>
internal sealed partial class PenumbraModMeta
{
    public const string FileName     = "meta.json";
    public const string BackupSuffix = ".instant-edit-backup";
    public const string TempSuffix   = ".instant-edit-tmp";

    private const string DefaultDataKey = "DefaultData";
    private const string GroupsKey      = "Groups";

    private readonly JsonStyle _style;
    private IReadOnlyList<ModGroupView>? _groups;

    private PenumbraModMeta(JObject root, JsonStyle style, bool wasLegacy, IReadOnlyList<string> legacyFiles, IReadOnlyList<UnreadableFile> unreadable)
    {
        Root            = root;
        _style          = style;
        WasLegacy       = wasLegacy;
        LegacyFiles     = legacyFiles;
        UnreadableFiles = unreadable;
    }

    /// <summary>The document itself. Edit it through the methods below, which keep the cached views current.</summary>
    public JObject Root { get; }

    /// <summary>Read from the old split layout (meta.json + default_mod.json + group_*.json); saving writes one meta.json.</summary>
    public bool WasLegacy { get; private set; }

    /// <summary>The split-layout files merged in, renamed aside once the merged form has been written.</summary>
    public IReadOnlyList<string> LegacyFiles { get; private set; }

    /// <summary>The split-layout files that can't be read or were never merged in: what they hold is missing here, so a file no option uses may still be used by them.</summary>
    public IReadOnlyList<UnreadableFile> UnreadableFiles { get; }

    /// <summary>
    /// The file a JSON path of <see cref="Root"/> was read from, and the path inside it: a split file while the old layout
    /// has not been saved over, else meta.json itself.
    /// </summary>
    public (string File, string Location) SourceOf(string location)
    {
        const string defaults = DefaultDataKey + ".", groups = GroupsKey + "[";
        if (!WasLegacy)
            return (FileName, location);
        if (location.StartsWith(defaults, StringComparison.Ordinal))
            return (LegacyMetaReader.DefaultModFile, location[defaults.Length..]);
        var files = LegacyFiles.Where(file => file != LegacyMetaReader.DefaultModFile && UnreadableFiles.All(unreadable => unreadable.Name != file)).ToArray();
        var end = location.IndexOf(']');
        return location.StartsWith(groups, StringComparison.Ordinal) && end > 0
            && int.TryParse(location[groups.Length..end], NumberStyles.None, CultureInfo.InvariantCulture, out var group) && group < files.Length
            ? (files[group], location[(end + 1)..].TrimStart('.'))
            : (FileName, location);
    }

    /// <summary>Bumped on every edit, so views and the resource graph know to refresh.</summary>
    public int Revision { get; private set; }

    // ─────────────────────────────────────────────────────────────────────────
    // Loading and saving
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Reads a mod folder's meta.json (merging the legacy split layout if that is what it has).</summary>
    /// <exception cref="InvalidDataException">The file is not a JSON object.</exception>
    public static PenumbraModMeta Load(string folder)
    {
        var path = Path.Combine(folder, FileName);
        JObject? root = null;
        var style = JsonStyle.Penumbra;
        if (File.Exists(path))
        {
            var text = File.ReadAllText(path);
            root  = ParseObject(text);
            style = JsonStyle.Detect(text);
        }

        if (LegacyMetaReader.HasLegacyLayout(folder, root))
        {
            var unreadable = new List<UnreadableFile>();
            var merged = LegacyMetaReader.Merge(folder, root, out var legacyFiles, unreadable);
            return new PenumbraModMeta(merged, style, true, legacyFiles, unreadable);
        }

        return new PenumbraModMeta(root ?? new JObject(), style, false, Array.Empty<string>(), LegacyMetaReader.LeftOut(folder, root));
    }

    /// <summary>Parses meta.json text without touching the disk (round-trip checks, tests).</summary>
    public static PenumbraModMeta Parse(string json)
        => new(ParseObject(json), JsonStyle.Detect(json), false, Array.Empty<string>(), Array.Empty<UnreadableFile>());

    /// <summary>
    /// Parses JSON the way it has to be kept: dates stay strings (so their spelling survives) and
    /// fractions stay decimals (so "1.0" is written back as "1.0", not "1").
    /// </summary>
    internal static JObject ParseObject(string text)
    {
        using var sr = new StringReader(text);
        using var reader = new JsonTextReader(sr)
        {
            DateParseHandling  = DateParseHandling.None,
            FloatParseHandling = FloatParseHandling.Decimal,
        };
        var token = JToken.ReadFrom(reader, new JsonLoadSettings
        {
            CommentHandling    = CommentHandling.Ignore,
            LineInfoHandling   = LineInfoHandling.Ignore,
        });
        return token as JObject ?? throw new InvalidDataException("not a JSON object");
    }

    /// <summary>The document as text, in the layout it was read with.</summary>
    public string Serialize()
    {
        var sb = new StringBuilder(4096);
        using (var sw = new StringWriter(sb, CultureInfo.InvariantCulture) { NewLine = _style.NewLine })
        using (var jw = new JsonTextWriter(sw)
               {
                   Formatting  = Formatting.Indented,
                   IndentChar  = _style.IndentChar,
                   Indentation = _style.Indentation,
               })
        {
            Root.WriteTo(jw);
        }
        if (_style.TrailingNewLine)
            sb.Append(_style.NewLine);
        return sb.ToString();
    }

    /// <summary>
    /// Writes meta.json into <paramref name="folder"/>: to a temporary file first, then moved over the
    /// old one, so a crash never leaves half a file. With <paramref name="backupFirst"/>, the file
    /// as it was is kept beside it (once — an existing backup is never overwritten).
    /// </summary>
    public void Save(string folder, bool backupFirst)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, FileName);
        if (backupFirst && File.Exists(path) && !File.Exists(path + BackupSuffix))
            File.Copy(path, path + BackupSuffix);

        if (WasLegacy)
            Root["FileVersion"] = 4;
        SetOrInsert(Root, "LastWrite", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), "Name");

        var tmp = path + TempSuffix;
        try
        {
            File.WriteAllText(tmp, Serialize(), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception)
        {
            // Locked, read-only or a full disk: no half-written copy is left in the mod folder.
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch (Exception) { /* left behind; the next save writes over it */ }
            throw;
        }

        if (WasLegacy)
        {
            // The merged form now says everything the split files did; keep them aside rather than
            // deleting them, so nothing is lost if something read them differently. One that couldn't be
            // read isn't in it: it stays under its name, where the check keeps finding it.
            foreach (var file in LegacyFiles.Where(file => UnreadableFiles.All(unreadable => unreadable.Name != file)))
            {
                var full = Path.Combine(folder, file);
                try
                {
                    if (File.Exists(full) && !File.Exists(full + BackupSuffix))
                        File.Move(full, full + BackupSuffix);
                }
                catch (IOException) { /* left in place: Penumbra reads meta.json's groups first */ }
            }
            WasLegacy   = false;
            LegacyFiles = Array.Empty<string>();
        }
    }

    public PenumbraModMeta Clone()
        => new((JObject)Root.DeepClone(), _style, WasLegacy, LegacyFiles.ToList(), UnreadableFiles) { Revision = Revision };

    // ─────────────────────────────────────────────────────────────────────────
    // Descriptive fields
    // ─────────────────────────────────────────────────────────────────────────

    public string Name        { get => Str("Name");        set => SetField("Name", value); }
    public string Author      { get => Str("Author");      set => SetField("Author", value); }
    public string Description { get => Str("Description"); set => SetField("Description", value); }
    public string Version     { get => Str("Version");     set => SetField("Version", value); }
    public string Website     { get => Str("Website");     set => SetField("Website", value); }

    /// <summary>The mod's preview image, relative to the mod folder ("" for none).</summary>
    public string Image       { get => Str("Image");       set => SetField("Image", value); }

    public Guid? Identifier
    {
        get => Guid.TryParse(Str("Identifier"), out var id) ? id : null;
        set
        {
            if (value is { } id) SetOrInsert(Root, "Identifier", id.ToString(), "Name");
            else Root.Remove("Identifier");
            Touch();
        }
    }

    public List<string> Tags
    {
        get => Root["ModTags"] is JArray tags ? tags.Select(t => t.ToString()).Where(t => t.Length > 0).ToList() : new List<string>();
        set
        {
            if (value.Count == 0 && Root["ModTags"] == null)
                return;
            SetOrInsert(Root, "ModTags", new JArray(value.Distinct(StringComparer.OrdinalIgnoreCase).ToArray<object>()), DefaultDataKey, GroupsKey);
            Touch();
        }
    }

    private string Str(string key) => Root[key]?.Type is JTokenType.String or JTokenType.Integer or JTokenType.Float
        ? Root[key]!.ToString()
        : string.Empty;

    /// <summary>
    /// Sets a top-level text field. Penumbra leaves empty fields out, so an empty value is not added
    /// where there was none; a field that exists is kept and emptied rather than removed.
    /// </summary>
    private void SetField(string key, string value)
    {
        if (Root[key] == null && string.IsNullOrEmpty(value))
            return;
        if (Root[key] is JValue existing && existing.Type == JTokenType.String && (string?)existing.Value == value)
            return;
        SetOrInsert(Root, key, value, DefaultDataKey, GroupsKey, "ModTags");
        Touch();
    }

    /// <summary>The value of a top-level key as JSON, for re-applying an edit onto a freshly read copy.</summary>
    public JToken? GetTopLevel(string key) => Root[key]?.DeepClone();

    public void SetTopLevel(string key, JToken? value)
    {
        if (value == null) Root.Remove(key);
        else SetOrInsert(Root, key, value.DeepClone(), DefaultDataKey, GroupsKey, "ModTags");
        Touch();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Groups and options
    // ─────────────────────────────────────────────────────────────────────────

    public IReadOnlyList<ModGroupView> Groups => _groups ??= BuildGroupViews();

    private List<ModGroupView> BuildGroupViews()
    {
        var result = new List<ModGroupView>();
        if (Root[GroupsKey] is not JArray groups)
            return result;

        for (int gi = 0; gi < groups.Count; gi++)
        {
            if (groups[gi] is not JObject g)
                continue;
            var gid  = GroupId(g, gi);
            var name = (string?)g["Name"] is { Length: > 0 } n ? n : $"Group {gi + 1}";
            var type = ParseType((string?)g["Type"]);

            var options = new List<ModOptionView>();
            if (g["Options"] is JArray opts)
                for (int oi = 0; oi < opts.Count; oi++)
                    if (opts[oi] is JObject o)
                        options.Add(new ModOptionView(new OptionRef(gid, OptionId(o, oi)),
                            (string?)o["Name"] is { Length: > 0 } on ? on : $"Option {oi + 1}", oi));

            var fileSets = options;
            if (type == ModGroupType.Combining)
            {
                fileSets = new List<ModOptionView>();
                if (g["Containers"] is JArray containers)
                    for (int ci = 0; ci < containers.Count; ci++)
                        fileSets.Add(new ModOptionView(new OptionRef(gid, $"c#{ci}"), ContainerName(options, ci), ci));
            }
            else if (type == ModGroupType.Imc)
            {
                fileSets = new List<ModOptionView>();   // Imc options toggle attributes; they carry no files
            }
            else if (type == ModGroupType.Unknown && g["Containers"] is JArray unknown)
            {
                // A type this version does not know: its options and its containers may both carry files, as CheckModel reads them.
                fileSets = new List<ModOptionView>(options);
                for (int ci = 0; ci < unknown.Count; ci++)
                    fileSets.Add(new ModOptionView(new OptionRef(gid, $"c#{ci}"), $"Container {ci + 1}", ci));
            }

            result.Add(new ModGroupView(gid, name, type, gi, options, fileSets));
        }
        return result;
    }

    /// <summary>A Combining group's container is the combination of the options whose bits make up its index.</summary>
    private static string ContainerName(IReadOnlyList<ModOptionView> options, int index)
    {
        if (index == 0)
            return "(none)";
        var names = new List<string>();
        for (int bit = 0; bit < options.Count && bit < 31; bit++)
            if ((index & (1 << bit)) != 0)
                names.Add(options[bit].Name);
        return names.Count > 0 ? string.Join(" + ", names) : $"Combination {index}";
    }

    // Without case, as CheckModel reads it.
    private static ModGroupType ParseType(string? type) => type?.ToLowerInvariant() switch
    {
        "single"    => ModGroupType.Single,
        "multi"     => ModGroupType.Multi,
        "imc"       => ModGroupType.Imc,
        "combining" => ModGroupType.Combining,
        _           => ModGroupType.Unknown,
    };

    private static string GroupId(JObject g, int index)
        => (string?)g["Id"] is { Length: > 0 } id ? id : $"#{index}";

    private static string OptionId(JObject o, int index)
        => (string?)o["Id"] is { Length: > 0 } id ? id : $"#{index}";

    /// <summary>"Default files", or "Group › Option".</summary>
    public string OptionLabel(OptionRef option)
    {
        if (option.IsDefault)
            return "Default files";
        var group = FindGroupView(option.Group);
        if (group == null)
            return "(missing option)";
        var set = group.FileSets.FirstOrDefault(o => o.Ref == option) ?? group.Options.FirstOrDefault(o => o.Ref == option);
        return set == null ? $"{group.Name} › (missing)" : $"{group.Name} › {set.Name}";
    }

    /// <summary>Just the option's own name ("Default" for the default files).</summary>
    public string OptionName(OptionRef option)
    {
        if (option.IsDefault)
            return "Default";
        var group = FindGroupView(option.Group);
        var set = group?.FileSets.FirstOrDefault(o => o.Ref == option) ?? group?.Options.FirstOrDefault(o => o.Ref == option);
        return set?.Name ?? "(missing)";
    }

    public ModGroupView? FindGroupView(string groupId)
        => Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether an option (or the default files) still exists, i.e. can carry files.</summary>
    public bool OptionExists(OptionRef option) => option.IsDefault || Carrier(option, create: false) != null;

    /// <summary>Every place a file can go: the default files, then each option (or Combining container) in order.</summary>
    public IEnumerable<OptionRef> FileCarriers()
    {
        yield return OptionRef.Default;
        foreach (var g in Groups)
            foreach (var set in g.FileSets)
                yield return set.Ref;
    }

    private JObject? FindGroupObject(string groupId)
    {
        if (Root[GroupsKey] is not JArray groups)
            return null;
        for (int gi = 0; gi < groups.Count; gi++)
            if (groups[gi] is JObject g && string.Equals(GroupId(g, gi), groupId, StringComparison.OrdinalIgnoreCase))
                return g;
        return null;
    }

    /// <summary>The object that holds an option's Files/FileSwaps/Manipulations: DefaultData, an option, or a container.</summary>
    private JObject? Carrier(OptionRef option, bool create)
    {
        if (option.IsDefault)
        {
            if (Root[DefaultDataKey] is JObject dd)
                return dd;
            if (!create)
                return null;
            var created = new JObject();
            SetOrInsert(Root, DefaultDataKey, created, GroupsKey);
            return created;
        }

        var group = FindGroupObject(option.Group);
        if (group == null)
            return null;

        if (option.Option.StartsWith("c#", StringComparison.Ordinal))
        {
            return group["Containers"] is JArray containers
                && int.TryParse(option.Option.AsSpan(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ci)
                && ci >= 0 && ci < containers.Count
                    ? containers[ci] as JObject
                    : null;
        }

        if (group["Options"] is not JArray options)
            return null;
        for (int oi = 0; oi < options.Count; oi++)
            if (options[oi] is JObject o && string.Equals(OptionId(o, oi), option.Option, StringComparison.OrdinalIgnoreCase))
                return o;
        return null;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Files and swaps
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Every file of the mod, in every option: one entry per (option, game path).</summary>
    public IEnumerable<ModFileEntry> AllFiles()
    {
        foreach (var option in FileCarriers())
        {
            if (Carrier(option, create: false)?["Files"] is not JObject files)
                continue;
            foreach (var p in files.Properties())
            {
                if (p.Value.Type != JTokenType.String)
                    continue;
                var rel = (string)p.Value!;
                yield return new ModFileEntry(p.Name, rel, option, PathNormalizer.IsAbsolute(rel));
            }
        }
    }

    public IEnumerable<ModSwapEntry> AllSwaps()
    {
        foreach (var option in FileCarriers())
        {
            if (Carrier(option, create: false)?["FileSwaps"] is not JObject swaps)
                continue;
            foreach (var p in swaps.Properties())
                if (p.Value.Type == JTokenType.String)
                    yield return new ModSwapEntry(p.Name, (string)p.Value!, option);
        }
    }

    /// <summary>Counts of the manipulations in each option, by type, for the metadata summary.</summary>
    public IEnumerable<(OptionRef Option, string Type, int Count)> ManipulationCounts()
    {
        foreach (var option in FileCarriers())
        {
            if (Carrier(option, create: false)?["Manipulations"] is not JArray manips)
                continue;
            foreach (var g in manips.OfType<JObject>().GroupBy(m => (string?)m["Type"] ?? "?"))
                yield return (option, g.Key, g.Count());
        }
    }

    /// <summary>
    /// What of the mod shows on a character only once redrawn: each file and swap <see cref="Models.Resources.ResourceKinds.NeedsRedraw"/>
    /// says so of and each metadata entry, with the options that have it, the one that applies last (in the order of <see cref="Nodes.PlacePrecedence"/>).
    /// Two documents with the same lines need no redraw between them. The options <paramref name="skip"/> says yes to are left out.
    /// </summary>
    public List<string> ShownOnRedraw(Func<OptionRef, bool>? skip = null)
    {
        var shown = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        AddOption(OptionRef.Default);
        foreach (var group in Groups.OrderBy(g => GroupPriority(g.Id)))
        {
            if (group.Type == ModGroupType.Imc)
            {
                if (skip?.Invoke(OptionRef.Default) != true && ImcOf(group.Id) is { } imc)
                    Add(IdentityOf(imc), $"{group.Id} {imc["Manipulation"]!["Entry"]!.ToString(Formatting.None)} {ImcFlag(group.Id, "AllVariants")} {ImcFlag(group.Id, "OnlyAttributes")} "
                        + string.Join(",", group.Options.Where(o => PartsOf(group.Id, o.Index) != 0).Select(o => $"{o.Ref.Option}:{PartsOf(group.Id, o.Index)}").Order(StringComparer.Ordinal)));
                continue;
            }
            // One option of any other group is on at a time, so their order says nothing.
            var options = group.Type == ModGroupType.Multi
                ? group.FileSets.OrderBy(o => OptionPriority(o.Ref)).ThenByDescending(o => o.Index)
                : group.FileSets.OrderBy(o => o.Ref.Option, StringComparer.Ordinal);
            foreach (var option in options)
                AddOption(option.Ref);
        }
        return shown.Select(p => $"{p.Key}: {string.Join(" | ", p.Value)}").Order(StringComparer.Ordinal).ToList();

        void AddOption(OptionRef option)
        {
            if (skip?.Invoke(option) == true)
                return;
            foreach (var (path, rel) in FilesOf(option).Where(f => Models.Resources.ResourceKinds.NeedsRedraw(f.GamePath)))
                Add(PathNormalizer.GamePath(path), $"{option} {PathNormalizer.RelKey(rel)}");
            foreach (var (path, target) in SwapsOf(option).Where(s => Models.Resources.ResourceKinds.NeedsRedraw(s.GamePath)))
                Add(PathNormalizer.GamePath(path), $"{option} swap {PathNormalizer.GamePath(target)}");
            foreach (var manipulation in Manipulations(option))
                Add(IdentityOf(manipulation), $"{option} {manipulation.ToString(Formatting.None)}");
        }

        void Add(string what, string from)
        {
            if (!shown.TryGetValue(what, out var all))
                shown[what] = all = [];
            all.Add(from);
        }
    }

    public bool TryGetFile(OptionRef option, string gamePath, out string relPath)
    {
        relPath = string.Empty;
        if (Carrier(option, create: false)?["Files"] is not JObject files)
            return false;
        var prop = FindProperty(files, gamePath);
        if (prop?.Value.Type != JTokenType.String)
            return false;
        relPath = (string)prop.Value!;
        return true;
    }

    /// <summary>Points <paramref name="gamePath"/> at <paramref name="relPath"/> in an option. Throws if the option no longer exists.</summary>
    public void SetFile(OptionRef option, string gamePath, string relPath)
    {
        var carrier = Carrier(option, create: true) ?? throw new InvalidOperationException($"Option {option} does not exist in this mod.");
        var files = carrier["Files"] as JObject;
        if (files == null)
        {
            files = new JObject();
            SetOrInsert(carrier, "Files", files, "FileSwaps", "Manipulations");
        }

        var existing = FindProperty(files, gamePath);
        if (existing != null)
        {
            if (existing.Value.Type == JTokenType.String && (string?)existing.Value == relPath)
                return;
            existing.Value = relPath;
        }
        else
        {
            files.Add(gamePath, relPath);
        }
        Touch();
    }

    public bool RemoveFile(OptionRef option, string gamePath)
    {
        if (Carrier(option, create: false)?["Files"] is not JObject files)
            return false;
        var prop = FindProperty(files, gamePath);
        if (prop == null)
            return false;
        prop.Remove();
        Touch();
        return true;
    }

    /// <summary>Redirects <paramref name="gamePath"/> to another game path in an option. Throws if the option no longer exists.</summary>
    public void SetSwap(OptionRef option, string gamePath, string targetGamePath)
    {
        var carrier = Carrier(option, create: true) ?? throw new InvalidOperationException($"Option {option} does not exist in this mod.");
        var swaps = carrier["FileSwaps"] as JObject;
        if (swaps == null)
        {
            swaps = new JObject();
            SetOrInsert(carrier, "FileSwaps", swaps, "Manipulations");
        }

        var existing = FindProperty(swaps, gamePath);
        if (existing != null)
        {
            if (existing.Value.Type == JTokenType.String && (string?)existing.Value == targetGamePath)
                return;
            existing.Value = targetGamePath;
        }
        else
        {
            swaps.Add(gamePath, targetGamePath);
        }
        Touch();
    }

    public bool RemoveSwap(OptionRef option, string gamePath)
    {
        if (Carrier(option, create: false)?["FileSwaps"] is not JObject swaps)
            return false;
        var prop = FindProperty(swaps, gamePath);
        if (prop == null)
            return false;
        prop.Remove();
        Touch();
        return true;
    }

    /// <summary>The file swaps one option (or the default files) has: game path → the game path it loads instead.</summary>
    public IEnumerable<(string GamePath, string Target)> SwapsOf(OptionRef option)
    {
        if (Carrier(option, create: false)?["FileSwaps"] is not JObject swaps)
            yield break;
        foreach (var p in swaps.Properties())
            if (p.Value.Type == JTokenType.String)
                yield return (p.Name, (string)p.Value!);
    }

    /// <summary>Every rel path any option points at, as comparison keys — what a file on disk must not be deleted under.</summary>
    public HashSet<string> ReferencedRelKeys()
        => AllFiles().Where(f => !f.IsAbsolute).Select(f => PathNormalizer.RelKey(f.RelPath)).ToHashSet(StringComparer.Ordinal);

    private static JProperty? FindProperty(JObject files, string gamePath)
    {
        var exact = files.Property(gamePath, StringComparison.Ordinal);
        if (exact != null)
            return exact;
        var key = PathNormalizer.GamePath(gamePath);
        return files.Properties().FirstOrDefault(p => PathNormalizer.GamePath(p.Name) == key);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Groups this plugin writes
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Adds a group, or replaces the one with the same id. Fields a user may have changed in
    /// Penumbra's own editor — description, priority, page, which option is the default — are kept
    /// from the group being replaced. An Imc group's default picks are kept by option id, so each stays
    /// with its part when options come or go; an option it did not have takes <paramref name="group"/>'s.
    /// </summary>
    public void UpsertGroup(JObject group)
    {
        var id = (string?)group["Id"] ?? throw new ArgumentException("A group needs an ID.", nameof(group));
        if (Root[GroupsKey] is not JArray groups)
        {
            groups = new JArray();
            SetOrInsert(Root, GroupsKey, groups);
        }

        var existing = FindGroupObject(id);
        if (existing == null)
        {
            groups.Add(group);
        }
        else
        {
            var defaults = DefaultsById(existing, group);
            foreach (var keep in new[] { "Description", "Priority", "Page", "DefaultSettings" })
                if (existing[keep] != null)
                    group[keep] = existing[keep]!.DeepClone();
            if (defaults is { } carried)
                group["DefaultSettings"] = carried;
            existing.Replace(group);
        }
        MendLinks();
        Touch();
    }

    /// <summary>
    /// The default picks of an Imc group written over <paramref name="existing"/>: each option's bit from the option of the same id
    /// there, else from <paramref name="group"/>. Null for any other group, or where either has no picks or an option no id.
    /// </summary>
    private static long? DefaultsById(JObject existing, JObject group)
    {
        if ((string?)group["Type"] != "Imc" || existing["DefaultSettings"] is not JValue { Type: JTokenType.Integer } had
            || group["DefaultSettings"] is not JValue { Type: JTokenType.Integer } wanted
            || existing["Options"] is not JArray before || group["Options"] is not JArray after
            || before.Concat(after).Any(o => o is not JObject { } option || (string?)option["Id"] is not { Length: > 0 }))
            return null;

        long old = (long)had, made = (long)wanted, settings = 0;
        var oldIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < before.Count; i++)
            oldIndex.TryAdd((string)before[i]["Id"]!, i);
        for (int i = 0; i < after.Count && i < 63; i++)
        {
            bool on = oldIndex.TryGetValue((string)after[i]["Id"]!, out var was) ? was < 63 && (old & (1L << was)) != 0 : (made & (1L << i)) != 0;
            if (on)
                settings |= 1L << i;
        }
        return settings;
    }

    public bool RemoveGroup(string id)
    {
        var existing = FindGroupObject(id);
        if (existing == null)
            return false;
        existing.Remove();
        MendLinks();
        Touch();
        return true;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Groups and options the user shapes
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>How many options Penumbra lets a group of this type have (a Multi group's choices are bits of one number).</summary>
    public static int MaxOptions(ModGroupType type) => type switch
    {
        ModGroupType.Single => int.MaxValue,
        ModGroupType.Multi  => 32,
        _                   => 0,
    };

    /// <summary>Whether options can be added to a group here: Single and Multi groups, while there is room.</summary>
    public static bool TakesOptions(ModGroupView group) => group.Options.Count < MaxOptions(group.Type);

    /// <summary>Why no option can be added to a group, or null when one can.</summary>
    public static string? WhyNoNewOption(ModGroupView group) => group.Type switch
    {
        ModGroupType.Single or ModGroupType.Multi when TakesOptions(group) => null,
        ModGroupType.Multi     => $"A multi-select group can have at most {MaxOptions(ModGroupType.Multi)} options.",
        ModGroupType.Imc       => "An IMC group switches attributes on and off; it carries no files.",
        ModGroupType.Combining => "A combining group's files belong to combinations of its options. Drop them on one of those.",
        _                      => "This group type is not recognised.",
    };

    /// <summary>Adds an empty group at the end, laid out the way Penumbra writes one; returns its id. An IMC group needs an item: <see cref="AddImcGroup"/>.</summary>
    public string AddGroup(string name, ModGroupType type)
    {
        if (type is not (ModGroupType.Single or ModGroupType.Multi or ModGroupType.Combining))
            throw new ArgumentException("Only single-select, multi-select and combining groups can be created here.", nameof(type));
        var id = AddGroupObject(name, type.ToString());
        if (type == ModGroupType.Combining)
            Containers(FindGroupObject(id)!, 0);
        return id;
    }

    /// <summary>
    /// Adds an empty option at the end of a Single or Multi group and returns it, or null when the group
    /// is gone or has no room. It gets an id of its own when the group's options have ids (as Penumbra
    /// gives them since meta.json version 4); otherwise it is addressed by position like the others.
    /// </summary>
    public OptionRef? AddOption(string groupId, string name) => AddOptionObject(groupId, new JObject { ["Name"] = name });

    /// <summary>
    /// Adds <paramref name="option"/> (an option as meta.json has one, named) at the end of a Single or
    /// Multi group, as <see cref="AddOption"/> does: with an id of its own when the group's options have
    /// ids, else none. Null when the group is gone or has no room.
    /// </summary>
    public OptionRef? AddOptionObject(string groupId, JObject option)
    {
        if (FindGroupObject(groupId) is not { } group || FindGroupView(groupId) is not { } view || !TakesOptions(view))
            return null;
        if (group["Options"] is not JArray options)
        {
            options = new JArray();
            SetOrInsert(group, "Options", options);
        }

        bool ids = options.Count > 0 ? options.OfType<JObject>().Any(o => o["Id"] != null) : group["Id"] != null;
        option.Remove("Id");
        if (ids)
            option.AddFirst(new JProperty("Id", Guid.NewGuid().ToString()));
        options.Add(option);
        MendLinks();
        Touch();
        return new OptionRef(view.Id, OptionId(option, options.Count - 1));
    }

    /// <summary>A copy of what an option (a Combining container, or the default files) holds, as meta.json has it; null when it is gone.</summary>
    public JObject? CopyCarrier(OptionRef option) => Carrier(option, create: false)?.DeepClone() as JObject;

    /// <summary>A copy of a group as meta.json has it; null when it is gone.</summary>
    public JObject? CopyGroup(string groupId) => FindGroupObject(groupId)?.DeepClone() as JObject;

    public bool RenameGroup(string groupId, string name)
    {
        if (FindGroupObject(groupId) is not { } group || (string?)group["Name"] == name)
            return false;
        SetOrInsert(group, "Name", name, "Description", "Options");
        Touch();
        return true;
    }

    /// <summary>
    /// Why a group can't be multi-select, or null when it can: the plugin keeps its options as variants of one file
    /// (it finds such groups as single-select only), or it has more options than a multi-select group can.
    /// </summary>
    public string? WhyNotMulti(ModGroupView group)
    {
        if ((string?)FindGroupObject(group.Id)?["Description"] is { } description
            && description.StartsWith(global::InstantEdit.Services.PenumbraMods.ModOptionGroups.VariantGroupDescriptionPrefix, StringComparison.Ordinal))
            return "Its options are variants of one file.";
        return group.Options.Count > MaxOptions(ModGroupType.Multi)
            ? $"A multi-select group can have at most {MaxOptions(ModGroupType.Multi)} options. This one has {group.Options.Count}."
            : null;
    }

    /// <summary>
    /// Makes a Single group Multi or the other way round, keeping the default pick Penumbra shows: a Single group's
    /// option index (the first option without one, the last for one past the options) becomes that option's bit; a
    /// Multi group's lowest picked bit becomes its index (the first option when that bit is past the options).
    /// False with nothing changed for a group of another kind, one of that type already, or one <see cref="WhyNotMulti"/> or
    /// <see cref="WhyNotSingle"/> keeps as it is.
    /// </summary>
    public bool SetGroupType(string groupId, ModGroupType type)
    {
        if (type is not (ModGroupType.Single or ModGroupType.Multi) || FindGroupObject(groupId) is not { } group
            || FindGroupView(groupId) is not { Type: ModGroupType.Single or ModGroupType.Multi } view || view.Type == type
            || (type == ModGroupType.Multi ? WhyNotMulti(view) : WhyNotSingle(view)) != null)
            return false;
        SetOrInsert(group, "Type", type == ModGroupType.Single ? "Single" : "Multi", "Id", "Name");
        if (group["DefaultSettings"] is JValue { Type: JTokenType.Integer } value)
        {
            long settings = (long)value;
            int lowest = settings == 0 ? 0 : System.Numerics.BitOperations.TrailingZeroCount((ulong)settings);
            group["DefaultSettings"] = type == ModGroupType.Multi
                ? view.Options.Count == 0 ? 0 : 1L << (int)Math.Clamp(settings, 0, view.Options.Count - 1)
                : lowest < view.Options.Count ? lowest : 0;
        }
        else if (type == ModGroupType.Multi && group["DefaultSettings"] == null && view.Options.Count > 0)
            SetOrInsert(group, "DefaultSettings", 1L, "Options");
        Touch();
        return true;
    }

    /// <summary>
    /// Whether the option at <paramref name="index"/> of a group is picked by default, as Penumbra reads its default picks: one bit
    /// per option, for a Single group the option's index (the first without one, the last past the end).
    /// </summary>
    public bool IsOptionDefault(ModGroupView group, int index)
    {
        long settings = FindGroupObject(group.Id)?["DefaultSettings"] is JValue { Type: JTokenType.Integer } value ? (long)value : 0;
        return group.Type == ModGroupType.Single
            ? index == Math.Clamp(settings, 0, Math.Max(0, group.Options.Count - 1))
            : index is >= 0 and < 63 && (settings & (1L << index)) != 0;
    }

    /// <summary>
    /// Whether the option at <paramref name="index"/> of a Multi, Combining or Imc group is picked by default: sets or clears its bit of
    /// the group's default picks. In a Single group the option becomes the default pick; it can't be turned off, only another one on.
    /// False with nothing changed for an unknown kind of group, an option it lacks, or one already so.
    /// </summary>
    public bool SetOptionDefault(string groupId, int index, bool on)
    {
        if (FindGroupObject(groupId) is not { } group
            || FindGroupView(groupId) is not { Type: ModGroupType.Single or ModGroupType.Multi or ModGroupType.Combining or ModGroupType.Imc } view
            || index < 0 || index >= view.Options.Count)
            return false;
        if (view.Type == ModGroupType.Single)
        {
            if (!on || IsOptionDefault(view, index))
                return false;
            SetOrInsert(group, "DefaultSettings", index, "Options");
            Touch();
            return true;
        }
        if (index >= 63)
            return false;
        long settings = group["DefaultSettings"] is JValue { Type: JTokenType.Integer } value ? (long)value : 0;
        long now = on ? settings | (1L << index) : settings & ~(1L << index);
        if (now == settings && group["DefaultSettings"] != null)
            return false;
        SetOrInsert(group, "DefaultSettings", now, "Options");
        Touch();
        return true;
    }

    public bool RenameOption(OptionRef option, string name)
    {
        if (option.IsDefault || option.Option.StartsWith("c#", StringComparison.Ordinal)
            || Carrier(option, create: false) is not { } carrier || (string?)carrier["Name"] == name)
            return false;
        SetOrInsert(carrier, "Name", name, "Description", "Files", "FileSwaps", "Manipulations");
        Touch();
        return true;
    }

    /// <summary>The description Penumbra shows for an option ("" for none).</summary>
    public string OptionDescription(OptionRef option)
        => option.IsDefault || option.Option.StartsWith("c#", StringComparison.Ordinal) ? string.Empty
         : (string?)Carrier(option, create: false)?["Description"] ?? string.Empty;

    public bool SetOptionDescription(OptionRef option, string description)
    {
        if (option.IsDefault || option.Option.StartsWith("c#", StringComparison.Ordinal) || Carrier(option, create: false) is not { } carrier)
            return false;
        if (((string?)carrier["Description"] ?? string.Empty) == description)
            return false;
        if (description.Length == 0 && carrier["Description"] != null) carrier.Remove("Description");
        else SetOrInsert(carrier, "Description", description, "Priority", "Files", "FileSwaps", "Manipulations");
        Touch();
        return true;
    }

    /// <summary>The description Penumbra shows for a group ("" for none).</summary>
    public string GroupDescription(string groupId) => (string?)FindGroupObject(groupId)?["Description"] ?? string.Empty;

    /// <summary>Sets a group's description. False with nothing changed when it has that one already or isn't there.</summary>
    public bool SetGroupDescription(string groupId, string description)
    {
        if (FindGroupObject(groupId) is not { } group || GroupDescription(groupId) == description)
            return false;
        SetOrInsert(group, "Description", description, "Image", "Page", "Priority", "DefaultSettings", "Options");
        Touch();
        return true;
    }

    /// <summary>The page Penumbra lists a group on, from 0.</summary>
    public int GroupPage(string groupId) => Check.JsonNumbers.GetInt(FindGroupObject(groupId)?["Page"], 0);

    /// <summary>Sets the page a group is listed on. False with nothing changed when it is there already, for a negative one, or when it isn't there.</summary>
    public bool SetGroupPage(string groupId, int page)
    {
        if (page < 0 || FindGroupObject(groupId) is not { } group || GroupPage(groupId) == page)
            return false;
        SetOrInsert(group, "Page", page, "Priority", "DefaultSettings", "Options");
        Touch();
        return true;
    }

    /// <summary>A group's priority as meta.json has it; 0 when it has none.</summary>
    public int GroupPriority(string groupId) => Check.JsonNumbers.GetInt(FindGroupObject(groupId)?["Priority"], 0);

    /// <summary>An option's priority as meta.json has it (Penumbra reads it in a Multi group); 0 when it has none.</summary>
    public int OptionPriority(OptionRef option)
        => option.IsDefault || option.Option.StartsWith("c#", StringComparison.Ordinal) ? 0
         : Check.JsonNumbers.GetInt(Carrier(option, create: false)?["Priority"], 0);

    /// <summary>Sets a group's priority. False with nothing changed when it has that one already or isn't there.</summary>
    public bool SetGroupPriority(string groupId, int priority)
    {
        if (FindGroupObject(groupId) is not { } group || GroupPriority(groupId) == priority)
            return false;
        SetOrInsert(group, "Priority", priority, "DefaultSettings", "Options");
        Touch();
        return true;
    }

    /// <summary>Sets an option's priority. False with nothing changed when it has that one already or isn't there.</summary>
    public bool SetOptionPriority(OptionRef option, int priority)
    {
        if (option.IsDefault || option.Option.StartsWith("c#", StringComparison.Ordinal) || Carrier(option, create: false) is not { } carrier
            || OptionPriority(option) == priority)
            return false;
        SetOrInsert(carrier, "Priority", priority, "Files", "FileSwaps", "Manipulations");
        Touch();
        return true;
    }

    /// <summary>
    /// Takes an option of a Single or Multi group out, keeping which options are picked by default
    /// pointing at the same ones. <paramref name="moved"/> says where each option that stayed is
    /// addressed now: one addressed by position moves up when an option before it goes.
    /// </summary>
    public bool RemoveOption(OptionRef option, out Dictionary<OptionRef, OptionRef> moved)
    {
        moved = new Dictionary<OptionRef, OptionRef>();
        if (option.IsDefault || FindGroupObject(option.Group) is not { } group || FindGroupView(option.Group) is not { } view
            || view.Type is not (ModGroupType.Single or ModGroupType.Multi) || group["Options"] is not JArray options)
            return false;
        var index = view.Options.FirstOrDefault(o => o.Ref == option)?.Index ?? -1;
        if (index < 0 || index >= options.Count)
            return false;

        moved = Moves(() =>
        {
            options.RemoveAt(index);
            DropDefault(group, view.Type, index);
        });
        MendLinks();
        Touch();
        return true;
    }

    /// <summary>Keeps a group's default picks on the same options once the option at <paramref name="index"/> is out of it.</summary>
    private static void DropDefault(JObject group, ModGroupType type, int index)
    {
        if (group["DefaultSettings"] is not JValue { Type: JTokenType.Integer } value)
            return;
        long settings = (long)value;
        group["DefaultSettings"] = type == ModGroupType.Single
            ? settings == index ? 0 : settings > index ? settings - 1 : settings
            : (settings & ((1L << index) - 1)) | ((settings >> (index + 1)) << index);
    }

    /// <summary>
    /// Moves an option of a Single or Multi group one place up (<paramref name="delta"/> -1) or down (1),
    /// the order players see, keeping which options are picked by default. <paramref name="moved"/> as
    /// for <see cref="RemoveOption"/>: two options addressed by position trade addresses.
    /// </summary>
    public bool MoveOption(OptionRef option, int delta, out Dictionary<OptionRef, OptionRef> moved)
    {
        moved = new Dictionary<OptionRef, OptionRef>();
        if (option.IsDefault || delta is not (1 or -1) || FindGroupObject(option.Group) is not { } group || FindGroupView(option.Group) is not { } view
            || view.Type is not (ModGroupType.Single or ModGroupType.Multi) || group["Options"] is not JArray options)
            return false;
        int index = view.Options.FirstOrDefault(o => o.Ref == option)?.Index ?? -1;
        int to = index + delta;
        if (index < 0 || index >= options.Count || to < 0 || to >= options.Count)
            return false;

        moved = Moves(() =>
        {
            var carrier = options[index];
            options.RemoveAt(index);
            options.Insert(to, carrier);
            if (group["DefaultSettings"] is not JValue { Type: JTokenType.Integer } value)
                return;
            long settings = (long)value;
            if (view.Type == ModGroupType.Single)
                group["DefaultSettings"] = settings == index ? to : settings == to ? index : settings;
            else if (((settings >> index) & 1) != ((settings >> to) & 1))
                group["DefaultSettings"] = settings ^ ((1L << index) | (1L << to));
        });
        Touch();
        return true;
    }

    /// <summary>Moves a group one place up or down among the mod's groups; <paramref name="moved"/> as for <see cref="MoveOption"/>.</summary>
    public bool MoveGroup(string groupId, int delta, out Dictionary<OptionRef, OptionRef> moved)
    {
        moved = new Dictionary<OptionRef, OptionRef>();
        if (delta is not (1 or -1) || Root[GroupsKey] is not JArray groups || FindGroupObject(groupId) is not { } group)
            return false;
        int index = groups.IndexOf(group), to = index + delta;
        if (index < 0 || to < 0 || to >= groups.Count)
            return false;

        moved = Moves(() =>
        {
            groups.RemoveAt(index);
            groups.Insert(to, group);
        });
        Touch();
        return true;
    }

    /// <summary>
    /// Moves an option of a Single or Multi group to the end of another one, with everything it holds:
    /// taken out as <see cref="RemoveOption"/> does, and added as <see cref="AddOptionObject"/> does (with
    /// an id when that group's options have ids, its own when it has one). Returns it at its new address, or
    /// null with nothing changed when either is gone or the group has no room. <paramref name="moved"/>
    /// as for <see cref="RemoveOption"/>, the moved option included.
    /// </summary>
    public OptionRef? MoveOptionInto(OptionRef option, string groupId, out Dictionary<OptionRef, OptionRef> moved)
    {
        moved = new Dictionary<OptionRef, OptionRef>();
        if (option.IsDefault || FindGroupObject(option.Group) is not { } from || FindGroupView(option.Group) is not { } fromView
            || fromView.Type is not (ModGroupType.Single or ModGroupType.Multi) || from["Options"] is not JArray options
            || FindGroupObject(groupId) is not { } into || FindGroupView(groupId) is not { } intoView
            || intoView.Type is not (ModGroupType.Single or ModGroupType.Multi) || ReferenceEquals(from, into) || !TakesOptions(intoView))
            return null;
        int index = fromView.Options.FirstOrDefault(o => o.Ref == option)?.Index ?? -1;
        if (index < 0 || index >= options.Count || options[index] is not JObject carrier)
            return null;

        moved = Moves(() =>
        {
            options.RemoveAt(index);
            DropDefault(from, fromView.Type, index);
            if (into["Options"] is not JArray target)
            {
                target = new JArray();
                SetOrInsert(into, "Options", target);
            }
            bool ids = target.Count > 0 ? target.OfType<JObject>().Any(o => o["Id"] != null) : into["Id"] != null;
            var own = (string?)carrier["Id"];
            bool taken = own != null && target.OfType<JObject>().Any(o => string.Equals((string?)o["Id"], own, StringComparison.OrdinalIgnoreCase));
            if (!ids || taken)
                carrier.Remove("Id");
            if (ids && carrier["Id"] == null)
                carrier.AddFirst(new JProperty("Id", Guid.NewGuid().ToString()));
            target.Add(carrier);
        });
        MendLinks();
        Touch();
        return CarrierObjects().First(c => ReferenceEquals(c.Obj, carrier)).Ref;
    }

    /// <summary>Takes a group out; <paramref name="moved"/> as for <see cref="RemoveOption"/> (a group addressed by position moves up).</summary>
    public bool RemoveGroup(string id, out Dictionary<OptionRef, OptionRef> moved)
    {
        moved = new Dictionary<OptionRef, OptionRef>();
        var existing = FindGroupObject(id);
        if (existing == null)
            return false;
        moved = Moves(existing.Remove);
        MendLinks();
        Touch();
        return true;
    }

    /// <summary>Runs a structural edit and says how the address of each option that survived it changed.</summary>
    private Dictionary<OptionRef, OptionRef> Moves(Action edit)
    {
        var before = CarrierObjects();
        edit();
        var after = new Dictionary<JObject, OptionRef>(ReferenceEqualityComparer.Instance);
        foreach (var (obj, now) in CarrierObjects())
            after[obj] = now;
        var moved = new Dictionary<OptionRef, OptionRef>();
        foreach (var (obj, was) in before)
            if (after.TryGetValue(obj, out var now) && now != was)
                moved[was] = now;
        return moved;
    }

    /// <summary>Every option and Combining container object, with how it is addressed now.</summary>
    private List<(JObject Obj, OptionRef Ref)> CarrierObjects()
    {
        var result = new List<(JObject, OptionRef)>();
        if (Root[GroupsKey] is not JArray groups)
            return result;
        for (int gi = 0; gi < groups.Count; gi++)
        {
            if (groups[gi] is not JObject g)
                continue;
            var gid = GroupId(g, gi);
            if (g["Options"] is JArray opts)
                for (int oi = 0; oi < opts.Count; oi++)
                    if (opts[oi] is JObject o)
                        result.Add((o, new OptionRef(gid, OptionId(o, oi))));
            if (g["Containers"] is JArray containers)
                for (int ci = 0; ci < containers.Count; ci++)
                    if (containers[ci] is JObject c)
                        result.Add((c, new OptionRef(gid, $"c#{ci}")));
        }
        return result;
    }

    /// <summary>The files one option (or the default files) carries: game path → path in the mod folder.</summary>
    public IEnumerable<(string GamePath, string RelPath)> FilesOf(OptionRef option)
    {
        if (Carrier(option, create: false)?["Files"] is not JObject files)
            yield break;
        foreach (var p in files.Properties())
            if (p.Value.Type == JTokenType.String)
                yield return (p.Name, (string)p.Value!);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Manipulations
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// What a manipulation is about, independent of its value: its type and every field but the
    /// entry. Fields at their default (0, "Unknown", empty) are left out, since Penumbra omits them
    /// and other tools write them — both spellings name the same entry.
    /// </summary>
    public static string IdentityOf(JObject manipulation)
    {
        var sb = new StringBuilder((string?)manipulation["Type"] ?? "?");
        if (manipulation["Manipulation"] is JObject m)
        {
            foreach (var p in m.Properties().Where(p => p.Name != "Entry").OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                var v = p.Value.Type is JTokenType.Object or JTokenType.Array ? p.Value.ToString(Formatting.None) : p.Value.ToString();
                if (v is "0" or "" or "Unknown" or "False")
                    continue;
                sb.Append('|').Append(p.Name).Append('=').Append(v);
            }
        }
        return sb.ToString();
    }

    public IEnumerable<JObject> Manipulations(OptionRef option)
        => Carrier(option, create: false)?["Manipulations"] is JArray manips ? manips.OfType<JObject>() : Enumerable.Empty<JObject>();

    public JObject? FindManipulation(OptionRef option, string identity)
        => Manipulations(option).FirstOrDefault(m => IdentityOf(m) == identity);

    /// <summary>Adds a manipulation to an option, or replaces the one about the same entry in place.</summary>
    public void UpsertManipulation(OptionRef option, JObject manipulation)
    {
        var carrier = Carrier(option, create: true) ?? throw new InvalidOperationException($"Option {option} does not exist in this mod.");
        var manips = carrier["Manipulations"] as JArray;
        if (manips == null)
        {
            manips = new JArray();
            SetOrInsert(carrier, "Manipulations", manips);
        }

        var identity = IdentityOf(manipulation);
        var existing = manips.OfType<JObject>().FirstOrDefault(m => IdentityOf(m) == identity);
        if (existing != null)
        {
            if (JToken.DeepEquals(existing, manipulation))
                return;
            existing.Replace(manipulation);
        }
        else
        {
            manips.Add(manipulation);
        }
        Touch();
    }

    public bool RemoveManipulation(OptionRef option, string identity)
    {
        var existing = Manipulations(option).FirstOrDefault(m => IdentityOf(m) == identity);
        if (existing == null)
            return false;
        existing.Remove();
        Touch();
        return true;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Helpers
    // ─────────────────────────────────────────────────────────────────────────

    private void Touch()
    {
        Revision++;
        _groups = null;
    }

    /// <summary>
    /// Sets <paramref name="key"/> on <paramref name="obj"/>. A key that exists keeps its place; a new
    /// one goes in front of the first of <paramref name="before"/> present (so descriptive fields stay
    /// above the file lists, the way Penumbra orders them), else at the end.
    /// </summary>
    private static void SetOrInsert(JObject obj, string key, JToken value, params string[] before)
    {
        var existing = obj.Property(key, StringComparison.Ordinal);
        if (existing != null)
        {
            existing.Value = value;
            return;
        }

        foreach (var anchor in before)
        {
            var prop = obj.Property(anchor, StringComparison.Ordinal);
            if (prop != null)
            {
                prop.AddBeforeSelf(new JProperty(key, value));
                return;
            }
        }
        obj.Add(key, value);
    }
}

/// <summary>Stable ids for groups and options this plugin writes, so every update keeps the user's choices.</summary>
internal static class MetaIds
{
    /// <summary>
    /// A stable id for a child of <paramref name="parent"/>: the same parent and key always give the
    /// same id, so a rebuilt mod gives the same group and option the same id and Penumbra keeps the
    /// option the user picked.
    /// </summary>
    public static Guid Derive(Guid parent, string key)
    {
        var bytes = Encoding.UTF8.GetBytes($"{parent:N}/{key}");
        var hash  = SHA256.HashData(bytes);
        return new Guid(hash.AsSpan(0, 16));
    }
}
