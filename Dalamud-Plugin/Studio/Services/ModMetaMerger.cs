using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services;

/// <summary>One file of an update — written now, or carried over as it was — and what the ledger records for it.</summary>
internal sealed class OutputFile
{
    public required string GamePath { get; init; }
    public required string RelPath { get; init; }
    public required OptionRef Option { get; init; }

    /// <summary>What the new ledger records for it. The merge fills in what its entry pointed at before.</summary>
    public required LedgerFile Ledger { get; init; }

    /// <summary>
    /// Whether the option's entry is pointed at it: for a file written now. A file carried over as
    /// it was keeps whatever entry the mod has for it — removed or repointed in Penumbra, it stays so.
    /// </summary>
    public bool PointEntry { get; init; }

    /// <summary>The option's entry at <see cref="GamePath"/> is taken out instead (no file; <see cref="RelPath"/> is empty).</summary>
    public bool Removes { get; init; }
}

/// <summary>Everything one update produced, before it is folded into the mod's meta.json.</summary>
internal sealed class WriteOutput
{
    public List<OutputFile> Files { get; } = new();
}

/// <summary>The result of folding an update into meta.json.</summary>
internal sealed class MergeResult
{
    public required WriteLedger Ledger { get; init; }

    /// <summary>Files an earlier update wrote that nothing uses any more: deleted if they still have the hash written then.</summary>
    public List<LedgerFile> StaleFiles { get; } = new();

    public int Retracted { get; set; }

    /// <summary>The game paths of the entries taken back out.</summary>
    public List<string> RetractedPaths { get; } = new();
}

/// <summary>
/// Folds an update into a mod's meta.json without disturbing anything else in it. What an earlier
/// update wrote (its ledger) and no replacement asks for any more is taken back out: an entry it
/// repointed goes back to what it pointed at before, an entry it added is removed — unless it was
/// changed elsewhere since, which makes it the mod's own. Then what this update wrote goes in,
/// replacing in place where an entry exists. Every other file entry, group, option and
/// manipulation stays exactly as it was.
/// </summary>
internal static class ModMetaMerger
{
    public static MergeResult Apply(PenumbraModMeta meta, WriteOutput output, WriteLedger previous)
    {
        var result = new MergeResult { Ledger = new WriteLedger { UpdatedAt = DateTime.UtcNow } };

        static string Key(OptionRef option, string gamePath) => WriteConflict.KeyFor(option, gamePath);

        var produced = output.Files.Select(f => Key(f.Option, f.GamePath)).ToHashSet(StringComparer.Ordinal);

        // ── Take back what no replacement asks for any more ──────────────────
        foreach (var old in previous.Files)
        {
            var option = OptionRef.Parse(old.Option);
            if (produced.Contains(Key(option, old.GamePath)) || !meta.OptionExists(option))
                continue;
            if (old.Removed)
            {
                // A removal that goes: the entry comes back, unless the option has one there again.
                if (old.OriginalRelPath != null && !meta.TryGetFile(option, old.GamePath, out _))
                {
                    meta.SetFile(option, old.GamePath, old.OriginalRelPath);
                    result.Retracted++;
                    result.RetractedPaths.Add(old.GamePath);
                }
                continue;
            }
            if (!meta.TryGetFile(option, old.GamePath, out var current) || !PathNormalizer.SameRel(current, old.RelPath))
                continue;   // changed since, by someone else: theirs now

            if (old.OriginalRelPath != null) meta.SetFile(option, old.GamePath, old.OriginalRelPath);
            else meta.RemoveFile(option, old.GamePath);
            result.Retracted++;
            result.RetractedPaths.Add(old.GamePath);
        }

        // ── Put in what this update wrote ────────────────────────────────────
        var previousByKey = previous.Files
            .GroupBy(f => Key(OptionRef.Parse(f.Option), f.GamePath))
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

        foreach (var file in output.Files)
        {
            var entry = file.Ledger;
            if (file.Removes)
            {
                // What to put back when the removal goes: the mod's own file, carried over when this
                // plugin had repointed the entry (or removed it before), else what it points at now.
                bool had = meta.TryGetFile(file.Option, file.GamePath, out var current);
                string? original = had ? current : null;
                if (previousByKey.TryGetValue(Key(file.Option, file.GamePath), out var before)
                    && (before.Removed ? !had : had && PathNormalizer.SameRel(current, before.RelPath)))
                    original = before.OriginalRelPath;

                entry.OriginalRelPath = original;
                if (had)
                    meta.RemoveFile(file.Option, file.GamePath);
                result.Ledger.Files.Add(entry);
                continue;
            }
            if (file.PointEntry)
            {
                // What the entry pointed at before this plugin first took it over, carried from update
                // to update; or, the first time, whatever it points at now — unless that was changed
                // since the last update, which makes the new value the one to go back to.
                string? original = null;
                bool had = meta.TryGetFile(file.Option, file.GamePath, out var current);
                if (previousByKey.TryGetValue(Key(file.Option, file.GamePath), out var before)
                    && (!had || PathNormalizer.SameRel(current, before.RelPath)))
                    original = before.OriginalRelPath;
                else if (had && !PathNormalizer.SameRel(current, file.RelPath))
                    original = current;

                entry.OriginalRelPath = original;
                meta.SetFile(file.Option, file.GamePath, file.RelPath);
            }
            result.Ledger.Files.Add(entry);
        }

        // ── Files nothing uses any more ──────────────────────────────────────
        var kept = result.Ledger.Files.Select(f => PathNormalizer.RelKey(f.RelPath)).ToHashSet(StringComparer.Ordinal);
        var referenced = meta.ReferencedRelKeys();
        foreach (var old in previous.Files.GroupBy(f => PathNormalizer.RelKey(f.RelPath)).Select(g => g.First()))
        {
            var key = PathNormalizer.RelKey(old.RelPath);
            if (!kept.Contains(key) && !referenced.Contains(key) && old.Sha256.Length > 0 && !old.EditedElsewhere)
                result.StaleFiles.Add(old);
        }

        return result;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Metadata entries and groups made here
    // ─────────────────────────────────────────────────────────────────────────

    private const string ChangedElsewhere = "changed elsewhere, so your edit wasn't written";

    /// <summary>The conflict key of a metadata entry: its option and <c>meta:{identity}</c>.</summary>
    public static string ManipulationKey(OptionRef option, string identity) => WriteConflict.KeyFor(option, "meta:" + identity);

    /// <summary>The conflict key of a group made here: <c>meta:group:{id}</c> in the default files.</summary>
    public static string GroupKey(string id) => WriteConflict.KeyFor(OptionRef.Default, "meta:group:" + id);

    /// <summary>
    /// Folds the metadata entries and groups made here into meta.json, the way <see cref="Apply"/>
    /// folds files: what an earlier update wrote and nothing asks for any more goes back to what the
    /// mod had (if it is still as written); an entry changed elsewhere since it was written here is a
    /// conflict until the user picks a side; everything else is written, and the ledger lines say what
    /// was written and what the mod had before the first write.
    /// </summary>
    public static MetaEditResult ApplyMeta(PenumbraModMeta meta, IReadOnlyList<ManipulationEdit> edits, IReadOnlyList<OwnedGroup> groups,
        WriteLedger previous, IReadOnlyDictionary<string, ConflictChoice> resolutions)
    {
        var result = new MetaEditResult();

        // ── Manipulations no edit asks for any more ──────────────────────────
        var editKeys = edits.Select(e => ManipulationKey(OptionRef.Parse(e.Option), e.Identity)).ToHashSet(StringComparer.Ordinal);
        foreach (var old in previous.Manipulations)
        {
            var option = OptionRef.Parse(old.Option);
            if (editKeys.Contains(ManipulationKey(option, old.Identity)) || !meta.OptionExists(option))
                continue;
            var current = meta.FindManipulation(option, old.Identity);
            if (!AsWritten(current, old.Written))
                continue;   // changed since, by someone else: theirs now
            if (old.Original != null)
                meta.UpsertManipulation(option, JObject.Parse(old.Original));
            else if (current != null)
                meta.RemoveManipulation(option, old.Identity);
            else
                continue;
            result.Retracted++;
        }

        // ── Manipulations asked for ──────────────────────────────────────────
        var before = previous.Manipulations
            .GroupBy(m => ManipulationKey(OptionRef.Parse(m.Option), m.Identity))
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            var option = OptionRef.Parse(edit.Option);
            var key = ManipulationKey(option, edit.Identity);
            var label = $"{TypeLabel(edit.Identity)} · {edit.Label}";
            var where = "meta:" + edit.Identity;
            before.TryGetValue(key, out var line);
            if (!meta.OptionExists(option))
            {
                result.Entries.Add(new WriteEntry(WriteOutcome.Failed, label, where, "option not found in the mod", null));
                if (line != null)
                    result.Manipulations.Add(line.Clone());
                continue;
            }

            var current = meta.FindManipulation(option, edit.Identity);
            if (line != null && !AsWritten(current, line.Written) && !Resolved(key, label, where, option, resolutions, result))
            {
                result.Manipulations.Add(line.Clone());
                continue;
            }

            var wanted = edit.Removes ? null : JObject.Parse(edit.Json);
            if (wanted == null ? current != null : current == null || !Same(current, wanted))
            {
                result.NeedsBackup |= line == null && current != null;
                if (wanted == null)
                    meta.RemoveManipulation(option, edit.Identity);
                else
                    meta.UpsertManipulation(option, wanted);
                result.Entries.Add(new WriteEntry(WriteOutcome.Ok, label, where, null, null));
            }
            result.Manipulations.Add(new LedgerManipulation
            {
                Option   = option.Serialize(),
                Identity = edit.Identity,
                Written  = wanted?.ToString(Formatting.None),
                Original = line != null ? line.Original : current?.ToString(Formatting.None),
            });
        }

        // ── Groups no longer made here ───────────────────────────────────────
        var groupIds = groups.Select(g => g.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var old in previous.Groups)
        {
            if (groupIds.Contains(old.Id))
                continue;
            var current = meta.CopyGroup(old.Id);
            if (current == null || !SameGroup(current, JObject.Parse(old.Written)))
                continue;
            if (old.Original != null)
                meta.UpsertGroup(JObject.Parse(old.Original));
            else
                meta.RemoveGroup(old.Id);
            result.Retracted++;
        }

        // ── Groups made here ─────────────────────────────────────────────────
        var groupsBefore = previous.Groups.GroupBy(g => g.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var key = GroupKey(group.Id);
            var label = $"Part toggles · {group.Label}";
            var where = "meta:group:" + group.Id;
            groupsBefore.TryGetValue(group.Id, out var line);
            var current = meta.CopyGroup(group.Id);
            if (line != null && (current == null || !SameGroup(current, JObject.Parse(line.Written)))
                && !Resolved(key, label, where, OptionRef.Default, resolutions, result))
            {
                result.Groups.Add(line.Clone());
                continue;
            }

            var wanted = JObject.Parse(group.Json);
            if (current == null || !SameGroup(current, wanted))
            {
                result.NeedsBackup |= line == null && current != null;
                meta.UpsertGroup(wanted);
                result.Entries.Add(new WriteEntry(WriteOutcome.Ok, label, where, null, null));
            }
            result.Groups.Add(new LedgerGroup
            {
                Id       = group.Id,
                Written  = group.Json,
                Original = line != null ? line.Original : current?.ToString(Formatting.None),
            });
        }

        return result;
    }

    /// <summary>
    /// An entry changed elsewhere since it was written here: written over only when the user said
    /// "Use setup here"; "Keep external change" leaves it quietly; with no answer yet it is a conflict.
    /// </summary>
    private static bool Resolved(string key, string label, string where, OptionRef option,
        IReadOnlyDictionary<string, ConflictChoice> resolutions, MetaEditResult result)
    {
        bool chosen = resolutions.TryGetValue(key, out var choice);
        if (chosen && choice == ConflictChoice.UseMine)
            return true;
        if (chosen)
        {
            result.Entries.Add(new WriteEntry(WriteOutcome.Skipped, label, where, "kept the external change, as you chose", null));
            return false;
        }
        result.Conflicts.Add(new WriteConflict(key, where, option, PenumbraModMeta.FileName, label, null, ChangedElsewhere));
        result.Entries.Add(new WriteEntry(WriteOutcome.Kept, label, where, ChangedElsewhere, null));
        return false;
    }

    /// <summary>"EQP", "EST", "EQDP" or "IMC": the entry's type, from its identity.</summary>
    private static string TypeLabel(string identity) => identity.Split('|')[0].ToUpperInvariant();

    /// <summary>Whether the mod's entry is still what was written (null: taken out).</summary>
    private static bool AsWritten(JObject? current, string? written)
        => written == null ? current == null : current != null && Same(current, JObject.Parse(written));

    private static bool Same(JToken a, JToken b) => JToken.DeepEquals(Plain(a), Plain(b));

    /// <summary>Two groups alike but for what Penumbra's editor may change and <see cref="PenumbraModMeta.UpsertGroup"/> keeps.</summary>
    private static bool SameGroup(JObject current, JObject written)
    {
        static JObject Shaped(JObject group)
        {
            var copy = (JObject)group.DeepClone();
            foreach (var kept in new[] { "Description", "Priority", "Page", "DefaultSettings" })
                copy.Remove(kept);
            return copy;
        }
        return Same(Shaped(current), Shaped(written));
    }

    /// <summary>
    /// A copy without the fields Penumbra writes out at their default (null, 0, false, "", empty lists),
    /// so an entry it saved again in its own way still reads as the one written here.
    /// </summary>
    private static JToken Plain(JToken token)
    {
        switch (token)
        {
            case JObject obj:
            {
                var copy = new JObject();
                foreach (var property in obj.Properties())
                {
                    var value = Plain(property.Value);
                    if (!IsDefault(value))
                        copy[property.Name] = value;
                }
                return copy;
            }
            case JArray array:
                return new JArray(array.Select(Plain));
            default:
                return token.DeepClone();
        }
    }

    private static bool IsDefault(JToken value) => value.Type switch
    {
        JTokenType.Null or JTokenType.Undefined => true,
        JTokenType.Integer => value.ToString() == "0",
        JTokenType.Float => value.Value<double>() == 0,
        JTokenType.Boolean => !value.Value<bool>(),
        JTokenType.String => value.Value<string>()!.Length == 0,
        JTokenType.Object => !((JObject)value).HasValues,
        JTokenType.Array => !((JArray)value).HasValues,
        _ => false,
    };
}

/// <summary>What folding the metadata edits and groups made here into meta.json did.</summary>
internal sealed class MetaEditResult
{
    public List<LedgerManipulation> Manipulations { get; } = new();
    public List<LedgerGroup> Groups { get; } = new();
    public List<WriteConflict> Conflicts { get; } = new();
    public List<WriteEntry> Entries { get; } = new();

    /// <summary>An entry the mod had is written over for the first time: meta.json is backed up first.</summary>
    public bool NeedsBackup { get; set; }

    public int Retracted { get; set; }
}
