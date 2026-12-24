using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Models;

internal enum PlaceEntryKind { File, Swap, Metadata }

/// <summary>
/// One entry of an option (or the default files) that is typed rather than set up with an item: a file at a game path,
/// a file swap or a metadata entry. <see cref="Key"/> tells it apart from the others of its kind: a game path, or a
/// manipulation's identity.
/// </summary>
internal sealed record PlaceEntry(PlaceEntryKind Kind, string Key, string Title, string Detail)
{
    /// <summary>The file, or the game path loaded instead.</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>A metadata entry's JSON.</summary>
    public JObject? Json { get; init; }

    /// <summary>What wrote it, when that isn't typing: an item set up here writes it again, so it is changed there.</summary>
    public string? Owner { get; init; }

    /// <summary>What is wrong with it, or null.</summary>
    public string? Problem { get; init; }

    public static PlaceEntry Swap(string gamePath, string target)
        => new(PlaceEntryKind.Swap, PathNormalizer.GamePath(gamePath), System.IO.Path.GetFileName(gamePath), $"loads {System.IO.Path.GetFileName(target)}")
        {
            Source = target,
        };

    public static PlaceEntry Metadata(JObject json, string? owner = null)
        => new(PlaceEntryKind.Metadata, PenumbraModMeta.IdentityOf(json), MetaEntryForm.Title(json), Said(json)) { Json = json, Owner = owner };

    /// <summary>The kind as Penumbra's tabs name it, and what the entry sets.</summary>
    private static string Said(JObject json)
    {
        var kind = MetaEntryForm.TypeOf(json) is MetaType.GlobalEqp ? "EQP" : (json.Value<string>("Type") ?? string.Empty).ToUpperInvariant();
        return MetaEntryForm.Value(json) is { Length: > 0 } value ? $"{kind} · {value}" : kind;
    }

    public static PlaceEntry File(string gamePath, string source, bool missing)
        => new(PlaceEntryKind.File, PathNormalizer.GamePath(gamePath), System.IO.Path.GetFileName(gamePath), $"from {System.IO.Path.GetFileName(source)}")
        {
            Source = source, Problem = missing ? "File not found." : null,
        };

    /// <summary>Whether every word of <paramref name="search"/> is in what the entry says.</summary>
    public bool Matches(string search)
    {
        var text = $"{Title} {Detail} {Key} {Source} {(Json == null ? string.Empty : MetaEntryForm.LabelOf(MetaEntryForm.TypeOf(Json)))}";
        return search.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// The typed entries of one option (or the default files), of the draft or of an open mod, for the panel both windows
/// share. A Set returns why it was refused, or null once done; <c>was</c> is the <see cref="PlaceEntry.Key"/> of the
/// entry it changes, null for a new one.
/// </summary>
internal interface IPlaceEntries
{
    /// <summary>Which place of which document this is.</summary>
    string Id { get; }

    /// <summary>Changes whenever the entries may have.</summary>
    int Revision { get; }

    /// <summary>Whether files are entries here too: in the draft; a mod's own files are its nodes.</summary>
    bool TakesFiles { get; }

    IReadOnlyList<PlaceEntry> Read();

    string? SetSwap(string? was, string gamePath, string target);
    string? SetMetadata(string? was, JObject json);
    string? SetFile(string? was, string gamePath, string source);
    void Remove(PlaceEntry entry);

    /// <summary>Adds dropped files and folders at the game paths their folders give; returns those no path is sure for, each with a guess or "".</summary>
    List<PackFile> AddFiles(IEnumerable<string> dropped, Func<string, bool> inGame);
}

/// <summary>What both kinds of place check before an entry is set.</summary>
internal static class PlaceEntryRules
{
    public const string HasEntry = "This option already has an entry for that.";

    /// <summary>Why a metadata entry can't be set over <paramref name="was"/>, or null.</summary>
    public static string? WhyNotMetadata(string? was, JObject json, Func<string, bool> taken)
    {
        if (MetaEntryForm.Problem(json) is { } problem)
            return problem;
        var identity = PenumbraModMeta.IdentityOf(json);
        return identity != was && taken(identity) ? HasEntry : null;
    }
}
