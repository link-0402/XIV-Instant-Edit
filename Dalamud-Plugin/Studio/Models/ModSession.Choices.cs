using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Models;

/// <summary>Edits of combining and IMC groups' options, which carry no files themselves (see <see cref="PenumbraModMeta.AddChoice"/>).</summary>
internal sealed partial class ModSession
{
    /// <summary>Makes a group whose options switch parts of one item; returns its id.</summary>
    public string? AddImcGroup(string name, JObject imc)
    {
        string? id = null;
        return Edit($"Added the group {name}", meta => (id = meta.AddImcGroup(name, imc)) != null) ? id : null;
    }

    public bool AddChoice(string groupId, string name) => Edit($"Added {name}", meta => meta.AddChoice(groupId, name));

    public bool RenameChoice(string groupId, int index, string name)
        => name.Trim().Length > 0 && Edit($"Renamed {ChoiceName(groupId, index)}", meta => meta.RenameChoice(groupId, index, name.Trim()));

    public void SetChoiceDescription(string groupId, int index, string description)
        => Edit($"Description of {ChoiceName(groupId, index)}", meta => meta.SetChoiceDescription(groupId, index, description));

    /// <summary>Takes an option out with every combination it was in; their files stay in the mod folder, for Clean up to find.</summary>
    public void RemoveChoice(string groupId, int index)
    {
        if (Project is not { } project)
            return;
        var gone = new List<OptionRef>();
        var moved = new Dictionary<OptionRef, OptionRef>();
        var label = ChoiceName(groupId, index);
        if (TryRemove(project, label, meta => meta.RemoveChoice(groupId, index, out gone, out moved) ? [] : null) is { } removal)
            Forget(project, gone, moved, removal, label);
    }

    /// <summary>Moves an option one place; what is set up for its combinations here follows. False when nothing changed.</summary>
    public bool MoveChoice(string groupId, int index, int delta)
    {
        if (Project is not { } project)
            return false;
        bool done = false;
        var moved = new Dictionary<OptionRef, OptionRef>();
        if (!TryEditStructure(project, meta => done = meta.MoveChoice(groupId, index, delta, out moved), $"Moved {ChoiceName(groupId, index)}", () => moved) || !done)
            return false;
        Readdress(project, moved, new Dictionary<string, string>());
        return true;
    }

    public void SetImcOf(string groupId, JObject imc) => Edit($"Item of {GroupName(groupId)}", meta => meta.SetImcOf(groupId, imc));

    /// <summary>Gives an IMC group the look its item has in the mod (see <see cref="Services.ImcGroupLook.InMod"/>), for every variant it changes.</summary>
    public void UseItemLook(string groupId, JObject imc)
        => Edit($"Look of {GroupName(groupId)}", meta => meta.SetImcOf(groupId, imc) | meta.SetImcFlag(groupId, "OnlyAttributes", false));

    public void SetImcFlag(string groupId, string key, bool on) => Edit($"Variants of {GroupName(groupId)}", meta => meta.SetImcFlag(groupId, key, on));

    public void SetPartsOf(string groupId, int index, int parts) => Edit($"Parts of {ChoiceName(groupId, index)}", meta => meta.SetPartsOf(groupId, index, parts));

    private string ChoiceName(string groupId, int index) => Project?.Meta.FindGroupView(groupId)?.Options.ElementAtOrDefault(index)?.Name ?? "option";
}
