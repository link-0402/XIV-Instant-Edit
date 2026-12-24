using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Services.Library;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Studio.Services.Check;

/// <summary>The player's collection: what other mods provide that this mod lacks, and which of its files they override.</summary>
internal sealed partial class ModCheck
{
    private readonly List<(CheckMapping Mapping, string Provider)> _overridden = new();

    private void ResolveExternal()
    {
        if (_input.Collection is not { } live)
            return;
        var pending = _requests.Where(r => r.Resolution.Source is ResolutionSource.Unresolved or ResolutionSource.Conditional or ResolutionSource.Exclusive)
            .Select(r => r.Path)
            .Concat(SkinRequests().Select(s => s.Path).Where(path => !_game.Exists(path)))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var checkOverrides = live.Context.ModEnabled == true;
        var defaults = checkOverrides
            ? _model.Mappings.Where(m => ReferenceEquals(m.Container, _default) && !m.Shadowed && ResourceNaming.HasValidRoot(m.Key)).Take(2000).ToList()
            : new List<CheckMapping>();
        var all = pending.Concat(defaults.Select(m => m.Key)).Distinct(StringComparer.Ordinal).ToList();
        if (all.Count == 0)
            return;

        IReadOnlyDictionary<string, string?> resolved;
        try
        {
            resolved = live.Resolve(all);
        }
        catch (Exception ex)
        {
            _notes.Add($"Could not check your Penumbra collection: {ex.Message}");
            return;
        }

        foreach (var path in pending)
            _external[path] = resolved.GetValueOrDefault(path) is { } target ? live.ModOf(target) ?? $"swapped to {target}" : null;
        foreach (var request in _requests.Where(r => r.Resolution.Source == ResolutionSource.Unresolved))
            if (_external.GetValueOrDefault(request.Path) is { } provider)
                request.Resolution = new PathResolution(ResolutionSource.External, request.Path, Detail: provider);

        var root = Path.GetFullPath(_input.Folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var mapping in defaults)
        {
            if (resolved.GetValueOrDefault(mapping.Key) is not { } target || !Path.IsPathRooted(target))
                continue;
            if (Path.GetFullPath(target).StartsWith(root, StringComparison.OrdinalIgnoreCase))
                continue;
            _overridden.Add((mapping, live.ModOf(target) ?? target));
        }
    }

    /// <summary>The folders of identical copies of this mod.</summary>
    private IReadOnlyList<string> _copies = Array.Empty<string>();

    private void FindCopies(IProgress<CheckProgress>? progress)
    {
        if (_input.Similar.Count < 2)
            return;
        var own = Path.GetFileName(Path.TrimEndingDirectorySeparator(_input.Folder));
        var sets = DuplicateModScan.Find(_input.Similar, folder => DuplicateModScan.Fingerprint(folder, _token, _input.Hashes), progress, _token);
        _copies = sets.FirstOrDefault(set => set.Contains(own, StringComparer.OrdinalIgnoreCase))
            ?.Where(folder => !folder.Equals(own, StringComparison.OrdinalIgnoreCase)).ToArray() ?? Array.Empty<string>();
    }

    private void LiveFindings()
    {
        if (_copies.Count > 0)
            AddFinding("X006", "X006", CheckCategory.Dependencies, Severity.Info, "Installed twice",
                $"{string.Join(", ", _copies)} {(_copies.Count == 1 ? "is an identical copy" : "are identical copies")} of this mod.",
                manual: "Keep one and delete the others in Penumbra.");
        if (_input.Collection?.Context is not { } live)
            return;
        if (live.ModEnabled == false)
            AddFinding("X003", "X003", CheckCategory.Dependencies, Severity.Warning, "Mod is disabled in your collection",
                $"This mod is disabled in {live.Name}, so your character is not using it.{(live.EnabledAnywhere == false ? " It is not enabled in any collection." : string.Empty)}");
        foreach (var group in _overridden.GroupBy(o => o.Provider))
            AddFinding($"X004:{group.Key}", "X004", CheckCategory.Dependencies, Severity.Warning, "Another mod replaces some of this mod's files",
                $"{group.Key} replaces {group.Count()} of this mod's files in {live.Name} (for example {string.Join(", ", group.Take(3).Select(o => o.Mapping.Key))}). Raise this mod's priority in Penumbra to make it win.",
                group.First().Mapping.Key);
    }
}
