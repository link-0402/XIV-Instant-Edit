using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Models;

/// <summary>The file swaps and metadata entries of a mod's options, edited one at a time: each edit is one save history row.</summary>
internal sealed partial class ModSession
{
    /// <summary>An option's (or the default files') swaps and metadata entries, as the panel both windows share edits them.</summary>
    public IPlaceEntries Entries(OptionRef option) => new ModEntries(this, option);

    private const string NotSaved = "The change could not be saved.";

    /// <summary>One option of the mod. A mod's own files are its nodes, so they aren't listed.</summary>
    private sealed class ModEntries(ModSession session, OptionRef option) : IPlaceEntries
    {
        public string Id => $"{session.Project?.FolderPath}|{option.Serialize()}";
        // The project's counts a meta.json read again too: that one's own starts over.
        public int Revision => HashCode.Combine(session.Project?.Revision ?? -1, session.Project?.Meta.Revision ?? -1, session.Revision);
        public bool TakesFiles => false;

        public IReadOnlyList<PlaceEntry> Read()
        {
            if (session.Project is not { } project)
                return [];
            var owners = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var edit in project.Sidecar.Manipulations.Where(m => !m.Removes && OptionRef.Parse(m.Option) == option))
                owners[edit.Identity] = edit.Label;
            return
            [
                .. project.Meta.SwapsOf(option).Select(s => PlaceEntry.Swap(s.GamePath, s.Target)),
                .. project.Meta.Manipulations(option).Select(m => PlaceEntry.Metadata((JObject)m.DeepClone(), owners.GetValueOrDefault(PenumbraModMeta.IdentityOf(m)))),
            ];
        }

        public string? SetFile(string? was, string gamePath, string source) => throw new NotSupportedException();
        public List<PackFile> AddFiles(IEnumerable<string> dropped, Func<string, bool> inGame) => throw new NotSupportedException();

        public string? SetSwap(string? was, string gamePath, string target)
        {
            if (session.Project is not { } project || !project.Meta.OptionExists(option))
                return "This option is no longer in the mod.";
            bool Taken(string path) => path != was && (project.Meta.TryGetFile(option, path, out _)
                || project.Meta.SwapsOf(option).Any(s => PathNormalizer.SameGamePath(s.GamePath, path)));
            if (PathEntries.WhyNotSwap(gamePath, target, Taken) is { } why)
                return why;
            var (from, to) = (PathNormalizer.GamePath(gamePath), PathNormalizer.GamePath(target));
            if (project.Meta.SwapsOf(option).Any(s => s.GamePath == from && s.Target == to))
                return null;
            return session.Edit($"File swap of {Path.GetFileName(from)}", meta =>
            {
                if (was != null && was != from)
                    meta.RemoveSwap(option, was);
                meta.SetSwap(option, from, to);
                return true;
            }) ? null : NotSaved;
        }

        public string? SetMetadata(string? was, JObject json)
        {
            if (session.Project is not { } project || !project.Meta.OptionExists(option))
                return "This option is no longer in the mod.";
            if (PlaceEntryRules.WhyNotMetadata(was, json, identity => project.Meta.FindManipulation(option, identity) != null) is { } why)
                return why;
            var identity = PenumbraModMeta.IdentityOf(json);
            if (project.Meta.FindManipulation(option, identity) is { } now && JToken.DeepEquals(now, json))
                return null;
            return session.Edit($"Metadata: {MetaEntryForm.Title(json)}", meta =>
            {
                if (was != null && was != identity)
                    meta.RemoveManipulation(option, was);
                meta.UpsertManipulation(option, (JObject)json.DeepClone());
                return true;
            }) ? null : NotSaved;
        }

        public void Remove(PlaceEntry entry)
        {
            if (entry.Owner != null)
                return;
            if (entry.Kind == PlaceEntryKind.Swap)
                session.Edit($"Removed the file swap of {entry.Title}", meta => meta.RemoveSwap(option, entry.Key));
            else
                session.Edit($"Removed metadata: {entry.Title}", meta => meta.RemoveManipulation(option, entry.Key));
        }
    }
}
