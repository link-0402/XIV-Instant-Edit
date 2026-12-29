using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Models;

/// <summary>
/// Adding files to a slot of variants (a race model or a texture) and replacing one of them. A file picked by hand is always
/// wanted: it gets its option even when that option was removed before. A replaced file's option, with its name, stays.
/// </summary>
internal sealed partial class PortSession
{
    /// <summary>Adds model files to a race's variants, each with its option. Returns how many weren't there yet.</summary>
    public int AddVariants(RaceModelEntry model, IReadOnlyList<string> files)
    {
        int before = model.VariantPaths.Count;
        foreach (var file in files)
            if (!model.VariantPaths.Contains(file, StringComparer.OrdinalIgnoreCase))
                model.VariantPaths.Add(file);
        model.IsVanillaDummy = false;
        TakeIn(model, files);
        return model.VariantPaths.Count - before;
    }

    /// <summary>Adds images, and the images of folders, to a texture's variants, each with its option. Returns how many weren't there yet.</summary>
    public int AddVariants(TextureSlot tex, IReadOnlyList<string> paths)
    {
        int added = TextureSources.AddVariantImages(tex, paths);
        TakeIn(tex, paths);
        return added;
    }

    /// <summary>Whether a variant file has no option because that option was removed.</summary>
    public bool IsLeftOut(object slot, string file)
        => GroupOf(slot) is { } group && VariantKeysOf(slot).TryGetValue(file, out var key) && group.IsLeftOut(key) && OptionFor(group, key) == null;

    /// <summary>Gives a left out variant file its option again.</summary>
    public void BringBack(object slot, string file)
    {
        if (GroupOf(slot) is { } group && VariantKeysOf(slot).TryGetValue(file, out var key))
            BringBack(group, key);
    }

    /// <summary>The variant file of a slot that goes into <paramref name="place"/>, or null.</summary>
    public string? VariantFileIn(object slot, string place)
        => Find(place) is { } found && GroupOf(slot) == found.Group ? FilesIn(found.Group, found.Option, slot).FirstOrDefault() : null;

    /// <summary>The race model or texture slot <paramref name="target"/> names, or null.</summary>
    public object? SlotOf(Target target)
        => FindItem(target.Item) is not { } item ? null : target.Kind switch
        {
            TargetKind.Model when target.Index >= 0 && target.Index < item.Models.Count => item.Models[target.Index],
            TargetKind.Texture when target.Index >= 0 && target.Index < item.Materials.Count
                                    && target.SubIndex >= 0 && target.SubIndex < item.Materials[target.Index].Textures.Count
                => item.Materials[target.Index].Textures[target.SubIndex],
            _ => null,
        };

    /// <summary>
    /// Puts <paramref name="file"/> in the place of variant file <paramref name="current"/>: the same option, which keeps its name, and
    /// the same mesh materials. False when refused (the reason in the status): nothing changed.
    /// </summary>
    public bool ReplaceVariant(object slot, string current, string file)
    {
        RefreshVariantFiles();
        if (!VariantKeysOf(slot).TryGetValue(current, out var key))
        {
            Notify("This file is no longer in the list.", Severity.Warning);
            return false;
        }
        bool same = string.Equals(current, file, StringComparison.OrdinalIgnoreCase);
        if (!same && Refused(WhyNotTaken(slot, file)))
            return false;

        var (paths, names) = ListOf(slot);
        if (!same)
        {
            RemoveLeftOutFile(slot, file);
            KeepNamesBeside(slot, file, names);
            paths[paths.FindIndex(p => string.Equals(p, current, StringComparison.OrdinalIgnoreCase))] = file;
            if (slot is TextureSlot tex && string.Equals(tex.SourcePath, current, StringComparison.OrdinalIgnoreCase))
                tex.SourcePath = file;   // the variant a dyeable diffuse is made from
            // Back in the list later, the old file is a new one.
            names.RemoveAll(n => string.Equals(n.File, current, StringComparison.OrdinalIgnoreCase));
            NameVariant(names, file, key);
        }
        TakeIn(slot, [file]);
        return true;
    }

    /// <summary>
    /// Has option <paramref name="place"/> of a slot's group take <paramref name="file"/>: in the place of the file it has, or as its first.
    /// False when refused (the reason in the status): nothing changed.
    /// </summary>
    private bool SetVariantIn(object slot, string place, string file)
    {
        if (Refused(WhyNoVariantIn(GroupOf(slot)?.Id, place)))
            return false;
        RefreshVariantFiles();
        if (VariantFileIn(slot, place) is { } current)
            return ReplaceVariant(slot, current, file);
        if (Refused(WhyNotTaken(slot, file)))
            return false;

        var (group, option) = Find(place)!.Value;
        // An option made by hand is found by its name until it has a file; from then on a new name must not lose it.
        if (option.Key.Length == 0)
            option.Key = Services.Project.ModPaste.UniqueName(group.Options.SelectMany(o => o.AlsoKeys.Prepend(o.Key)), option.Name);
        RemoveLeftOutFile(slot, file);
        var (paths, names) = ListOf(slot);
        KeepNamesBeside(slot, file, names);
        paths.Add(file);
        NameVariant(names, file, option.Key);
        TakeIn(slot, [file]);
        return true;
    }

    /// <summary>Why a slot of variants filling group <paramref name="group"/> has no file to change in <paramref name="place"/>: only the options of its group do.</summary>
    private string? WhyNoVariantIn(Guid? group, string place)
        => group is { } id && Find(place)?.Group.Id == id ? null : NoVariants;

    /// <summary>Why a slot can't take <paramref name="file"/> for an option: another option has it. One that was left out is free.</summary>
    private string? WhyNotTaken(object slot, string file)
        => VariantKeysOf(slot).TryGetValue(file, out var key) && !IsLeftOut(slot, file)
            ? $"{Path.GetFileName(file)} is already in {(GroupOf(slot) is { } group ? OptionFor(group, key)?.Name : null) ?? "the list"}."
            : null;

    private PackGroup? GroupOf(object slot) => slot switch
    {
        RaceModelEntry model => VariantGroupOf(model),
        TextureSlot tex      => VariantGroupOf(tex),
        _                    => null,
    };

    /// <summary>A slot's own list of variant files, which a texture still reading a folder gets first, and the names it keeps for them.</summary>
    private static (List<string> Paths, List<VariantName> Names) ListOf(object slot)
    {
        if (slot is RaceModelEntry model)
            return (model.VariantPaths, model.VariantNames);
        var tex = (TextureSlot)slot;
        TextureSources.ListFolder(tex);
        return (tex.VariantPaths, tex.VariantNames);
    }

    /// <summary>Has the files called like <paramref name="file"/> keep the names they have: one that comes in with a name of its own would take theirs.</summary>
    private void KeepNamesBeside(object slot, string file, List<VariantName> names)
    {
        foreach (var (other, key) in VariantKeysOf(slot))
            if (string.Equals(VariantKey(other), VariantKey(file), StringComparison.OrdinalIgnoreCase) && !string.Equals(other, file, StringComparison.OrdinalIgnoreCase))
                NameVariant(names, other, key);
    }

    private static void NameVariant(List<VariantName> names, string file, string key)
    {
        names.RemoveAll(n => string.Equals(n.File, file, StringComparison.OrdinalIgnoreCase));
        names.Add(new VariantName { File = file, Key = key });
    }

    /// <summary>Takes a left out file off a slot's list, so it can go into another option.</summary>
    private static void RemoveLeftOutFile(object slot, string file)
    {
        var (paths, _) = ListOf(slot);
        int at = paths.FindIndex(p => string.Equals(p, file, StringComparison.OrdinalIgnoreCase));
        if (at < 0)
            return;
        if (slot is RaceModelEntry model)
            model.RemoveVariant(at);   // its mesh materials go too
        else
            paths.RemoveAt(at);
    }

    /// <summary>After files were picked for a slot: none of them (nor of the folders among them) stays left out, and each gets its option.</summary>
    private void TakeIn(object slot, IReadOnlyList<string> picked)
    {
        MarkDirty();
        RefreshVariantFiles();
        if (GroupOf(slot) is { } group)
        {
            var paths = picked.Select(Path.TrimEndingDirectorySeparator).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (file, key) in VariantKeysOf(slot))
                if (paths.Contains(file) || Path.GetDirectoryName(file) is { } folder && paths.Contains(folder))
                    group.LeftOut.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        }
        SyncVariantGroups();
    }
}
