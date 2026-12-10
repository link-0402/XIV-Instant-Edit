using System;
using System.Collections.Generic;
using System.Linq;

namespace InstantEdit.Studio.Models;

/// <summary>
/// The effect an item's set-up gives it: a game effect (<see cref="GamePath"/>) or a file on disk
/// (<see cref="File"/>: the user's, an effect library's, or the open mod's own), with the other files a
/// library effect needs.
/// </summary>
[Serializable]
public class ItemEffectSetup
{
    /// <summary>The game effect it is a copy of; empty for a file.</summary>
    public string GamePath { get; set; } = string.Empty;

    /// <summary>The effect file on disk; empty for a game effect.</summary>
    public string File { get; set; } = string.Empty;

    /// <summary>The files a library effect needs that the game lacks: game path to the file on disk.</summary>
    public Dictionary<string, string> Files { get; set; } = new();

    /// <summary>The name its node shows.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>The effect number the open mod's rows give it; 0 for one that gets its number when it is written.</summary>
    public byte Number { get; set; }

    /// <summary>The name to show: <see cref="Label"/>, else the file's.</summary>
    public string DisplayName
        => Label.Length > 0 ? Label : System.IO.Path.GetFileName(File.Length > 0 ? File : GamePath);

    public ItemEffectSetup Clone() => new()
    {
        GamePath = GamePath,
        File     = File,
        Files    = Files.ToDictionary(f => f.Key, f => f.Value),
        Label    = Label,
        Number   = Number,
    };
}
