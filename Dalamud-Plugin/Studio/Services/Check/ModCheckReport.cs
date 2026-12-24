using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Check;

internal enum CheckCategory
{
    /// <summary>The model, material and texture chains: what the game fails to load.</summary>
    Materials,
    Variants,
    Races,
    Dependencies,
    Structure,
    Leftovers,
}

internal enum RepairConfidence
{
    High,
    Medium,
    Low,
}

/// <summary>Where a requested game path is served from, for the option that asks for it.</summary>
internal enum ResolutionSource
{
    /// <summary>A file of this mod, in the option or the default files (or through one of their file swaps).</summary>
    ModFile,

    /// <summary>Every option of a single-choice group redirects it, so it is always there.</summary>
    AlwaysProvided,
    Vanilla,

    /// <summary>Not in this mod or the game, but another mod in the player's collection provides it.</summary>
    External,

    /// <summary>Only there while another option of this mod is on.</summary>
    Conditional,

    /// <summary>Only in options that can never be on together with the one asking.</summary>
    Exclusive,
    Unresolved,
}

internal sealed record PathResolution(ResolutionSource Source, string RequestedPath, string? RelPath = null, OptionRef? Option = null,
    string? Detail = null, IReadOnlyList<string>? Providers = null)
{
    public bool Works => Source is ResolutionSource.ModFile or ResolutionSource.AlwaysProvided or ResolutionSource.Vanilla or ResolutionSource.External;

    public bool IsModFile => RelPath is not null && Source is ResolutionSource.ModFile or ResolutionSource.AlwaysProvided;

    /// <summary>How bad it is when this resolution is what the game gets; null when it works.</summary>
    public Severity? Severity => Source switch
    {
        ResolutionSource.Conditional => Services.Severity.Warning,
        ResolutionSource.Exclusive or ResolutionSource.Unresolved => Services.Severity.Error,
        _ => null,
    };
}

/// <summary>
/// One thing the check found. <see cref="GamePath"/> and <see cref="Option"/> say which file it is
/// about, when it is about one; the view finds the Resources node from them.
/// </summary>
internal sealed record CheckFinding(
    string Key,
    string Code,
    CheckCategory Category,
    Severity Severity,
    string Title,
    string Detail,
    string? GamePath = null,
    OptionRef? Option = null,
    string? Where = null,
    string? Manual = null,
    string? Cluster = null)
{
    /// <summary>The repairs offered for it, filled in by the planner.</summary>
    public List<string> RepairIds { get; } = new();
}

// ── Repairs ──────────────────────────────────────────────────────────────────

/// <summary>One change to the mod's meta.json, in one option (or the default files).</summary>
internal abstract record RepairEdit(OptionRef Option)
{
    public abstract string Describe();
}

internal sealed record AddFileEdit(OptionRef Option, string GamePath, string RelPath) : RepairEdit(Option)
{
    public override string Describe() => $"Redirect {GamePath} to {RelPath}";
}

internal sealed record RemoveFileEdit(OptionRef Option, string GamePath, string ExpectedRelPath) : RepairEdit(Option)
{
    public override string Describe() => $"Remove redirection for {GamePath}";
}

internal sealed record RekeyFileEdit(OptionRef Option, string OldGamePath, string NewGamePath) : RepairEdit(Option)
{
    public override string Describe() => $"Change {OldGamePath} to {NewGamePath}";
}

internal sealed record RetargetFileEdit(OptionRef Option, string GamePath, string OldRelPath, string NewRelPath) : RepairEdit(Option)
{
    public override string Describe() => $"Point {GamePath} at {NewRelPath}";
}

internal sealed record AddManipulationEdit(OptionRef Option, JObject Manipulation, string Description, string? ReplacesIdentity = null) : RepairEdit(Option)
{
    public override string Describe() => ReplacesIdentity is null ? $"Add {Description}" : $"Set {Description}";
}

internal sealed record RemoveManipulationEdit(OptionRef Option, string Identity, string ExpectedJson, string Description) : RepairEdit(Option)
{
    public override string Describe() => $"Remove {Description}";
}

/// <summary>A file of the mod to delete, as it was when the check saw it.</summary>
internal sealed record FileDeletion(string RelPath, long Size, DateTime LastWriteUtc);

internal sealed record RepairCandidate(string Label, RepairConfidence Confidence, string Reason, IReadOnlyList<RepairEdit> Edits);

internal sealed record Repair(
    string Id,
    string FindingKey,
    CheckCategory Category,
    string Title,
    string Explanation,
    RepairConfidence Confidence,
    bool Preselected,
    IReadOnlyList<RepairEdit> Edits,
    IReadOnlyList<FileDeletion> Deletions,
    IReadOnlyList<string> DependsOn,
    string? ExclusiveGroup = null,
    IReadOnlyList<RepairCandidate>? Candidates = null,
    long BytesFreed = 0,
    string? Cluster = null)
{
    /// <summary>The edits of the chosen candidate, or the repair's own when it has no candidates.</summary>
    public IReadOnlyList<RepairEdit> EditsFor(string? choice)
        => Candidates is { Count: > 0 } candidates
            ? (candidates.FirstOrDefault(candidate => candidate.Label == choice) ?? candidates[0]).Edits
            : Edits;
}

// ── Tables ───────────────────────────────────────────────────────────────────

/// <summary>One IMC variant of a model: the items that use it, its material set and attribute mask, and how it fares. Null status is fine.</summary>
internal sealed record VariantRow(int Variant, IReadOnlyList<string> Items, byte MaterialSet, ushort AttributeMask, Severity? Status, string Summary);

internal sealed record VariantTable(string ModelPath, OptionRef Option, string Where, IReadOnlyList<VariantRow> Rows, string? Note);

/// <summary>One playable race (Penumbra's code, 101 for c0101): the model it loads for the set, and whether that is this mod's.</summary>
internal sealed record RaceRow(ushort Race, ushort Loaded, bool UsesModModel, bool ViaFallback, bool IsPlayer, string? SkinNote, string? RepairId);

internal sealed record RaceTable(string Label, IReadOnlyList<ushort> Shipped, IReadOnlyList<RaceRow> Rows);

/// <summary>meta.json (with the old layout's split files) as a check read it, so a repair can tell whether the mod changed since. Size and time are meta.json's.</summary>
internal sealed record MetaFingerprint(long Size, long LastWriteTicks, string Sha256)
{
    /// <summary>The fingerprint of a mod folder's meta.json, or null when the folder or the file is gone.</summary>
    public static MetaFingerprint? Of(string folder)
    {
        try
        {
            var path = Path.Combine(folder, PenumbraModMeta.FileName);
            if (!File.Exists(path))
                return null;
            var bytes = File.ReadAllBytes(path);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(bytes);
            foreach (var file in Backups.MetaFiles.LegacyFiles(folder).Order(StringComparer.OrdinalIgnoreCase))
            {
                hash.AppendData(Encoding.UTF8.GetBytes($"\0{file}\0"));
                try { hash.AppendData(File.ReadAllBytes(Path.Combine(folder, file))); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { hash.AppendData("\0held"u8); }   // differs once it can be read
            }
            return new MetaFingerprint(bytes.LongLength, File.GetLastWriteTimeUtc(path).Ticks, Convert.ToHexString(hash.GetHashAndReset()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

internal sealed record CheckProgress(string Phase, int Current, int Total);

internal sealed record ModCheckReport(
    string Folder,
    MetaFingerprint? Fingerprint,
    DateTime At,
    IReadOnlyList<CheckFinding> Findings,
    IReadOnlyList<Repair> Repairs,
    IReadOnlyList<VariantTable> Variants,
    IReadOnlyList<RaceTable> Races,
    CollectionContext? Collection,
    ushort? PlayerRace,
    IReadOnlyList<string> Notes)
{
    /// <summary>Why the player's collection was not checked though the check was asked to; null when it was, or wasn't asked to.</summary>
    public string? CollectionMissing { get; init; }

    /// <summary>The files the mod's redirections point at, by path in the mod, without those kept whatever happens to their redirections.</summary>
    public IReadOnlyDictionary<string, MappedFile> MappedFiles { get; init; } = new Dictionary<string, MappedFile>();

    public int Count(Severity severity) => Findings.Count(finding => finding.Severity == severity);

    public Repair? Find(string id) => Repairs.FirstOrDefault(repair => repair.Id == id);

    /// <summary>The whole report as plain text, for the copy button, without where the mod is on the disk. <paramref name="stale"/>: the mod changed since the check.</summary>
    public string ToClipboardText(string modName, bool stale)
    {
        var text = new StringBuilder();
        text.AppendLine($"XIV Instant Edit check: {modName}");
        text.AppendLine($"Checked {At.ToLocalTime():yyyy-MM-dd HH:mm}{(stale ? " (the mod has changed since)" : string.Empty)}");
        text.AppendLine($"{ProblemList.Count(Count(Severity.Error), "error")}, {ProblemList.Count(Count(Severity.Warning), "warning")}, {ProblemList.Count(Count(Severity.Info), "note")}");
        text.AppendLine($"Collection: {Collection?.Describe() ?? CollectionMissing ?? "not checked"}");
        text.AppendLine($"Your character: {(PlayerRace is { } race ? RaceInfo.NameOf(race) : "not loaded")}");
        foreach (var (category, label) in ProblemList.Categories)
        {
            var findings = Findings.Where(finding => finding.Category == category).ToArray();
            if (findings.Length == 0)
                continue;
            text.AppendLine().AppendLine($"[{label}]");
            foreach (var finding in findings)
            {
                var severity = finding.Severity switch { Severity.Error => "ERROR", Severity.Warning => "WARNING", _ => "note" };
                text.AppendLine($"{severity} {finding.Code}: {finding.Title}{(finding.Where is { } where ? $" ({where})" : string.Empty)}");
                text.AppendLine($"  {finding.Detail}");
                foreach (var repair in finding.RepairIds.Select(Find).OfType<Repair>())
                    text.AppendLine($"  Fix: {repair.Title}");
                if (finding.RepairIds.Count == 0 && finding.Manual is { } manual)
                    text.AppendLine($"  What to do: {manual}");
            }
        }
        if (Notes.Count > 0)
        {
            text.AppendLine().AppendLine("[Notes]");
            foreach (var note in Notes)
                text.AppendLine(note);
        }
        // What the system said of a file it couldn't open names its full path.
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder));
        return text.ToString().Replace(folder, Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>A file redirections point at: its size, and how many of them do.</summary>
internal sealed record MappedFile(long Size, int Uses);
