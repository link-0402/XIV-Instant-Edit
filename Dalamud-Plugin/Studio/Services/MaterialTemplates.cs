using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services;

/// <summary>
/// Answers "which template will this material be built from, and what will building do?" the
/// same way the build does — its own .mtrl file, a bundled preset for the shader, else the item's vanilla material —
/// so the validator and inspector can say before a build which textures get added, which shader
/// keys change, and which textures cannot be wired in at all. Render thread only.
/// </summary>
internal sealed class MaterialTemplates
{
    private readonly GameDataService _gameData;
    private readonly string _pluginDirectory;
    private readonly Dictionary<string, MtrlInfo?> _presets = new();
    private readonly Dictionary<string, (DateTime Stamp, long Length, MtrlInfo? Info)> _files = new(StringComparer.OrdinalIgnoreCase);

    public MaterialTemplates(GameDataService gameData, string pluginDirectory)
    {
        _gameData        = gameData;
        _pluginDirectory = pluginDirectory;
    }

    public sealed record Resolved(MtrlInfo Template, string Source, bool IsPreset);

    /// <summary>The template <paramref name="mat"/> would be built from, or null when there is none.</summary>
    public Resolved? Resolve(PortItem item, MaterialSetup mat)
    {
        if (mat.SourcePath.Length > 0)
            return LoadFile(mat.SourcePath) is { } own ? new Resolved(own, $"from {Path.GetFileName(mat.SourcePath)}", false) : null;

        var presetPath = MaterialPresetLibrary.FindPresetPath(mat);
        if (presetPath != null)
        {
            var preset = LoadPreset(presetPath);
            return preset != null ? new Resolved(preset, $"bundled preset · {Path.GetFileNameWithoutExtension(presetPath)}", true) : null;
        }

        var race = item.Subject.MaterialRaces(item.Models).FirstOrDefault();
        var vanilla = _gameData.FindVanillaMaterial(item.Subject, mat.GameTemplate ?? mat.Name, race);
        return vanilla != null ? new Resolved(vanilla.Value.Material, $"cloned from {vanilla.Value.GamePath}", false) : null;
    }

    /// <summary>What building <paramref name="mat"/> would do, or null when it has no template.</summary>
    public MaterialPlan? Plan(PortItem item, MaterialSetup mat)
    {
        var resolved = Resolve(item, mat);
        return resolved == null ? null : Plan(resolved, mat, mat.Textures);
    }

    /// <summary>What building <paramref name="mat"/> from <paramref name="resolved"/> with <paramref name="slots"/> would do; a file's own textures change nothing.</summary>
    public static MaterialPlan Plan(Resolved resolved, MaterialSetup mat, IEnumerable<TextureSlot> slots)
    {
        bool isFile = mat.SourcePath.Length > 0;
        return MaterialPatcher.Plan(resolved.Template, (isFile ? slots.Except(MaterialFile.SlotsOf(mat, resolved.Template)) : slots).Select(t => t.Type), resolved.IsPreset, isFile);
    }

    /// <summary>The user's .mtrl, read again only when it changed: asked for on every frame it is shown.</summary>
    private MtrlInfo? LoadFile(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
            return null;
        if (!_files.TryGetValue(path, out var cached) || cached.Stamp != file.LastWriteTimeUtc || cached.Length != file.Length)
            _files[path] = cached = (file.LastWriteTimeUtc, file.Length, MaterialFile.Read(path, out _));
        return cached.Info;
    }

    private MtrlInfo? LoadPreset(string relativePath)
    {
        if (_presets.TryGetValue(relativePath, out var cached))
            return cached;

        MtrlInfo? info = null;
        try
        {
            var full = Path.Combine(_pluginDirectory, relativePath);
            if (File.Exists(full))
                info = MtrlReader.Read(File.ReadAllBytes(full));
        }
        catch (IOException ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Could not read bundled preset {0}", relativePath);
        }
        _presets[relativePath] = info;
        return info;
    }
}
