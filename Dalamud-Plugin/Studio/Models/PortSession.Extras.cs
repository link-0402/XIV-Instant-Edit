using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Models;

/// <summary>
/// What an option (or the default files) of the modpack carries beside its items: loose files, file swaps and metadata
/// entries, each at a game path or of a game entry the user typed.
/// </summary>
internal sealed partial class PortSession
{
    /// <summary>What a place carries beside its items; the default files' for a place no longer there.</summary>
    public PackExtras ExtrasOf(string? place) => Find(place)?.Option.Extras ?? _store.Extras;

    /// <summary>Whether any place carries something beside items.</summary>
    public bool HasExtras => !_store.Extras.IsEmpty || Groups.Exists(g => g.Options.Exists(o => !o.Extras.IsEmpty));

    /// <summary>Whether nothing is in the modpack yet: no item, option, name or anything else a build would write.</summary>
    public bool IsBlank => Items.Count == 0 && Groups.Count == 0 && string.IsNullOrWhiteSpace(ModName) && !HasExtras;

    /// <summary>A place's loose files, swaps and metadata entries, as the panel both windows share edits them.</summary>
    public IPlaceEntries Entries(string place) => new DraftEntries(this, place);

    /// <summary>
    /// Adds files (and those in folders) to a place at the game paths their own folders give them; a loose file already at
    /// one is replaced. Returns the ones no path is sure for, each with a guess or "".
    /// </summary>
    private List<PackFile> AddFiles(string place, IEnumerable<string> dropped, Func<string, bool> inGame)
    {
        if (!Exists(place))
            return [];
        var all = dropped.ToList();
        var folders = all.Where(Directory.Exists).ToList();
        var files = all.Except(folders).Concat(DroppedGamePaths.FilesIn(folders, out bool more));
        var ask = new List<PackFile>();
        int added = 0;
        string? refused = null;
        foreach (var file in files)
        {
            if (DroppedGamePaths.Of(file, inGame) is not { Sure: true } at)
            {
                ask.Add(new PackFile { GamePath = DroppedGamePaths.Of(file, inGame)?.Path ?? string.Empty, Source = file });
                continue;
            }
            if (PutFile(place, null, at.Path, file, replace: true) is { } why)
                refused ??= $"{Path.GetFileName(file)}: {why}";
            else
                added++;
        }
        if (added > 0)
            MarkDirty();
        if (refused != null)
            Notify(refused, Severity.Warning);
        else if (more)
            Notify($"Added the first {DroppedGamePaths.MaxFiles} files.", Severity.Warning);
        else if (added > 0)
            Notify($"Added {added} file(s) to {Label(place)}.", Severity.Info);
        return ask;
    }

    /// <summary>Puts a file into a place's list without saving; returns why it can't go there, or null.</summary>
    private string? PutFile(string place, string? was, string gamePath, string source, bool replace = false)
    {
        if (!Exists(place))
            return "This option is no longer in the mod.";
        var extras = ExtrasOf(place);
        gamePath = PathNormalizer.GamePath(gamePath);
        bool There(string path) => path != was && Taken(extras, path);
        if (replace && extras.Files.Find(f => PathNormalizer.SameGamePath(f.GamePath, gamePath)) is { } there)
        {
            there.Source = source;
            return null;
        }
        if (PathEntries.WhyNotFile(gamePath, source, There) is { } why)
            return why;
        if (!ResourceKinds.Accepts(gamePath, source))
            return $"{Path.GetFileName(source)} can't be used as a {Path.GetExtension(gamePath)} file.";
        if (extras.Files.Find(f => f.GamePath == was) is { } old)
            (old.GamePath, old.Source) = (gamePath, source);
        else
            extras.Files.Add(new PackFile { GamePath = gamePath, Source = source });
        return null;
    }

    private static bool Taken(PackExtras extras, string path)
        => extras.Files.Exists(f => PathNormalizer.SameGamePath(f.GamePath, path)) || extras.Swaps.Exists(s => PathNormalizer.SameGamePath(s.GamePath, path));

    /// <summary>One place of the draft; every edit is one Undo step.</summary>
    private sealed class DraftEntries(PortSession session, string place) : IPlaceEntries
    {
        private PackExtras Extras => session.ExtrasOf(place);

        public string Id => "draft:" + place;
        public int Revision => session.Revision;
        public bool TakesFiles => true;

        public IReadOnlyList<PlaceEntry> Read() =>
        [
            .. Extras.Files.Select(f => PlaceEntry.File(f.GamePath, f.Source, BuildPaths.Missing(f.Source))),
            .. Extras.Swaps.Select(s => PlaceEntry.Swap(s.GamePath, s.Target)),
            .. Extras.Manipulations.Select(m => PlaceEntry.Metadata(JObject.Parse(m))),
        ];

        public List<PackFile> AddFiles(IEnumerable<string> dropped, Func<string, bool> inGame) => session.AddFiles(place, dropped, inGame);

        public string? SetFile(string? was, string gamePath, string source)
        {
            if (session.PutFile(place, was, gamePath, source) is { } why)
                return why;
            session.MarkDirty();
            return null;
        }

        public string? SetSwap(string? was, string gamePath, string target)
        {
            if (PathEntries.WhyNotSwap(gamePath, target, path => path != was && Taken(Extras, path)) is { } why)
                return why;
            var swap = new PackSwap { GamePath = PathNormalizer.GamePath(gamePath), Target = PathNormalizer.GamePath(target) };
            int at = Extras.Swaps.FindIndex(s => s.GamePath == was);
            if (at >= 0)
                Extras.Swaps[at] = swap;
            else
                Extras.Swaps.Add(swap);
            session.MarkDirty();
            return null;
        }

        public string? SetMetadata(string? was, JObject json)
        {
            int At(string? identity) => Extras.Manipulations.FindIndex(m => PackExtras.Identity(m) == identity);
            if (PlaceEntryRules.WhyNotMetadata(was, json, identity => At(identity) >= 0) is { } why)
                return why;
            var text = json.ToString(Formatting.None);
            int at = At(was);
            if (was != null && at >= 0)
                Extras.Manipulations[at] = text;
            else
                Extras.Manipulations.Add(text);
            session.MarkDirty();
            return null;
        }

        public void Remove(PlaceEntry entry)
        {
            int gone = entry.Kind switch
            {
                PlaceEntryKind.File => Extras.Files.RemoveAll(f => PathNormalizer.GamePath(f.GamePath) == entry.Key),
                PlaceEntryKind.Swap => Extras.Swaps.RemoveAll(s => PathNormalizer.GamePath(s.GamePath) == entry.Key),
                _                   => Extras.Manipulations.RemoveAll(m => PackExtras.Identity(m) == entry.Key),
            };
            if (gone > 0)
                session.MarkDirty();
        }
    }
}
