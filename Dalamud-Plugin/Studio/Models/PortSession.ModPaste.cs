using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Models;

/// <summary>
/// Pasting what was copied in a mod window into the modpack: its files become loose files that point into that mod's
/// folder until the build copies them, and its swaps and metadata come along.
/// </summary>
internal sealed partial class PortSession
{
    // Without a host (a regression run) the session keeps the copy itself.
    private ModClip? _modCopy;

    /// <summary>What was last copied in a mod window; a copy or cut made here takes its place, as one clipboard has one content.</summary>
    internal ModClip? ModCopy
    {
        get => _host == null ? _modCopy : _host.Clipboard;
        set
        {
            if (_host == null)
                _modCopy = value;
            else
                _host.Clipboard = value;
        }
    }

    /// <summary>Whether what was copied is a whole group, which goes beside the groups.</summary>
    public bool CopyIsGroup => ModCopy is { } copy ? copy.Kind == ModClipKind.Group : Clip is { Option: null };

    private static string PasteLabel(ModClip copy, PackPaste target) => copy.Kind switch
    {
        ModClipKind.Group when target.Place == null                          => $"Paste the group {copy.Name}",
        ModClipKind.Option when target.Place != null                         => $"Paste {copy.Name} into it",
        ModClipKind.Option when target.Group != null                         => $"Paste {copy.Name} as an option",
        ModClipKind.Files when target.Place != null && copy.FileCount == 1   => $"Paste {copy.Name}",
        ModClipKind.Files when target.Place != null                          => $"Paste {copy.FileCount} files",
        _                                                                    => "Paste",
    };

    private string? WhyNotPaste(ModClip copy, PackPaste target)
    {
        switch (copy.Kind)
        {
            case ModClipKind.Group:
                return target.Place != null ? GroupInPlace
                     : IsType(copy.Content, ModGroupType.Single) || IsType(copy.Content, ModGroupType.Multi) ? null
                     : !IsType(copy.Content, ModGroupType.Combining) ? "Only groups that carry files can be pasted here."
                     : (copy.Content["Options"] as JArray)?.Count > MaxChoices ? $"A combining group can have at most {MaxChoices} options."
                     : null;
            case ModClipKind.Files when target.Place == null:
                return "Paste files into an option.";
            case ModClipKind.Option when target.Place == null && target.Group == null:
                return OptionOnMod;
        }
        if (target.Place != null)
            return Exists(target.Place) ? null : "This option is no longer in the mod.";
        return FindGroup(target.Group!.Value) is { } into ? WhyNoDuplicate(into) : GroupGone;
    }

    /// <summary>Ctrl+V on an option: a copied option goes after it, copied files into it. False when a group was copied.</summary>
    private bool PasteAfter(ModClip copy, PackGroup group, PackOption beside)
    {
        if (copy.Kind == ModClipKind.Group)
            return false;
        if (copy.Kind == ModClipKind.Files || group.Combining)
            Paste(copy, PackPaste.IntoPlace(PackPlace.Of(group.Id, beside.Id)));
        else if (WhyNoDuplicate(group) is { } why)
            Notify(why, Severity.Warning);
        else
            PasteOption(copy, group, group.Options.IndexOf(beside) + 1);
        return true;
    }

    private void Paste(ModClip copy, PackPaste target)
    {
        if (copy.Kind == ModClipKind.Group)
        {
            PasteGroup(copy);
            return;
        }
        if (target.Place is not { } place)
        {
            var into = FindGroup(target.Group!.Value)!;
            PasteOption(copy, into, into.Options.Count);
            return;
        }
        var pasted = Read(copy.Content, copy.SourceFolder, out int missing);
        int replaced = ExtrasOf(place).Put(pasted);
        MarkDirty();
        SayPasted($"Pasted {pasted.Count} {(pasted.Count == 1 ? "entry" : "entries")} into {Label(place)}{(replaced > 0 ? $", replacing {replaced}" : string.Empty)}.", missing, copy);
    }

    private void PasteOption(ModClip copy, PackGroup into, int at)
    {
        var option = OptionOf(copy.Content, copy.SourceFolder, out int missing);
        option.Name = ModPaste.UniqueName(into.Options.Select(o => o.Name), copy.Name);
        into.Options.Insert(at, option);
        MarkDirty();
        Focus(Target.ForPackOption(PackPlace.Of(into.Id, option.Id)));
        SayPasted($"Pasted {option.Name} into {into.Name}.", missing, copy);
    }

    private void PasteGroup(ModClip copy)
    {
        var from = copy.Content;
        var group = new PackGroup
        {
            Name        = ModPaste.UniqueName(Groups.Select(g => g.Name), copy.Name),
            Description = (string?)from["Description"] ?? string.Empty,
            Multi       = IsType(from, ModGroupType.Multi),
            Combining   = IsType(from, ModGroupType.Combining),
            Priority    = JsonNumbers.GetInt(from["Priority"], 0),
            Page        = Math.Max(0, JsonNumbers.GetInt(from["Page"], 0)),
        };
        int missing = 0;
        // A combining group's options are what players tick, and its containers what each combination of them carries.
        var options = (from["Options"] as JArray ?? []).OfType<JObject>().ToList();
        var carriers = options;
        if (group.Combining)
        {
            group.Choices.AddRange(options.Select(json => new PackChoice
            {
                Name        = (string?)json["Name"] is { Length: > 0 } name ? name : "Option",
                Description = (string?)json["Description"] ?? string.Empty,
            }));
            carriers = (from["Containers"] as JArray ?? []).Select(json => json as JObject ?? []).Take(1 << options.Count).ToList();
            while (carriers.Count < 1 << options.Count)
                carriers.Add([]);
        }
        foreach (var json in carriers)
        {
            group.Options.Add(OptionOf(json, copy.SourceFolder, out int gone));
            missing += gone;
        }
        if (group.Combining)
            group.NameCombinations();
        // A Single group's default is an option's number, a Multi or combining group's a bit for each option.
        long picks = from["DefaultSettings"] is JValue { Type: JTokenType.Integer } value ? (long)value : 0;
        for (int i = 0; i < group.Choices.Count; i++)
            group.Choices[i].OnByDefault = (picks & 1L << i) != 0;
        for (int i = 0; !group.Combining && i < group.Options.Count && i < 63; i++)
            group.Options[i].OnByDefault = group.Multi ? (picks & 1L << i) != 0 : picks == i;
        Groups.Add(group);
        MarkDirty();
        Focus(Target.ForPackGroup(group.Id));
        SayPasted($"Pasted the group {group.Name}.", missing, copy);
    }

    private void SayPasted(string done, int missing, ModClip copy)
        => Notify(missing > 0 ? $"{done} Skipped {missing} missing file(s) from {copy.SourceName}." : done, missing > 0 ? Severity.Warning : Severity.Info);

    private static bool IsType(JObject group, ModGroupType type)
        => string.Equals((string?)group["Type"] ?? "Single", type.ToString(), StringComparison.OrdinalIgnoreCase);

    private static PackOption OptionOf(JObject json, string folder, out int missing) => new()
    {
        Name        = (string?)json["Name"] is { Length: > 0 } name ? name : "Option",
        Description = (string?)json["Description"] ?? string.Empty,
        Priority    = JsonNumbers.GetInt(json["Priority"], 0),
        Extras      = Read(json, folder, out missing),
    };

    /// <summary>What an option of a mod carries, with each file where it is in that mod's folder; <paramref name="missing"/> counts those not there.</summary>
    private static PackExtras Read(JObject carrier, string folder, out int missing)
    {
        missing = 0;
        var read = new PackExtras();
        foreach (var file in (carrier["Files"] as JObject)?.Properties() ?? [])
            if (ModPaste.SourceFile(folder, (string?)file.Value ?? string.Empty) is { } source)
                read.Files.Add(new PackFile { GamePath = PathNormalizer.GamePath(file.Name), Source = source });
            else
                missing++;
        foreach (var swap in (carrier["FileSwaps"] as JObject)?.Properties() ?? [])
            read.Swaps.Add(new PackSwap { GamePath = PathNormalizer.GamePath(swap.Name), Target = PathNormalizer.GamePath((string?)swap.Value ?? string.Empty) });
        read.Manipulations.AddRange((carrier["Manipulations"] as JArray ?? []).OfType<JObject>().Select(m => m.ToString(Formatting.None)));
        return read;
    }
}
