using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Models;

/// <summary>Putting the modpack aside under a name, and opening one put aside.</summary>
internal sealed partial class PortSession
{
    /// <summary>
    /// The modpack as it is now, to be saved under <paramref name="name"/>. The id of the mod it built stays out: built after
    /// it is opened again it makes a mod of its own, as after Start over.
    /// </summary>
    public SavedPack SaveAs(string name) => new()
    {
        Name    = name.Trim(),
        Saved   = DateTime.UtcNow,
        Items   = Items.Count,
        Version = Draft.ModVersion,
        Website = Draft.ModWebsite,
        Draft   = Draft.SnapshotForFile(Items, ModName, ModDescription),
    };

    /// <summary>Whether the modpack as it is now isn't in <paramref name="saved"/>; a blank one has nothing to lose.</summary>
    public bool IsUnsaved(IEnumerable<SavedPack> saved)
    {
        if (IsBlank)
            return false;
        var now = Draft.SnapshotForFile(Items, ModName, ModDescription);
        return !saved.Any(p => p.Draft == now);
    }

    /// <summary>Puts a saved modpack in place of this one: one Undo step. False, with nothing changed, when it can't be read.</summary>
    public bool Open(SavedPack pack)
    {
        string state;
        try
        {
            state = Draft.FromFile(pack.Draft);
        }
        catch (Exception e) when (e is Newtonsoft.Json.JsonException or InvalidOperationException)
        {
            Notify($"{pack.Name} could not be read.", Severity.Error);
            return false;
        }
        RestoreDraft(state);
        Selection = null;
        _addInto = null;
        DyeableBuild.Clear();
        Draft.Opened(pack);
        _undo?.Edited();
        Notify($"Opened {pack.Name}.", Severity.Info);
        return true;
    }
}
