using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Models;

/// <summary>
/// The window's undo steps for replacements edited in the mod's files (a material, mesh materials, a texture path), in memory
/// only. Panels edit a replacement in place and then call <see cref="MarkDirty"/>, so a step is what differs from the copy kept
/// at the last one, once the edits settle: a burst of them is one step.
/// </summary>
internal sealed partial class ModSession
{
    // The replacements as the last step left them, by WriteConflict key, and when the user last changed one since.
    private Dictionary<string, ResourceReplacement> _kept = new(StringComparer.Ordinal);
    private DateTimeOffset? _editedAt;

    /// <summary>Raised with each step the user's edits of the replacements make.</summary>
    public event Action<ReplacementStep>? Stepped;

    /// <summary>
    /// Makes a step of the edits since the last one. A replacement made from a file outside the mod is left out: its write has a
    /// row in the save history.
    /// </summary>
    public void SettleStep()
    {
        if (_editedAt is not { } at || Project is not { } project)
            return;
        var was = _kept;
        KeepReplacements();
        var changes = was.Keys.Union(_kept.Keys)
            .Select(key => new ReplacementChange(was.GetValueOrDefault(key), _kept.GetValueOrDefault(key)))
            .Where(c => !Same(c.Before, c.After) && !Outside(c.Before, project) && !Outside(c.After, project))
            .ToList();
        if (changes.Count > 0)
            Stepped?.Invoke(new ReplacementStep(at, changes.Count == 1
                ? $"Set-up of {Path.GetFileName(changes[0].GamePath)}" : $"Set-up of {changes.Count} files", changes));
    }

    /// <summary>What changes the replacements until the result is disposed makes no step; the edits before it make theirs first.</summary>
    public IDisposable NoStep()
    {
        SettleStep();
        return new StepSkip(this);
    }

    private sealed class StepSkip(ModSession session) : IDisposable
    {
        public void Dispose() => session.KeepReplacements();
    }

    private void KeepReplacements()
    {
        _editedAt = null;
        _kept = new Dictionary<string, ResourceReplacement>(StringComparer.Ordinal);
        foreach (var replacement in Project?.Sidecar.Replacements ?? [])
            _kept.TryAdd(WriteConflict.KeyFor(OptionRef.Parse(replacement.Option), PathNormalizer.GamePath(replacement.GamePath)), replacement.Clone());
    }

    /// <summary>Whether the replacements of a step are as they were before it, or as it left them.</summary>
    public bool IsAt(ReplacementStep step, bool before)
        => step.Changes.All(c => Same(FindReplacement(c.GamePath, c.Option), before ? c.Before : c.After));

    /// <summary>
    /// Puts the replacements of a step back as they were before it (<paramref name="undo"/>) or as it left them; the next update
    /// writes the mod. False, with nothing changed, when one changed since, its option is gone, or it names a file no longer in the mod folder.
    /// </summary>
    public bool PutBack(ReplacementStep step, bool undo)
    {
        if (Project is not { } project || !IsAt(step, before: !undo))
            return false;
        var puts = step.Changes.Select(c => (c.Option, c.GamePath, Put: undo ? c.Before : c.After)).ToList();
        if (puts.Any(p => !project.Meta.OptionExists(p.Option) || Outside(p.Put, project)))
            return false;

        using var noStep = NoStep();
        var replacements = project.Sidecar.Replacements;
        foreach (var (option, gamePath, put) in puts)
        {
            var existing = FindReplacement(gamePath, option);
            if (put == null)
                replacements.Remove(existing!);
            else if (existing != null)
                replacements[replacements.IndexOf(existing)] = put.Clone();
            else
                replacements.Add(put.Clone());
        }
        TouchReplacements();
        return true;
    }

    private static bool Same(ResourceReplacement? a, ResourceReplacement? b)
        => a == null || b == null ? a == b : LiveReconciler.Same(a, b);

    private static bool Outside(ResourceReplacement? replacement, ModProject project)
        => replacement != null && SourceLinks.LinksOutside(replacement, project.FolderPath);
}
