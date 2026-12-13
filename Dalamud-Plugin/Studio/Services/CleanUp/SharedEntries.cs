using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.CleanUp;

/// <summary>An entry every option of a group has, moved to the default files: how many options shared it and how many keep their own.</summary>
internal sealed record SharedHoist(string Key, string Label, string Group, int Shared, int Options, int KeepOwn);

/// <summary>An option's entry that only repeated what applies beneath it, removed.</summary>
internal sealed record SharedRemoval(string Key, string Label, string Group, string Option);

/// <summary>What <see cref="SharedEntries.Run"/> changed, and how many shared entries stay because moving them would change something.</summary>
internal sealed record SharedEdits(IReadOnlyList<SharedHoist> Hoists, IReadOnlyList<SharedRemoval> Removals, int Stay, string Fingerprint)
{
    public bool Empty => Hoists.Count == 0 && Removals.Count == 0;

    /// <summary>The edits as steps, to make them again on another copy of the same meta.json.</summary>
    internal IReadOnlyList<Action<PenumbraModMeta>> Steps { get; init; } = Array.Empty<Action<PenumbraModMeta>>();

    /// <summary>Why some shared entries were left alone (unreadable manipulations, a variant group's own file), for checks against real mods.</summary>
    internal IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

/// <summary>
/// The edits, then the files: one copy per content, each where Penumbra keeps its first mapping. <see cref="Unused"/> files
/// nothing uses go too; <see cref="FilesStaying"/> files stay where they are because another file has their place.
/// </summary>
internal sealed record SharedPlan(SharedEdits Edits, LocationPlan Files, ContentIndex Content, int FilesToMove, int Merges, int Unused, int FilesStaying)
{
    /// <summary>Nothing to do: no entry to move or remove, and no file to move, merge or remove (a run that left a held file has some).</summary>
    public bool Empty => Edits.Empty && !HasFileWork;

    public bool HasFileWork => FilesToMove > 0 || Merges > 0 || Unused > 0;

    /// <summary>The default files and groups the plan was made from (<see cref="SharedEntries.MetaHash"/>): an apply refuses once they changed.</summary>
    public string MetaHash { get; init; } = string.Empty;
}

/// <summary>
/// What <see cref="SharedEntries.ApplyAsync"/> did; <see cref="Problem"/> set when it changed nothing (or put everything back).
/// <see cref="Locked"/> files stayed because a program held them (<see cref="Holder"/> the first one's), <see cref="Blocked"/>
/// because another file had their place.
/// </summary>
internal sealed record SharedResult(int Hoisted, int Removed, int FilesMoved, int Merged, int Unused, long Freed, int Locked, string? Holder, int Blocked,
    int Pending, string? Problem);

/// <summary>
/// Moves what every option of a pick-one group shares into the default files, drops option entries that only repeat
/// what always applies beneath them, then gives every content one file where Penumbra keeps it. Every step keeps what
/// Penumbra resolves the same for every pick of options: first writer wins (files and swaps share one key per game path,
/// each manipulation has its own), groups by descending priority, the later group on a tie, the default files last.
/// Files other programs hold are waited for a little and else left where they are. Dalamud-free.
/// </summary>
internal static class SharedEntries
{
    /// <summary>Why an apply refuses when the mod no longer gives the plan it was shown.</summary>
    public const string ChangedMessage = "Something changed since the list was made. Look again.";

    /// <summary>Why an apply stopped with a file it couldn't put back: the backups have it.</summary>
    public const string PartWay = "The change stopped part-way. Restore it from the backups.";

    /// <summary>The key of a file or swap: its game path.</summary>
    public static string FileKey(string gamePath) => "f:" + PathNormalizer.GamePath(gamePath);

    /// <summary>
    /// The key of a manipulation: what Penumbra takes it to be about, for one written the way its mod loader reads it
    /// (<see cref="MetaManipulations.PenumbraKey"/>); "m:?" and its identity as written for any other, which is unreadable
    /// and keeps every manipulation of its option, the default files or a group below where it is.
    /// </summary>
    public static string MetaKey(JObject manipulation)
        => "m:" + (MetaManipulations.PenumbraKey(manipulation) ?? "?" + PenumbraModMeta.IdentityOf(manipulation));

    // ── The plan ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Plans against <paramref name="meta"/> (a copy: it is changed as <see cref="Run"/> changes it), its byte-identical
    /// files found on disk, then the files' new places, without the moves into a place another file keeps.
    /// </summary>
    public static SharedPlan Scan(PenumbraModMeta meta, string folder, IReadOnlySet<string> ledgerRelKeys, SidecarGuard guard, CancellationToken token)
    {
        var hash = MetaHash(meta);
        var content = ContentIndex.Build(meta, folder, ledgerRelKeys, token);
        var edits = Run(meta, folder, content.Of, guard, ledgerRelKeys);
        // The files are planned even without edits: a run that left a held file where it was finishes on the next one.
        var files = FileLocations.Plan(meta, folder, ledgerRelKeys, content.Of);

        // As the apply fills the places: one holding other bytes only once the file there has moved out.
        var released = files.Obsolete.Select(PathNormalizer.RelKey).ToHashSet(StringComparer.Ordinal);
        var moved = new HashSet<string>(StringComparer.Ordinal);
        var refused = new HashSet<string>(StringComparer.Ordinal);
        int filesToMove = 0, merges = 0;
        foreach (var target in FillOrder(files))
        {
            token.ThrowIfCancellationRequested();
            var sources = Sources(target);
            var targetPath = ModPaths.Resolve(folder, target.First().ToRel);
            var exists = File.Exists(targetPath);
            var replace = exists && !SameBytesOrFalse(ModPaths.Resolve(folder, sources[0]), targetPath);
            if (replace && !(released.Contains(target.Key) && moved.Contains(target.Key)))
            {
                refused.Add(target.Key);
                continue;
            }
            filesToMove += exists && !replace ? 0 : 1;
            merges += sources.Count + (exists && !replace ? 1 : 0) - 1;
            moved.UnionWith(sources.Select(PathNormalizer.RelKey));
        }

        var staying = 0;
        if (refused.Count > 0)
        {
            var stays = files.Moves.Where(m => refused.Contains(PathNormalizer.RelKey(m.ToRel))).Select(m => PathNormalizer.RelKey(m.FromRel))
                .ToHashSet(StringComparer.Ordinal);
            staying = stays.Count;
            files = new LocationPlan(files.Moves.Where(m => !refused.Contains(PathNormalizer.RelKey(m.ToRel))).ToList(),
                files.Obsolete.Where(o => !stays.Contains(PathNormalizer.RelKey(o))).ToList());
        }
        var sourceKeys = files.Moves.Select(m => PathNormalizer.RelKey(m.FromRel)).ToHashSet(StringComparer.Ordinal);
        var unused = files.Obsolete.Count(o => !sourceKeys.Contains(PathNormalizer.RelKey(o)));
        return new SharedPlan(edits, files, content, filesToMove, merges, unused, staying) { MetaHash = hash };
    }

    /// <summary>A hash of the default files and the groups (every option's files, swaps and manipulations, priorities and settings) as they are.</summary>
    internal static string MetaHash(PenumbraModMeta meta)
    {
        var text = (meta.Root["DefaultData"]?.ToString(Formatting.None) ?? "-") + "\n" + (meta.Root["Groups"]?.ToString(Formatting.None) ?? "-");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// The new places in the order they are filled: the place a file moves to before the place it leaves, so a place an
    /// old file holds is free (its bytes copied out and backed up) when its turn comes. In a cycle a place comes before
    /// the one it waits for, and is refused.
    /// </summary>
    internal static List<IGrouping<string, LocationMove>> FillOrder(LocationPlan files)
    {
        var targets = files.Moves.GroupBy(m => PathNormalizer.RelKey(m.ToRel)).ToList();
        var byKey = targets.ToDictionary(t => t.Key, StringComparer.Ordinal);
        var outOf = files.Moves.GroupBy(m => PathNormalizer.RelKey(m.FromRel))
            .ToDictionary(g => g.Key, g => g.Select(m => PathNormalizer.RelKey(m.ToRel)).Distinct().ToList(), StringComparer.Ordinal);
        var order = new List<IGrouping<string, LocationMove>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Visit(IGrouping<string, LocationMove> target)
        {
            if (!seen.Add(target.Key))
                return;
            if (outOf.TryGetValue(target.Key, out var next))
                foreach (var key in next)
                    if (byKey.TryGetValue(key, out var after))
                        Visit(after);
            order.Add(target);
        }
        foreach (var target in targets)
            Visit(target);
        return order;
    }

    private static List<string> Sources(IGrouping<string, LocationMove> target)
        => target.GroupBy(m => PathNormalizer.RelKey(m.FromRel)).Select(g => g.First().FromRel).ToList();

    private static bool SameBytesOrFalse(string first, string second)
    {
        try
        {
            return FileLocations.SameBytes(first, second);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Makes the edits in <paramref name="meta"/> and says what they were. Hoists first, one at a time, each checked
    /// against the mod as the ones before left it: a key every option of a Single group has (no conditions, no attribute
    /// group) goes to the default files with the value most of its options use, when at least two do and every group
    /// ranked below it that touches the key has that value wherever it has it. Those options lose their entry, the others
    /// keep theirs. Then repeated copies: an entry of a Single or Multi group the default files have with the same value,
    /// with every group below agreeing (and the rest of a Multi group too), goes. "The same value" is the same game path
    /// for a swap, the same JSON for a manipulation, and the same file or one with the same bytes
    /// (<paramref name="contentOf"/>) for a file. Entries something set up here depends on (<paramref name="guard"/>), files
    /// this plugin wrote, a variant group's own file, and anything Penumbra might read some other way are never touched.
    /// </summary>
    public static SharedEdits Run(PenumbraModMeta meta, string folder, Func<string, string> contentOf, SidecarGuard guard, IReadOnlySet<string> ledgerRelKeys)
    {
        var model = CheckModel.Build(meta, folder);
        var json = meta.Root["Groups"] as JArray;
        var views = meta.Groups;
        Reading ReadCells(JObject? root) => Read(root);

        var groups = new List<Group>();
        foreach (var view in views)
        {
            var carriers = model.Containers.Where(c => !c.IsDefault && c.GroupIndex == view.Index).Select(c => new Carrier(c, ReadCells)).ToList();
            // Edits go through the group's and option's ids: one shared with another group or option would edit that one too.
            var addressable = views.Count(v => string.Equals(v.Id, view.Id, StringComparison.OrdinalIgnoreCase)) == 1
                              && carriers.Select(c => c.Ref).Distinct().Count() == carriers.Count;
            var groupJson = json?[view.Index] as JObject;
            groups.Add(new Group(view, JsonNumbers.GetInt(groupJson?["Priority"], 0), carriers, addressable && OptionMove.TakesMoves(meta, view.Id),
                VariantSource(groupJson)));
        }
        var defaults = ReadCells(meta.Root["DefaultData"] as JObject);

        bool Same(Cell a, Cell b) => a.Kind == b.Kind && a.Kind switch
        {
            CellKind.File         => contentOf(a.Value) == contentOf(b.Value),
            CellKind.Swap         => PathNormalizer.SameGamePath(a.Value, b.Value),
            CellKind.Manipulation => JToken.DeepEquals(a.Json, b.Json),
            _                     => false,
        };
        // The sidecar names a manipulation by its identity as written.
        bool Guarded(OptionRef option, string key, Cell? cell)
            => guard.Has(option, key) || cell is { Kind: CellKind.Manipulation } && guard.Has(option, "m:" + cell.Name);
        bool Touchable(OptionRef option, string key, Cell cell)
            => !Guarded(option, key, cell) && !(cell.Kind == CellKind.File && FileLocations.Protected(cell.Value, ledgerRelKeys));
        // The default files' other manipulation with the same identity as written (another entry to Penumbra) would be replaced by it.
        bool IdentityTaken(string key, Cell cell)
            => cell.Kind == CellKind.Manipulation && defaults.Cells.Any(d => d.Key != key && d.Value.Name == cell.Name && IsMeta(d.Key));
        // What every group ranked below says for a key, wherever it says anything, is the value.
        bool BelowAgrees(Group above, string key, Cell value)
        {
            foreach (var other in groups)
            {
                if (ReferenceEquals(other, above) || !other.Below(above))
                    continue;
                if (other.View.Type == ModGroupType.Unknown || other.View.Type == ModGroupType.Imc && IsImc(key))
                    return false;
                foreach (var carrier in other.Carriers)
                    if (IsMeta(key) && carrier.Cells.OddMeta || carrier.Cells.Cells.TryGetValue(key, out var cell) && !Same(cell, value))
                        return false;
            }
            return true;
        }
        bool OddBelow(Group above) => groups.Any(other => !ReferenceEquals(other, above) && other.Below(above) && other.Carriers.Any(c => c.Cells.OddMeta));
        string Describe(Cell cell) => cell.Kind switch
        {
            CellKind.File         => $"{contentOf(cell.Value)}>{PathNormalizer.RelKey(cell.Value)}",
            CellKind.Swap         => PathNormalizer.GamePath(cell.Value),
            CellKind.Manipulation => cell.Json!.ToString(Formatting.None),
            _                     => "?",
        };

        var hoists = new List<SharedHoist>();
        var removals = new List<SharedRemoval>();
        var steps = new List<Action<PenumbraModMeta>>();
        void Do(Action<PenumbraModMeta> step)
        {
            step(meta);
            steps.Add(step);
        }
        var print = new StringBuilder();
        var notes = new List<string>();
        int stay = 0;

        // Lowest ranked first: what a group moves down is then already there for the groups above it.
        foreach (var group in groups.Where(g => g.View.Type == ModGroupType.Single && g.Movable && g.Carriers.Count >= 2
                                                && g.Carriers.All(c => !c.Container.HasCondition))
                     .OrderBy(g => g.Priority).ThenBy(g => g.View.Index))
        {
            foreach (var key in group.Carriers[0].Cells.Order.ToList())
            {
                // A variant group this plugin made finds itself by its file in an option.
                if (!group.Carriers.All(c => c.Cells.Cells.ContainsKey(key)))
                    continue;
                if (key == group.VariantSource)
                {
                    notes.Add($"variant guard: {group.View.Name} keeps {key[2..]} in its options");
                    continue;
                }
                var cells = group.Carriers.Select(c => c.Cells.Cells[key]).ToList();
                if (cells.Any(c => c.Kind == CellKind.Unreadable))
                {
                    if (IsMeta(key))
                        notes.Add($"unreadable manipulation: {group.View.Name}: {key[2..]}");
                    continue;
                }
                // The value most options use; on a tie, the earliest option's.
                int best = 0, bestCount = 0;
                for (int i = 0; i < cells.Count; i++)
                {
                    var count = cells.Count(c => Same(c, cells[i]));
                    if (count > bestCount)
                        (best, bestCount) = (i, count);
                }
                if (bestCount < 2)
                    continue;
                var value = cells[best];
                var holders = group.Carriers.Where(c => Same(c.Cells.Cells[key], value)).ToList();
                var below = defaults.Cells.GetValueOrDefault(key);
                if (holders.Any(c => !Touchable(c.Ref, key, c.Cells.Cells[key])) || Guarded(OptionRef.Default, key, below) || Guarded(OptionRef.Default, key, value)
                    || IdentityTaken(key, value)
                    || below is { Kind: CellKind.File } && FileLocations.Protected(below.Value, ledgerRelKeys)
                    || IsMeta(key) && (defaults.OddMeta || group.Carriers.Any(c => c.Cells.OddMeta)) || !BelowAgrees(group, key, value))
                {
                    if (IsMeta(key) && (defaults.OddMeta || group.Carriers.Any(c => c.Cells.OddMeta) || OddBelow(group)))
                        notes.Add($"unreadable manipulations block: {group.View.Name}: {key[2..]}");
                    stay += holders.Count;
                    continue;
                }

                // The group always had the key, so whatever the default files had there never applied: it is replaced.
                Do(m => ClearDefault(m, key));
                var (valueName, valueText) = (value.Name, value.Value);
                switch (value.Kind)
                {
                    case CellKind.File: Do(m => m.SetFile(OptionRef.Default, valueName, valueText)); break;
                    case CellKind.Swap: Do(m => m.SetSwap(OptionRef.Default, valueName, valueText)); break;
                    default:
                        var manipulation = (JObject)value.Json!.DeepClone();
                        Do(m => m.UpsertManipulation(OptionRef.Default, (JObject)manipulation.DeepClone()));
                        break;
                }
                foreach (var holder in holders)
                {
                    var (option, cell) = (holder.Ref, holder.Cells.Cells[key]);
                    Do(m => Remove(m, option, cell));
                    holder.Read();
                }
                defaults = ReadCells(meta.Root["DefaultData"] as JObject);
                hoists.Add(new SharedHoist(key, Label(value), group.View.Name, holders.Count, group.Carriers.Count, group.Carriers.Count - holders.Count));
                print.Append($"H|{group.View.Index}|{key}|{Describe(value)}|{string.Join(",", holders.Select(h => h.Ref.Serialize()))}\n");
            }
        }

        foreach (var group in groups.Where(g => g.View.Type is ModGroupType.Single or ModGroupType.Multi && g.Movable))
        {
            foreach (var carrier in group.Carriers.Where(c => !c.Container.HasCondition))
            {
                foreach (var key in carrier.Cells.Order.ToList())
                {
                    if (!carrier.Cells.Cells.TryGetValue(key, out var cell) || cell.Kind == CellKind.Unreadable
                        || !defaults.Cells.TryGetValue(key, out var below) || !Same(cell, below))
                        continue;
                    if (key == group.VariantSource)
                    {
                        notes.Add($"variant guard: {group.View.Name} / {meta.OptionName(carrier.Ref)} keeps {key[2..]}");
                        continue;
                    }
                    if (!Touchable(carrier.Ref, key, cell) || !Touchable(OptionRef.Default, key, below) || !BelowAgrees(group, key, below)
                        || IsMeta(key) && (carrier.Cells.OddMeta || defaults.OddMeta))
                        continue;
                    // In a Multi group the next option on takes over: it has to say the same.
                    if (group.View.Type == ModGroupType.Multi
                        && group.Carriers.Any(o => !ReferenceEquals(o, carrier)
                                                   && (IsMeta(key) && o.Cells.OddMeta || o.Cells.Cells.TryGetValue(key, out var other) && !Same(other, below))))
                        continue;
                    var option = carrier.Ref;
                    Do(m => Remove(m, option, cell));
                    carrier.Read();
                    removals.Add(new SharedRemoval(key, Label(cell), group.View.Name, meta.OptionName(carrier.Ref)));
                    print.Append($"R|{carrier.Ref.Serialize()}|{key}|{Describe(cell)}\n");
                }
            }
        }
        print.Append($"S|{stay}");
        return new SharedEdits(hoists, removals, stay, print.ToString()) { Steps = steps, Notes = notes };
    }

    private static bool IsMeta(string key) => key.StartsWith("m:", StringComparison.Ordinal);

    private static bool IsImc(string key)
        => IsMeta(key) && key[2..].Split('|')[0].Equals("Imc", StringComparison.OrdinalIgnoreCase);

    /// <summary>The key of the file a variant group this plugin made is about ("... -> game path" in its description), or null.</summary>
    private static string? VariantSource(JObject? group)
    {
        if ((string?)group?["Description"] is not { } description
            || !description.StartsWith(global::InstantEdit.Services.PenumbraMods.ModOptionGroups.VariantGroupDescriptionPrefix, StringComparison.Ordinal))
            return null;
        var arrow = description.LastIndexOf(" -> ", StringComparison.Ordinal);
        return arrow < 0 ? null : FileKey(description[(arrow + 4)..].Trim());
    }

    private static string Label(Cell cell) => cell.Kind == CellKind.Manipulation
        ? MetaManipulations.Parse(cell.Json!).Description
        : Path.GetFileName(cell.Name.Replace('\\', '/'));

    /// <summary>Takes everything the default files have at a key out: files and swaps in any spelling, every manipulation about it.</summary>
    private static void ClearDefault(PenumbraModMeta meta, string key)
    {
        if (IsMeta(key))
        {
            // Every spelling Penumbra reads as this entry; none shares its identity as written with another entry (else nothing moves).
            while (meta.Manipulations(OptionRef.Default).FirstOrDefault(m => MetaKey(m) == key) is { } spelled
                   && meta.RemoveManipulation(OptionRef.Default, PenumbraModMeta.IdentityOf(spelled))) { }
            return;
        }
        if (meta.Root["DefaultData"] is not JObject data)
            return;
        if (data["Files"] is JObject files)
            foreach (var name in files.Properties().Select(p => p.Name).Where(n => FileKey(n) == key).ToList())
                meta.RemoveFile(OptionRef.Default, name);
        if (data["FileSwaps"] is JObject swaps)
            foreach (var name in swaps.Properties().Select(p => p.Name).Where(n => FileKey(n) == key).ToList())
                meta.RemoveSwap(OptionRef.Default, name);
    }

    private static void Remove(PenumbraModMeta meta, OptionRef option, Cell cell)
    {
        switch (cell.Kind)
        {
            case CellKind.File:         meta.RemoveFile(option, cell.Name); break;
            case CellKind.Swap:         meta.RemoveSwap(option, cell.Name); break;
            case CellKind.Manipulation: meta.RemoveManipulation(option, cell.Name); break;
        }
    }

    private enum CellKind { File, Swap, Manipulation, Unreadable }

    /// <summary>
    /// What one option says at one key. <see cref="Name"/> is the game path as spelled (the identity for a manipulation),
    /// <see cref="Value"/> the file or the swap's target. Unreadable: anything Penumbra might take some other way than
    /// read here (a value that is not text or leaves the mod, a file and a swap at one path, one entry twice in an option,
    /// a manipulation <see cref="MetaManipulations.PenumbraKey"/> can't read, two in an option with one identity as written
    /// or one key).
    /// </summary>
    private sealed record Cell(CellKind Kind, string Name, string Value, JObject? Json);

    /// <summary>One option's cells, in order; <see cref="OddMeta"/> when one of its manipulations is unreadable.</summary>
    private sealed record Reading(Dictionary<string, Cell> Cells, List<string> Order, bool OddMeta);

    private static Reading Read(JObject? root)
    {
        var cells = new Dictionary<string, Cell>(StringComparer.Ordinal);
        var order = new List<string>();
        var oddMeta = false;
        void Put(string key, Cell cell)
        {
            if (cells.TryAdd(key, cell))
                order.Add(key);
            else
                cells[key] = cell with { Kind = CellKind.Unreadable };
        }

        if (root?["Files"] is JObject files)
            foreach (var p in files.Properties())
                Put(FileKey(p.Name), p.Value.Type == JTokenType.String && PathNormalizer.IsSafeRel((string)p.Value!) && IsGamePath(p.Name)
                    ? new Cell(CellKind.File, p.Name, (string)p.Value!, null)
                    : new Cell(CellKind.Unreadable, p.Name, string.Empty, null));
        if (root?["FileSwaps"] is JObject swaps)
            foreach (var p in swaps.Properties())
                Put(FileKey(p.Name), p.Value.Type == JTokenType.String && IsGamePath(p.Name)
                    ? new Cell(CellKind.Swap, p.Name, (string)p.Value!, null)
                    : new Cell(CellKind.Unreadable, p.Name, string.Empty, null));
        // Penumbra's loader turns down a list that isn't one, or holds anything but entries.
        if (root?["Manipulations"] is { } listed && (listed is JArray list ? list.Any(m => m is not JObject) : listed.Type != JTokenType.Null))
            oddMeta = true;
        if (root?["Manipulations"] is JArray manipulations)
        {
            // Taken out of an option by their identity as written: two sharing one can't be told apart there.
            var written = manipulations.OfType<JObject>().GroupBy(PenumbraModMeta.IdentityOf, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            foreach (var m in manipulations.OfType<JObject>())
            {
                var identity = PenumbraModMeta.IdentityOf(m);
                var key = MetaKey(m);
                var readable = !key.StartsWith("m:?", StringComparison.Ordinal) && written[identity] == 1;
                oddMeta |= !readable;
                Put(key, new Cell(readable ? CellKind.Manipulation : CellKind.Unreadable, identity, string.Empty, m));
            }
        }
        return new Reading(cells, order, oddMeta || cells.Any(c => IsMeta(c.Key) && c.Value.Kind == CellKind.Unreadable));
    }

    /// <summary>A key Penumbra takes as a game path (as <see cref="CheckModel"/> reads it).</summary>
    private static bool IsGamePath(string name)
    {
        var trimmed = name.Replace('\\', '/').TrimStart('/');
        return trimmed.Length > 0 && trimmed.Split('/').All(segment => segment is not ("" or "." or ".."));
    }

    private sealed class Carrier
    {
        private readonly Func<JObject?, Reading> _read;

        public Carrier(CheckContainer container, Func<JObject?, Reading> read)
        {
            Container = container;
            _read = read;
            Cells = read(container.Root);
        }

        public CheckContainer Container { get; }
        public OptionRef Ref => Container.Option;
        public Reading Cells { get; private set; }

        public void Read() => Cells = _read(Container.Root);
    }

    /// <param name="Movable">A Single or Multi group, not an attribute group, addressed by ids of its own: entries may leave it.</param>
    /// <param name="VariantSource">For a variant group this plugin made, the key of the file it is about.</param>
    private sealed record Group(ModGroupView View, int Priority, List<Carrier> Carriers, bool Movable, string? VariantSource)
    {
        /// <summary>Whether Penumbra applies <paramref name="other"/> first: a higher priority, or the same and later in the list.</summary>
        public bool Below(Group other) => Priority != other.Priority ? Priority < other.Priority : View.Index < other.View.Index;
    }

    // ── Applying ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Makes the plan's edits and file moves as one operation. Old files are backed up first, then every new place is
    /// filled (a place an old file holds once that file's bytes have moved out), each from a file another program doesn't
    /// hold: a held file is waited for, from <paramref name="budget"/>, then left where it is with its mappings. Then
    /// meta.json is planned again from a copy taken now (a mod that no longer gives the same plan is left alone), backed up
    /// and written once, and Penumbra reloads the mod, everything put back if it won't. Old files go last, only when they
    /// are as they were backed up; one still held is deleted later. <paramref name="log"/> hears of every file found held,
    /// and by whom.
    /// </summary>
    /// <param name="onOwnerThread">Runs an action on the thread that owns <paramref name="project"/>; inline when null.</param>
    public static async Task<SharedResult> ApplyAsync(ModProject project, SharedPlan plan, ModBackupStore backups, string cacheRoot, IModReloader penumbra,
        StudioSettings settings, CancellationToken token, Func<Action, Task>? onOwnerThread = null, LockBudget? budget = null, Action<string>? log = null)
    {
        // Back on the pool after it, also when it throws: the files are read and written there, never on the owner's thread.
        async Task OnOwner(Action action)
        {
            if (onOwnerThread is null)
            {
                action();
                return;
            }
            try
            {
                await onOwnerThread(action).ConfigureAwait(false);
            }
            finally
            {
                await new ToPool();
            }
        }
        static SharedResult Failed(string problem) => new(0, 0, 0, 0, 0, 0, 0, null, 0, 0, problem);

        budget ??= LockBudget.Standard();
        var folder = project.FolderPath;
        var name = project.FolderName;
        await PendingCleanup.RetryAsync(settings, _ => false, token, folder).ConfigureAwait(false);
        if (plan.Empty)
            return new SharedResult(0, 0, 0, 0, 0, 0, 0, null, 0, 0, null);

        // Files that changed since the scan count as identical to nothing; read from their size and time, so a held file is fine.
        var content = plan.Content.Recheck(folder);
        var holders = new Dictionary<string, string>(StringComparer.Ordinal);
        void Held(string relPath)
        {
            var key = PathNormalizer.RelKey(relPath);
            if (holders.ContainsKey(key))
                return;
            string? who = null;
            try { who = FileLockers.Describe(ModPaths.Resolve(folder, relPath)); }
            catch (ArgumentException) { }
            holders[key] = who ??= "another program";
            log?.Invoke($"[Clean up] {relPath} in {name} is open in {who}.");
        }
        Task<bool> Retry(string relPath, Action action) => FileRetry.RetryLockedAsync(action, budget, token, () => Held(relPath));
        string Full(string relPath) => ModPaths.Resolve(folder, relPath);

        var hoistCount = plan.Edits.Hoists.Count;
        var removeCount = plan.Edits.Removals.Count;
        var label = hoistCount > 0
            ? $"Moved {hoistCount} shared entr{(hoistCount == 1 ? "y" : "ies")} to the default files"
            : removeCount > 0 ? $"Removed {removeCount} repeated cop{(removeCount == 1 ? "y" : "ies")}"
            : "Moved files where Penumbra keeps them";
        using var operation = backups.Begin(folder, ModBackupStore.IdOf(folder), label, cacheRoot);
        MetaFiles? original = null;
        var created = new List<string>();     // new files
        var replaced = new List<string>();    // old files given other bytes in place; their backups put them back
        var madeFolders = new List<string>(); // folders made for new files
        var kept = new Dictionary<string, (string Rel, long Size, DateTime Written)>(StringComparer.Ordinal);   // backed up, to delete
        var unkept = new List<string>();
        var applied = new List<LocationMove>();
        var moved = new HashSet<string>(StringComparer.Ordinal);
        int filesMoved = 0, merged = 0;
        long added = 0;   // bytes the new copies take, so only what the click saves counts as freed
        var leftChanged = false;   // the mod is left changed: the operation goes in the backups whatever happens

        // Backs a file up and notes its size and time just before, to tell later whether it changed since.
        async Task<bool> Back(string relPath)
        {
            var info = new FileInfo(Full(relPath));
            var stamp = info.Exists ? (info.Length, info.LastWriteTimeUtc) : (-1L, default(DateTime));
            if (!await Retry(relPath, () => operation.Keep(relPath)).ConfigureAwait(false))
                return false;
            kept[PathNormalizer.RelKey(relPath)] = (relPath, stamp.Item1, stamp.Item2);
            return true;
        }

        // Deletes a file this run made; one held past the wait is deleted later.
        var cleanupBudget = new LockBudget(TimeSpan.FromSeconds(5));
        async Task Discard(string relPath, string reason)
        {
            var path = Full(relPath);
            try
            {
                if (await FileRetry.RetryLockedAsync(() =>
                    {
                        lock (ModFiles.Gate)
                            if (File.Exists(path))
                                File.Delete(path);
                    }, cleanupBudget, CancellationToken.None, () => Held(relPath)).ConfigureAwait(false))
                    return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            PendingCleanup.Add(settings, folder, relPath, reason);
        }

        // A copy into place through a temporary file, over an old file when replacing; false (nothing left behind) when a file stays held.
        // The backups learn what it wrote, for a file another program holds when they are recorded.
        async Task<bool> Copy(string fromRel, string toRel, bool replace)
        {
            var from = Full(fromRel);
            var to = Full(toRel);
            var temp = to + PenumbraModMeta.TempSuffix;
            string? written = null;
            try
            {
                if (await Retry(fromRel, () =>
                    {
                        File.Copy(from, temp, overwrite: true);
                        written = ModBackupStore.HashOf(temp);
                    }).ConfigureAwait(false)
                    && await Retry(toRel, () => File.Move(temp, to, overwrite: replace)).ConfigureAwait(false))
                {
                    operation.Wrote(toRel, written!);
                    return true;
                }
            }
            catch
            {
                await Discard(toRel + PenumbraModMeta.TempSuffix, "A copy was left part-way.").ConfigureAwait(false);
                throw;
            }
            await Discard(toRel + PenumbraModMeta.TempSuffix, "A copy was locked before it could be put in place.").ConfigureAwait(false);
            return false;
        }

        // Undoes the files: old files given other bytes get theirs back, new ones go, and so do the folders made for them.
        // When an old file can't be put back the new copies stay (one holds its bytes): a restore takes them out.
        async Task Rollback()
        {
            var failed = false;
            foreach (var relPath in replaced)
            {
                var path = Full(relPath);
                var temp = path + PenumbraModMeta.TempSuffix;
                var back = false;
                try
                {
                    var copy = operation.KeptPath(relPath);
                    back = await FileRetry.RetryLockedAsync(() =>
                        {
                            File.Copy(copy, temp, overwrite: true);
                            File.Move(temp, path, overwrite: true);
                        }, cleanupBudget, CancellationToken.None, () => Held(relPath)).ConfigureAwait(false);
                    if (back)
                        operation.WroteKept(relPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
                if (!back)
                {
                    failed = leftChanged = true;
                    log?.Invoke($"[Clean up] {relPath} in {name} could not be put back; the backups have it.");
                }
                if (File.Exists(temp))
                    await Discard(relPath + PenumbraModMeta.TempSuffix, "A copy was left part-way.").ConfigureAwait(false);
            }
            if (!failed)
                foreach (var relPath in created)
                    await Discard(relPath, "A new copy was locked when the change was undone.").ConfigureAwait(false);
            foreach (var made in madeFolders.OrderByDescending(f => f.Length))
            {
                try
                {
                    if (Directory.Exists(made) && !Directory.EnumerateFileSystemEntries(made).Any())
                        Directory.Delete(made);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            replaced.Clear();
            created.Clear();
            madeFolders.Clear();
        }

        try
        {
            foreach (var relPath in plan.Files.Obsolete)
            {
                token.ThrowIfCancellationRequested();
                if (!await Back(relPath).ConfigureAwait(false))
                    unkept.Add(relPath);
            }

            // Each new place once, from the first of its files that isn't held; the others must hold the same bytes.
            var released = plan.Files.Obsolete.Select(PathNormalizer.RelKey).ToHashSet(StringComparer.Ordinal);
            foreach (var target in FillOrder(plan.Files))
            {
                token.ThrowIfCancellationRequested();
                var toRel = target.First().ToRel;
                var targetPath = Full(toRel);
                var sources = Sources(target);
                var existed = File.Exists(targetPath);
                var replace = false;
                if (existed)
                {
                    // The bytes there: the files' own (they merge), an old file's that moved out first (replaced), else they stay.
                    bool? same = null;
                    foreach (var source in sources)
                    {
                        var check = false;
                        if (await Retry(source, () => check = FileLocations.SameBytes(Full(source), targetPath)).ConfigureAwait(false))
                        {
                            same = check;
                            break;
                        }
                    }
                    if (same is null)
                        continue;
                    if (same == false)
                    {
                        if (!released.Contains(target.Key) || !moved.Contains(target.Key) || !kept.ContainsKey(target.Key))
                        {
                            log?.Invoke($"[Clean up] {toRel} in {name} holds another file, so what goes there stays where it is.");
                            continue;
                        }
                        replace = true;
                    }
                }

                string? madeFrom = null;
                if (!existed || replace)
                {
                    if (!existed)
                    {
                        operation.Keep(toRel);   // the backup notes it wasn't there
                        for (var made = Path.GetDirectoryName(targetPath); made is not null && !Directory.Exists(made); made = Path.GetDirectoryName(made))
                            madeFolders.Add(made);
                        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    }
                    foreach (var source in sources)
                        if (await Copy(source, toRel, replace).ConfigureAwait(false))
                        {
                            madeFrom = source;
                            break;
                        }
                    if (madeFrom is null)
                    {
                        if (!existed)
                            operation.Forget(toRel);
                        continue;   // every one held: their mappings keep their files
                    }
                    var written = new FileInfo(targetPath).Length;
                    if (replace)
                    {
                        replaced.Add(toRel);
                        added += written - kept[target.Key].Size;
                        kept.Remove(target.Key);   // in use again, its backup kept
                    }
                    else
                    {
                        created.Add(toRel);
                        added += written;
                    }
                    filesMoved++;
                }

                var into = 0;
                foreach (var source in sources)
                {
                    if (madeFrom is null || !PathNormalizer.SameRel(source, madeFrom))
                    {
                        var same = false;
                        if (!await Retry(source, () => same = FileLocations.SameBytes(Full(source), targetPath)).ConfigureAwait(false) || !same)
                            continue;   // held, or changed since the list: it stays with its mappings
                    }
                    into++;
                    moved.Add(PathNormalizer.RelKey(source));
                    applied.AddRange(target.Where(m => PathNormalizer.SameRel(m.FromRel, source)));
                }
                merged += Math.Max(0, into + (existed && !replace ? 1 : 0) - 1);
            }

            // Old files a first backup missed (held then) get one more try; one still held stays, never deleted unbacked.
            var unbacked = new List<string>();
            foreach (var relPath in unkept)
                if (!await Back(relPath).ConfigureAwait(false))
                    unbacked.Add(relPath);
            unkept = unbacked;

            // meta.json planned again from a copy taken now; the files on disk are read here, not on the owner's thread.
            PenumbraModMeta? snapshot = null;
            SidecarCapture? sidecar = null;
            await OnOwner(() =>
            {
                snapshot = project.Meta.Clone();
                sidecar = SidecarGuard.Capture(project);
            }).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (MetaHash(snapshot!) != plan.MetaHash)
                throw new InvalidOperationException(ChangedMessage);
            var (guard, ledgerKeys) = sidecar!.Read();
            var expected = snapshot!.Clone();
            var edits = Run(expected, folder, content.Of, guard, ledgerKeys);
            if (edits.Fingerprint != plan.Edits.Fingerprint)
                throw new InvalidOperationException(ChangedMessage);
            var sets = new List<(OptionRef Option, string GamePath, string RelPath)>();
            foreach (var move in applied)
            {
                if (!expected.TryGetFile(move.Option, move.GamePath, out var current) || !PathNormalizer.SameRel(current, move.FromRel))
                    throw new InvalidOperationException(ChangedMessage);
                var key = expected.FilesOf(move.Option).Select(f => f.GamePath).First(k => PathNormalizer.SameGamePath(k, move.GamePath));
                var rel = current.Contains('\\') ? move.ToRel.Replace('/', '\\') : move.ToRel;
                expected.SetFile(move.Option, key, rel);
                sets.Add((move.Option, key, rel));
            }
            // A place given other bytes serves only what moved into it: a mapping of its old file made since the list would get them too.
            if (replaced.Count > 0)
            {
                var places = replaced.Select(PathNormalizer.RelKey).ToHashSet(StringComparer.Ordinal);
                var into = sets.Select(s => (s.Option.Serialize(), PathNormalizer.GamePath(s.GamePath), PathNormalizer.RelKey(s.RelPath))).ToHashSet();
                var model = CheckModel.Build(expected, folder);
                foreach (var (container, gamePath, relPath) in model.Mappings.Select(m => (m.Container, m.Key, m.RelPath))
                             .Concat(model.SkippedMappings.Select(m => (m.Container, m.Key, m.RelPath))))
                    if (places.Contains(PathNormalizer.RelKey(relPath))
                        && !into.Contains((container.Option.Serialize(), PathNormalizer.GamePath(gamePath), PathNormalizer.RelKey(relPath))))
                        throw new InvalidOperationException(ChangedMessage);
            }

            // Backed up right before it is written: a change made to it while the files were copied is kept by a restore.
            if (!await Retry(PenumbraModMeta.FileName, () => original = MetaFiles.Take(folder)).ConfigureAwait(false)
                || !await Retry(PenumbraModMeta.FileName, operation.KeepMeta).ConfigureAwait(false))
                throw new IOException($"meta.json is open in {holders.GetValueOrDefault(PenumbraModMeta.FileName, "another program")}.");
            token.ThrowIfCancellationRequested();
            await OnOwner(() => project.EditStructure(meta =>
            {
                if (!JToken.DeepEquals(meta.Root, snapshot.Root))
                    throw new InvalidOperationException(ChangedMessage);
                foreach (var step in edits.Steps)
                    step(meta);
                foreach (var (option, gamePath, relPath) in sets)
                    meta.SetFile(option, gamePath, relPath);
            })).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await Rollback().ConfigureAwait(false);
            if (leftChanged)
            {
                // A file couldn't be put back: say so, whatever stopped it (a cancel too), and keep the backups of it.
                await CommitAsync().ConfigureAwait(false);
                log?.Invoke($"[Clean up] {name} stopped part-way: {ex.Message}");
                return Failed(PartWay);
            }
            if (ex is OperationCanceledException)
                throw;
            if (ex is not (IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException))
                throw;
            return Failed(ex.Message == ChangedMessage ? ChangedMessage : $"Nothing was changed: {ex.Message}");
        }

        // meta.json is written: from here on it goes to the end, and what changed is in the backups whatever happens.
        var keep = true;
        try
        {
            if (!penumbra.Reload(name) || !penumbra.IsPresent(name))
            {
                original!.PutBack(folder);
                await OnOwner(() => project.RefreshFromDisk(force: true)).ConfigureAwait(false);
                await Rollback().ConfigureAwait(false);
                keep = leftChanged;   // else the mod is as it was
                penumbra.Reload(name);
                return Failed(leftChanged ? PartWay : "Penumbra rejected the change, so everything was restored.");
            }

            // A file a mapping uses (one whose move was left, or used again since the list) stays, and so does one changed since its backup.
            var used = PendingCleanup.ReferencedBy(folder);
            var sourceKeys = plan.Files.Moves.Select(m => PathNormalizer.RelKey(m.FromRel)).ToHashSet(StringComparer.Ordinal);
            int pending = 0, unused = 0;
            long freed = 0;
            foreach (var (key, (relPath, size, written)) in kept)
            {
                if (used is null || used.Contains(relPath.Replace('\\', '/')))
                {
                    operation.Forget(relPath);
                    continue;
                }
                var path = Full(relPath);
                bool changed = false, gone = false;
                if (await FileRetry.RetryLockedAsync(() =>
                    {
                        lock (ModFiles.Gate)
                        {
                            var info = new FileInfo(path);
                            if (!info.Exists)
                            {
                                gone = true;
                                return;
                            }
                            if (info.Length != size || info.LastWriteTimeUtc != written)
                            {
                                changed = true;
                                return;
                            }
                            File.Delete(path);
                        }
                    }, budget, CancellationToken.None, () => Held(relPath)).ConfigureAwait(false))
                {
                    if (changed)
                    {
                        operation.Forget(relPath);
                        log?.Invoke($"[Clean up] {relPath} in {name} changed since it was backed up, so it stays.");
                        continue;
                    }
                    if (gone)
                        continue;
                    freed += size;
                    if (!sourceKeys.Contains(key))
                        unused++;
                    continue;
                }
                PendingCleanup.Add(settings, folder, relPath, "An old file was locked after its mapping was updated.");
                operation.Pending(relPath);
                pending++;
            }
            FileRetry.DeleteEmptyDirectories(folder);

            // What stayed: files none of whose mappings moved, and old files that couldn't be backed up.
            var targetOf = plan.Files.Moves.GroupBy(m => PathNormalizer.RelKey(m.FromRel))
                .ToDictionary(g => g.Key, g => PathNormalizer.RelKey(g.First().ToRel), StringComparer.Ordinal);
            var stayed = targetOf.Keys.Where(k => !moved.Contains(k)).Concat(unkept.Select(PathNormalizer.RelKey)).Distinct().ToList();
            string? HolderOf(string key) => holders.GetValueOrDefault(key) ?? (targetOf.TryGetValue(key, out var to) ? holders.GetValueOrDefault(to) : null);
            var locked = stayed.Where(k => HolderOf(k) is not null).ToList();
            foreach (var key in stayed)
                log?.Invoke($"[Clean up] {key} in {name} stays where it is{(HolderOf(key) is { } who ? $": {who} has it open" : ": another file has its place")}.");
            return new SharedResult(hoistCount, removeCount, filesMoved, merged, unused, Math.Max(0, freed - added), locked.Count, locked.Count > 0 ? HolderOf(locked[0]) : null,
                stayed.Count - locked.Count + plan.FilesStaying, pending, null);
        }
        finally
        {
            if (keep)
                await CommitAsync().ConfigureAwait(false);
        }

        // Recording reads every new file; a program that opened one just now gets a moment of its own. One still held after
        // that is recorded unread, so the rest can be restored (a restore leaves that one alone and names it).
        async Task CommitAsync()
        {
            if (await FileRetry.RetryLockedAsync(() => operation.Commit(), new LockBudget(TimeSpan.FromSeconds(5)), CancellationToken.None).ConfigureAwait(false))
                return;
            try
            {
                operation.Commit(recordHeld: true);
                log?.Invoke($"[Clean up] The backup of {name} was recorded without a file another program held; a restore skips that file.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"[Clean up] The backup of {name} could not be recorded: {ex.Message}");
            }
        }
    }
}

/// <summary>Awaited, goes on on the thread pool (at once when already there).</summary>
internal readonly struct ToPool : System.Runtime.CompilerServices.INotifyCompletion
{
    public ToPool GetAwaiter() => this;
    public bool IsCompleted => Thread.CurrentThread.IsThreadPoolThread;
    public void OnCompleted(Action continuation) => ThreadPool.QueueUserWorkItem(_ => continuation());
    public void GetResult() { }
}

/// <summary>What a project's sidecar names, copied on the thread that owns the project (files of the mod as comparison keys); <see cref="Read"/> runs on any thread.</summary>
internal sealed class SidecarCapture
{
    private readonly List<(OptionRef Option, string Key)> _entries;
    private readonly List<string> _files;
    private readonly WriteLedger _ledger;
    private readonly string _folder;

    internal SidecarCapture(List<(OptionRef Option, string Key)> entries, List<string> files, WriteLedger ledger, string folder)
    {
        _entries = entries;
        _files = files;
        _ledger = ledger;
        _folder = folder;
    }

    /// <summary>
    /// The guard, and the files to leave where they are as comparison keys: the ledger's, with the ledger on disk read too
    /// (an update may have written a newer one), and the mod's own files the sidecar names (sources, adopted copies).
    /// </summary>
    public (SidecarGuard Guard, HashSet<string> LedgerKeys) Read()
    {
        var entries = new List<(OptionRef Option, string Key)>(_entries);
        var ledgers = new List<WriteLedger> { _ledger };
        if (StudioProjectStore.LoadLedger(_folder) is { } onDisk)
            ledgers.Add(onDisk);
        foreach (var ledger in ledgers)
        {
            foreach (var line in ledger.Files)
                entries.Add((OptionRef.Parse(line.Option), SharedEntries.FileKey(line.GamePath)));
            foreach (var line in ledger.Manipulations)
                entries.Add((OptionRef.Parse(line.Option), "m:" + line.Identity));
        }
        var keys = FileLocations.LedgerKeys(ledgers);
        keys.UnionWith(_files);
        return (SidecarGuard.For(entries), keys);
    }
}

/// <summary>
/// The entries something set up here depends on, by option and key (<see cref="SharedEntries.FileKey"/>, or "m:" and a
/// manipulation's identity as written): replacements, adopted copies, added items' models, metadata edits and the
/// ledger's lines, the ledger on disk too.
/// </summary>
internal sealed class SidecarGuard
{
    public static readonly SidecarGuard None = new(new HashSet<string>(StringComparer.Ordinal));

    private readonly HashSet<string> _keys;

    private SidecarGuard(HashSet<string> keys) => _keys = keys;

    /// <summary>Reads the sidecar and the ledger on disk at once.</summary>
    public static SidecarGuard Of(ModProject project) => Capture(project).Read().Guard;

    /// <summary>Copies what the sidecar names, on the thread that owns the project; reads no file.</summary>
    public static SidecarCapture Capture(ModProject project) => Capture(project.Sidecar, project.FolderPath);

    /// <summary>The same for a sidecar read from a mod folder (a check that only reads a mod).</summary>
    internal static SidecarCapture Capture(StudioProject sidecar, string folder)
    {
        var entries = new List<(OptionRef, string)>();
        void AddFile(string option, string gamePath) => entries.Add((OptionRef.Parse(option), SharedEntries.FileKey(gamePath)));
        void AddMeta(string option, string identity) => entries.Add((OptionRef.Parse(option), "m:" + identity));

        // The mod's own files the sidecar reads: what a replacement is made from, an adopted copy. Moved, they would be lost to it.
        var files = new List<string>();
        foreach (var replacement in sidecar.Replacements)
        {
            AddFile(replacement.Option, replacement.GamePath);
            SourceLinks.Visit(replacement.Clone(), (_, path) =>
            {
                if (SourceLinks.IsInMod(path, folder))
                    files.Add(PathNormalizer.RelKey(Path.GetRelativePath(folder, path)));
                return path;
            });
        }
        foreach (var copy in sidecar.AdoptedCopies)
        {
            AddFile(copy.Option, copy.GamePath);
            if (!string.IsNullOrWhiteSpace(copy.RelPath))
                files.Add(PathNormalizer.RelKey(copy.RelPath));
        }
        foreach (var item in sidecar.AddedItems)
            foreach (var model in item.Models)
                AddFile(item.Option, model);
        foreach (var edit in sidecar.Manipulations)
            AddMeta(edit.Option, edit.Identity);
        return new SidecarCapture(entries, files, sidecar.Ledger.Clone(), folder);
    }

    public static SidecarGuard For(IEnumerable<(OptionRef Option, string Key)> entries)
        => new(entries.Select(e => Key(e.Option, e.Key)).ToHashSet(StringComparer.Ordinal));

    public bool Has(OptionRef option, string key) => _keys.Contains(Key(option, key));

    private static string Key(OptionRef option, string key) => option.Serialize().ToLowerInvariant() + "|" + key;
}

/// <summary>
/// Which of a mod's mapped files hold the same bytes (the same size, SHA-256 and bytes, as <see cref="DuplicateFiles"/>
/// finds them), leaving out the same files: this plugin's, those a ui/ path uses, empty ones, any that can't be read.
/// Every file is the same as itself under any spelling; a file not in here is the same as nothing but its own path.
/// </summary>
internal sealed class ContentIndex
{
    public static readonly ContentIndex None = new(new Dictionary<string, string>(StringComparer.Ordinal),
        new Dictionary<string, (long, DateTime)>(StringComparer.Ordinal));

    private readonly Dictionary<string, string> _ids;
    private readonly Dictionary<string, (long Size, DateTime Written)> _stamps;

    private ContentIndex(Dictionary<string, string> ids, Dictionary<string, (long Size, DateTime Written)> stamps)
    {
        _ids = ids;
        _stamps = stamps;
    }

    /// <summary>What a mapped file holds, as an id: equal ids, equal bytes.</summary>
    public string Of(string relPath)
    {
        var key = PathNormalizer.RelKey(relPath);
        return _ids.TryGetValue(key, out var id) ? id : "r:" + key;
    }

    public static ContentIndex Build(PenumbraModMeta meta, string folder, IReadOnlySet<string> ledgerRelKeys, CancellationToken token)
    {
        var model = CheckModel.Build(meta, folder);
        var usable = model.Mappings.GroupBy(m => m.RelPath, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.All(m => !m.Key.StartsWith("ui/", StringComparison.Ordinal)) && !FileLocations.Protected(group.Key, ledgerRelKeys))
            .Select(group => group.Key);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new Dictionary<string, (long Size, DateTime Written, List<string> Rels)>(StringComparer.OrdinalIgnoreCase);
        foreach (var relPath in usable)
        {
            try
            {
                var path = ModPaths.Resolve(folder, relPath);
                var info = new FileInfo(path);
                if (!info.Exists || info.Length == 0)
                    continue;
                if (!files.TryGetValue(path, out var file))
                    files[path] = file = (info.Length, info.LastWriteTimeUtc, new List<string>());
                file.Rels.Add(PathNormalizer.RelKey(relPath));
                ids[PathNormalizer.RelKey(relPath)] = "p:" + path.ToLowerInvariant();
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { }
        }

        var stamps = new Dictionary<string, (long, DateTime)>(StringComparer.Ordinal);
        foreach (var sizeGroup in files.GroupBy(f => f.Value.Size).Where(g => g.Count() > 1))
        {
            var hashed = new List<(string Hash, string Path)>();
            foreach (var (path, _) in sizeGroup)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    hashed.Add((Convert.ToHexString(SHA256.HashData(stream)), path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (var hashGroup in hashed.GroupBy(h => h.Hash).Where(g => g.Count() > 1))
            {
                var pending = hashGroup.Select(h => h.Path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                while (pending.Count > 1)
                {
                    var first = pending[0];
                    var equal = pending.Where(path => path == first || SameBytes(first, path)).ToList();
                    pending.RemoveAll(equal.Contains);
                    if (equal.Count < 2)
                        continue;
                    var id = "c:" + first.ToLowerInvariant();
                    foreach (var path in equal)
                        foreach (var rel in files[path].Rels)
                        {
                            ids[rel] = id;
                            stamps[rel] = (files[path].Size, files[path].Written);
                        }
                }
            }
        }
        return new ContentIndex(ids, stamps);
    }

    /// <summary>
    /// The index with every file of a same-bytes set that changed since (its size or time, or gone) counted as the same
    /// as nothing. Reads no file, so one another program holds open is fine.
    /// </summary>
    public ContentIndex Recheck(string folder)
    {
        var ids = new Dictionary<string, string>(_ids, StringComparer.Ordinal);
        var stamps = new Dictionary<string, (long, DateTime)>(StringComparer.Ordinal);
        foreach (var (rel, stamp) in _stamps)
        {
            bool same;
            try
            {
                var info = new FileInfo(ModPaths.Resolve(folder, rel));
                same = info.Exists && info.Length == stamp.Size && info.LastWriteTimeUtc == stamp.Written;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                same = false;
            }
            if (same)
                stamps[rel] = stamp;
            else
                ids[rel] = "x:" + rel;
        }
        return new ContentIndex(ids, stamps);
    }

    private static bool SameBytes(string first, string second)
    {
        try
        {
            return FileLocations.SameBytes(first, second);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
