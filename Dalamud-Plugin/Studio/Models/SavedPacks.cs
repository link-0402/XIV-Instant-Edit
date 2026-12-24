using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Services;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json;

namespace InstantEdit.Studio.Models;

/// <summary>A modpack of the build window put aside under a name (see <see cref="PortSession.SaveAs"/>). Its files stay where they are.</summary>
internal sealed class SavedPack
{
    /// <summary>The layout this version writes; a higher one is from a newer version and isn't opened.</summary>
    public const int CurrentFormat = 1;

    public int Format { get; set; } = CurrentFormat;
    public string Name { get; set; } = string.Empty;
    public DateTime Saved { get; set; }
    public int Items { get; set; }

    // An undo leaves these alone (see DraftStore.Snapshot), so they stand beside the draft.
    public string Version { get; set; } = string.Empty;
    public string Website { get; set; } = string.Empty;

    /// <summary>The draft, as <see cref="DraftStore.SnapshotForFile"/> gives it.</summary>
    public string Draft { get; set; } = string.Empty;
}

/// <summary>The saved modpacks: one file each in a folder of the plugin's configuration, named after the modpack.</summary>
internal sealed class SavedPacks(string folder)
{
    private const string Extension = ".json";

    /// <summary>Every saved modpack, the newest first; <paramref name="unreadable"/> counts the files left out.</summary>
    public List<SavedPack> List(out int unreadable)
    {
        unreadable = 0;
        var packs = new List<SavedPack>();
        if (!Directory.Exists(folder))
            return packs;
        foreach (var file in Directory.EnumerateFiles(folder, "*" + Extension))
        {
            try
            {
                if (JsonConvert.DeserializeObject<SavedPack>(File.ReadAllText(file)) is { Format: <= SavedPack.CurrentFormat, Name.Length: > 0, Draft.Length: > 0 } pack)
                    packs.Add(pack);
                else
                    unreadable++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                unreadable++;
            }
        }
        return packs.OrderByDescending(p => p.Saved).ToList();
    }

    /// <summary>Whether a modpack is saved under a name, or under one that makes the same file.</summary>
    public bool Has(string name) => File.Exists(FileOf(name));

    /// <summary>Saves a modpack, over the one of the same name.</summary>
    public void Save(SavedPack pack)
    {
        Directory.CreateDirectory(folder);
        var file = FileOf(pack.Name);
        var temporary = file + ".tmp";
        DurableFile.WriteAllText(temporary, JsonConvert.SerializeObject(pack, Formatting.Indented));
        File.Move(temporary, file, overwrite: true);
    }

    public void Delete(string name) => File.Delete(FileOf(name));

    private string FileOf(string name) => Path.Combine(folder, PathNormalizer.SafeSegment(name.Trim()) + Extension);
}
