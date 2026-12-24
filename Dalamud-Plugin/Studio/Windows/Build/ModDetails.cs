using System.Collections.Generic;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Windows.Build;

internal enum ModDetail { Name, Description, Author, Version, Website }

/// <summary>
/// The mod's details as the Overview's inspector edits them: the modpack's, written into the mod a
/// build makes (<see cref="DraftDetails"/>), or an open mod's meta.json, written as they are typed
/// (<c>MetaDetails</c>).
/// </summary>
internal interface IModDetails
{
    string Get(ModDetail detail);
    void Set(ModDetail detail, string value);

    /// <summary>Penumbra's mod tags, or null where they cannot be set.</summary>
    IReadOnlyList<string>? Tags { get; }
    void SetTags(IReadOnlyList<string> tags);

    /// <summary>Shown in the name box while it is empty.</summary>
    string NameHint { get; }
    string NameHelp { get; }
    /// <summary>The help of the author, version and website boxes, or null.</summary>
    string? SharedHelp { get; }
    /// <summary>Where the details are saved.</summary>
    string SavedHint { get; }
}

/// <summary>The modpack's details: name and description in the session, the rest shared by every mod you build.</summary>
internal sealed class DraftDetails : IModDetails
{
    private readonly PortSession _session;
    private readonly StudioSettings _cfg;

    public DraftDetails(PortSession session, StudioSettings cfg)
    {
        _session = session;
        _cfg     = cfg;
    }

    public string Get(ModDetail detail) => detail switch
    {
        ModDetail.Name        => _session.ModName,
        ModDetail.Description => _session.ModDescription,
        ModDetail.Author      => _cfg.ModAuthor,
        ModDetail.Version     => _cfg.ModVersion,
        _                     => _cfg.ModWebsite,
    };

    public void Set(ModDetail detail, string value)
    {
        switch (detail)
        {
            case ModDetail.Name:        _session.ModName = value; break;
            case ModDetail.Description: _session.ModDescription = value; break;
            case ModDetail.Author:      _cfg.ModAuthor = value; break;
            case ModDetail.Version:     _cfg.ModVersion = value; break;
            case ModDetail.Website:     _cfg.ModWebsite = value; break;
        }
        _session.MarkDirty();   // saved with the next session flush
    }

    public IReadOnlyList<string>? Tags => _cfg.ModTags;

    public void SetTags(IReadOnlyList<string> tags)
    {
        _cfg.ModTags = new List<string>(tags);
        _session.MarkDirty();
    }

    public string NameHint => _session.DefaultModName();
    public string NameHelp => "Name of the mod folder created under Penumbra's mod directory.";
    public string? SharedHelp => "Shared by every mod you build.";
    public string SavedHint => "Saved in the built mod's meta.json.";
}

/// <summary>An open mod's details, written into its meta.json as they are typed. The only writer of its name and description.</summary>
internal sealed class MetaDetails : IModDetails
{
    private readonly ModSession _session;

    public MetaDetails(ModSession session) => _session = session;

    public string Get(ModDetail detail) => _session.Project?.Meta is not { } meta ? string.Empty : detail switch
    {
        ModDetail.Name        => meta.Name,
        ModDetail.Description => meta.Description,
        ModDetail.Author      => meta.Author,
        ModDetail.Version     => meta.Version,
        _                     => meta.Website,
    };

    public void Set(ModDetail detail, string value)
    {
        switch (detail)
        {
            case ModDetail.Name:        _session.EditMeta(m => m.Name = value, "Name"); break;
            case ModDetail.Description: _session.EditMeta(m => m.Description = value, "Description"); break;
            case ModDetail.Author:      _session.EditMeta(m => m.Author = value, "Author"); break;
            case ModDetail.Version:     _session.EditMeta(m => m.Version = value, "Version"); break;
            case ModDetail.Website:     _session.EditMeta(m => m.Website = value, "Website"); break;
        }
    }

    public IReadOnlyList<string>? Tags => _session.Project?.Meta.Tags;

    public void SetTags(IReadOnlyList<string> tags)
    {
        var kept = new List<string>(tags);
        _session.EditMeta(m => m.Tags = kept, "ModTags");
    }

    public string NameHint => _session.Project?.FolderName ?? string.Empty;
    public string NameHelp => "The mod's display name in Penumbra. Its folder name stays unchanged.";
    public string? SharedHelp => null;
    public string SavedHint => "Saved in the mod's meta.json.";
}