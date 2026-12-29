using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Studio.Models;

/// <summary>
/// A mod open in Edit mode, as the editor works on it: the mod's own files (its resource graph),
/// the files of the user's own replacing or adding some of them, and which node is selected.
/// Panels read and edit this directly and call <see cref="MarkDirty"/>; the session batches the
/// writes into the mod's sidecar (see <see cref="ModProject"/>), so typing into a field does not
/// rewrite a file on every keystroke, and <see cref="ModSync"/> writes the change into the mod
/// itself once edits settle.
///
/// Every file the mod has is just a file of the mod here, however it was made: Build mode's ports
/// leave nothing behind for this to read.
/// </summary>
internal sealed partial class ModSession : ISetUpSession, IItemShelf
{
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan StatusLifetime = TimeSpan.FromSeconds(10);

    private readonly StudioHost _host;
    private readonly ModEditor _editor;
    private readonly Stopwatch _sinceDirty = new();
    private readonly Stopwatch _sinceSetUpChange = Stopwatch.StartNew();
    private bool _dirty;

    public ModSession(ModEditor editor)
    {
        _host   = editor.Host;
        _editor = editor;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // The open mod
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>The mod being edited, or null while none is open.</summary>
    public ModProject? Project { get; private set; }

    /// <summary>Starts editing <paramref name="project"/>.</summary>
    public void Attach(ModProject project)
    {
        Project   = project;
        project.Backup = label => BeginBackup(project, label);
        Selection = null;
        _reveal   = null;
        _dirty    = false;
        AddInto   = OptionRef.Default;
        KeepReplacements();
        Revision++;
        SetUpRevision++;
    }

    /// <summary>
    /// Stops editing the open mod, writing what is pending first unless <paramref name="flush"/> is
    /// off (the folder is gone). Changes not yet in the mod are handed to the sync, which writes them
    /// into it after the mod is closed here.
    /// </summary>
    public void Detach(bool flush = true)
    {
        if (Project == null)
            return;
        if (flush)
        {
            try
            {
                Flush();
                _editor.Sync.Closing(Project);
            }
            catch (Exception ex)
            {
                StudioServices.Log.Warning(ex, "[Studio] Could not save {0} while closing it", Project.FolderPath);
            }
        }
        Project   = null;
        Selection = null;
        _reveal   = null;
        _dirty    = false;
        Revision++;
    }

    /// <summary>Edits top-level fields of the open mod's meta.json; written with the next flush.</summary>
    public void EditMeta(Action<PenumbraModMeta> edit, params string[] keys)
    {
        if (Project == null)
            return;
        int before = Project.Revision;
        Project.EditMeta(edit, keys);
        if (Project.Revision == before)
            return;
        Revision++;
        _sinceDirty.Restart();
    }

    /// <summary>Bumped on every edit; the validator re-runs when it changes.</summary>
    public int Revision { get; private set; }

    /// <summary>Bumped on every change of what goes into the mod (the replacements, not the mod's name or the view); the sync writes the mod when it changes.</summary>
    public int SetUpRevision { get; private set; }

    /// <summary>How long ago the replacements last changed, so a burst of edits is written once.</summary>
    public TimeSpan SinceSetUpChange => _sinceSetUpChange.Elapsed;

    /// <summary>Latest validation result, set by the main window's validation tick.</summary>
    public IReadOnlyList<PortIssue> Issues { get; set; } = Array.Empty<PortIssue>();

    // ─────────────────────────────────────────────────────────────────────────
    // View and focus
    // ─────────────────────────────────────────────────────────────────────────

    public StudioView ActiveView { get; private set; } = StudioView.Overview;

    /// <summary>The tree node the inspector shows.</summary>
    public Target? Selection { get; set; }

    private Target? _reveal;

    public StatusMessage? Status { get; private set; }

    public void GoToView(StudioView view) => ActiveView = view;

    /// <summary>Selects <paramref name="target"/>, opens its view, and asks the tree to open its parents and scroll to it.</summary>
    public void Focus(Target target)
    {
        target = Resolve(target);
        Selection = target;
        GoToView(target.View);
        _reveal = target;
        RevealRequest++;
    }

    /// <summary>
    /// A resource target that names a file but not the entry it is listed under (a row of an update's
    /// report, written before the tree knew it) gets its entry from the current graph.
    /// </summary>
    private Target Resolve(Target target)
    {
        if (target.Kind != TargetKind.Resource || string.IsNullOrEmpty(target.Path) || !string.IsNullOrEmpty(target.Root))
            return target;
        var option = OptionRef.Parse(target.Option);
        bool expected = FindReplacement(target.Path, option) != null || Project?.Meta.TryGetFile(option, target.Path, out _) == true;
        if (Graph.FindOrElsewhere(target.Path, option, expected) is { } node)
            return TargetFor(node);

        // On its way into the option (just added): its entry is shown until the graph lists the file there.
        return expected && ByOption
            ? Target.ForResource(ResourceGraph.OptionRootId(option), PathNormalizer.GamePath(target.Path), option.Serialize())
            : target;
    }

    /// <summary>Whether the contents pane lists the mod by option rather than by kind of file.</summary>
    public bool ByOption => _host.Configuration.ContentsByOption;

    /// <summary>
    /// Where a file is shown: in the entry of the option it belongs to while the pane lists the mod by
    /// option (when it is listed there), else in the entry of its kind.
    /// </summary>
    public Target TargetFor(ResourceNode node)
    {
        if (ByOption && Graph.OptionRoot(node.IsModContent ? node.Option : OptionFor(node)) is { } root && ResourceGraph.Reaches(root, node))
            return Target.ForResource(root.Id, node.GamePath, node.Option.Serialize());
        return node.Target;
    }

    /// <summary>
    /// Called once per frame: a file picked before the graph listed it (one just added) gets its entry
    /// once a graph that has it is in.
    /// </summary>
    public void SettleSelection()
    {
        if (Selection is not { Kind: TargetKind.Resource, Root.Length: 0, Path.Length: > 0 } pending)
            return;
        var resolved = Resolve(pending);
        if (string.IsNullOrEmpty(resolved.Root))
            return;
        Selection = resolved;
        if (_reveal == pending)
        {
            _reveal = resolved;
            RevealRequest++;
        }
    }

    /// <summary>The resource graph of the open mod, as last built (kept current every frame).</summary>
    public ResourceGraph Graph { get; set; } = ResourceGraph.Empty;

    /// <summary>The target a focus request asked to bring into view, until a view takes it.</summary>
    public Target? PendingReveal => _reveal;

    /// <summary>Goes up with every reveal asked for, so a list that scrolls to it without taking it scrolls once per request.</summary>
    public int RevealRequest { get; private set; }

    /// <summary>True once for the row that <see cref="Focus"/> asked to bring into view.</summary>
    public bool TakeScrollRequest(Target row)
    {
        if (_reveal != row) return false;
        _reveal = null;
        return true;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Status messages
    // ─────────────────────────────────────────────────────────────────────────

    public void Notify(string text, Severity severity) => Status = new StatusMessage(text, severity, DateTime.UtcNow);

    /// <summary>The current status message, or null once it has aged out.</summary>
    public StatusMessage? LiveStatus
        => Status != null && DateTime.UtcNow - Status.At < StatusLifetime ? Status : null;

    // ─────────────────────────────────────────────────────────────────────────
    // Replacing and adding the mod's own resources
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>The replacement pending for a game path in an option, if any.</summary>
    public ResourceReplacement? FindReplacement(string gamePath, OptionRef option)
    {
        if (Project == null)
            return null;
        var key = PathNormalizer.GamePath(gamePath);
        return Project.Sidecar.Replacements.FirstOrDefault(r => OptionRef.Parse(r.Option) == option && PathNormalizer.GamePath(r.GamePath) == key);
    }

    /// <summary>
    /// Puts <paramref name="sourcePath"/> at <paramref name="gamePath"/> in <paramref name="option"/>:
    /// replacing the file the option has there, or adding one. The sync copies it into the mod once;
    /// from then on the mod only has its copy (see <see cref="AdoptWritten"/>).
    /// </summary>
    public ResourceReplacement? SetReplacement(string gamePath, OptionRef option, string sourcePath, bool isNew)
    {
        if (Project == null)
            return null;

        var replacement = FindReplacement(gamePath, option);
        if (replacement == null)
        {
            replacement = new ResourceReplacement
            {
                GamePath    = PathNormalizer.GamePath(gamePath),
                Option      = option.Serialize(),
                Compression = TextureCompression.Auto,
                IsNew       = isNew,
            };
            Project.Sidecar.Replacements.Add(replacement);
        }
        replacement.SourcePath        = sourcePath;
        replacement.AddedAt           = DateTime.UtcNow;
        replacement.Authored          = null;   // a file of one's own, not a material made here
        replacement.CloneGameMaterial = false;
        Project.MarkSidecarDirty();
        MarkDirty();
        return replacement;
    }

    /// <summary>
    /// Makes a material here for <paramref name="gamePath"/>: from a bundled preset, or starting from
    /// the game's own material at that path when <paramref name="preset"/> is null — its shader,
    /// colour table and textures, each kept until an image of the user's own takes its place.
    /// </summary>
    public ResourceReplacement? AuthorMaterial(string gamePath, OptionRef option, MaterialPreset? preset, bool isNew)
    {
        if (Project == null)
            return null;

        if (preset != null)
        {
            var material = MaterialSetup.FromPreset(preset, Path.GetFileNameWithoutExtension(gamePath));
            ApplyTextureDefaults(material.Textures);
            PointMatcapAtLibrary(material);
            MaterialSetup.NewGearDefaults(material);
            var made = PutMaterial(gamePath, option, material, isNew, MaterialStart.Preset, string.Empty);
            Notify($"{Path.GetFileName(gamePath)} is ready to edit. Add your own images to its texture slots.", Severity.Info);
            return made;
        }

        var bytes = _host.GameData.GetVanillaFileBytes(PathNormalizer.GamePath(gamePath));
        if (bytes == null)
        {
            Notify("The game has no material at this path. Pick a preset instead.", Severity.Warning);
            return null;
        }
        return CloneMaterial(gamePath, option, bytes, isNew, MaterialStart.Game, string.Empty, "the game's material");
    }

    /// <summary>
    /// Edits a material of the mod here: it starts from the mod's own file (or the game's, for one the
    /// mod only references) with its shader, settings and every texture kept, and only what is changed
    /// here — a slot's image, a slot added or taken out, the shader — makes it differ.
    /// </summary>
    public ResourceReplacement? EditMaterial(ResourceNode node)
    {
        if (Project == null || node.Kind != ResourceKind.Material)
            return null;

        var option = OptionFor(node);
        var own = node.IsModContent ? ReadOwnFile(option, node.GamePath) : null;
        var bytes = own ?? _host.GameData.GetVanillaFileBytes(node.GamePath);
        if (bytes == null)
        {
            Notify("Neither the mod nor the game has this material. Make one from a preset instead.", Severity.Warning);
            return null;
        }
        return CloneMaterial(node.GamePath, option, bytes, isNew: !node.IsModContent || node.Replacement?.IsNew == true,
            own != null ? MaterialStart.Mod : MaterialStart.Game, string.Empty, own != null ? "the mod's material" : "the game's material");
    }

    /// <summary>
    /// A material of the mod's own that did not exist before, at <paramref name="gamePath"/>: from a
    /// bundled preset, or as a copy of another material (<paramref name="copyOf"/>, the mod's or the
    /// game's) that shares its textures until they are swapped here.
    /// </summary>
    public ResourceReplacement? NewMaterial(string gamePath, OptionRef option, MaterialPreset? preset, string? copyOf)
    {
        if (Project == null)
            return null;
        gamePath = PathNormalizer.GamePath(gamePath);

        if (copyOf == null)
        {
            var material = MaterialSetup.FromPreset(preset ?? MaterialPresets.All[0], Path.GetFileNameWithoutExtension(gamePath));
            ApplyTextureDefaults(material.Textures);
            PointMatcapAtLibrary(material);
            MaterialSetup.NewGearDefaults(material);
            return PutMaterial(gamePath, option, material, isNew: true, MaterialStart.Preset, string.Empty);
        }

        copyOf = PathNormalizer.GamePath(copyOf);
        var own = CurrentFile(option, copyOf);
        var bytes = own ?? _host.GameData.GetVanillaFileBytes(copyOf);
        if (bytes == null)
        {
            Notify($"Neither the mod nor the game has {Path.GetFileName(copyOf)} to copy.", Severity.Warning);
            return null;
        }
        return CloneMaterial(gamePath, option, bytes, isNew: true, own != null ? MaterialStart.Mod : MaterialStart.Game, copyOf,
            $"a copy of {Path.GetFileName(copyOf)}");
    }

    private enum MaterialStart { Preset, Game, Mod }

    /// <summary>A material made here from another one's bytes: its shader, and each of its textures kept as a slot.</summary>
    private ResourceReplacement? CloneMaterial(string gamePath, OptionRef option, byte[] bytes, bool isNew, MaterialStart start, string templatePath, string what)
    {
        MtrlInfo info;
        try
        {
            info = MtrlReader.Read(bytes);
        }
        catch (Exception ex)
        {
            Notify($"Could not read the material: {ex.Message}", Severity.Warning);
            return null;
        }

        var material = new MaterialSetup
        {
            Name       = Path.GetFileNameWithoutExtension(gamePath),
            ShaderType = ShaderInfo.FromShaderPack(info.ShaderPackageName) ?? ShaderType.Character,
        };
        for (int i = 0; i < info.TextureOffsets.Length; i++)
        {
            if (MaterialPatcher.TypeOf(info, i) is not { } type || material.Textures.Any(t => t.Type == type))
                continue;
            material.Textures.Add(new TextureSlot
            {
                Type           = type,
                Postfix        = MaterialNaming.DefaultPostfix(type),
                SharedGamePath = PathNormalizer.GamePath(info.TextureOffsets[i].Path),
            });
        }
        ApplyTextureDefaults(material.Textures);

        var made = PutMaterial(gamePath, option, material, isNew, start, templatePath);
        Notify($"{Path.GetFileName(gamePath)} is ready to edit, based on {what}. Swap its textures for your own images.", Severity.Info);
        return made;
    }

    private ResourceReplacement? PutMaterial(string gamePath, OptionRef option, MaterialSetup material, bool isNew, MaterialStart start, string templatePath)
    {
        if (Project == null)
            return null;

        var replacement = FindReplacement(gamePath, option);
        if (replacement == null)
        {
            replacement = new ResourceReplacement { GamePath = PathNormalizer.GamePath(gamePath), Option = option.Serialize() };
            Project.Sidecar.Replacements.Add(replacement);
        }
        replacement.SourcePath        = string.Empty;
        replacement.IsNew             = isNew;
        replacement.Authored          = material;
        replacement.CloneGameMaterial = start == MaterialStart.Game;
        replacement.CloneModMaterial  = start == MaterialStart.Mod;
        replacement.TemplatePath      = start == MaterialStart.Preset ? string.Empty : PathNormalizer.GamePath(templatePath);
        replacement.MaterialNames.Clear();
        replacement.AddedAt           = DateTime.UtcNow;
        Project.MarkSidecarDirty();
        MarkDirty();
        if (!option.IsDefault)
            Focus(Target.ForResource(string.Empty, replacement.GamePath, replacement.Option));
        return replacement;
    }

    /// <summary>
    /// A postfix for a texture slot of a material made here whose texture path nothing else uses — not
    /// the mod, not the game, not another slot — so swapping one texture of an edited material never
    /// changes it for whatever else uses the texture the material had.
    /// </summary>
    public string FreePostfix(string materialGamePath, TextureType type, MaterialSetup material, TextureSlot? self = null)
    {
        var first = MaterialNaming.DefaultPostfix(type);
        for (int n = 1; n < 100; n++)
        {
            var postfix = n == 1 ? first : $"{first}{n}";
            var path = ResourceNaming.AuthoredTexturePath(materialGamePath, postfix);
            bool taken = material.Textures.Any(t => t != self && PathNormalizer.SameGamePath(t.IsShared ? t.SharedGamePath : ResourceNaming.SlotTexturePath(materialGamePath, t), path))
                      || Graph.FindAll(path).Any(node => node.AuthoredSlot != self)
                      || _host.GameData.VanillaFiles.Exists(path);
            if (!taken)
                return postfix;
        }
        return $"{first}_ie";
    }

    /// <summary>A slot of a material made here that kept its texture takes an image of the user's own instead, at a texture path of its own.</summary>
    public void SwapKeptTexture(string materialGamePath, MaterialSetup material, TextureSlot slot, string image)
    {
        if (slot.IsShared)
        {
            slot.Postfix  = FreePostfix(materialGamePath, slot.Type, material, slot);
            slot.GamePath = string.Empty;
        }
        slot.SourcePath     = image;
        slot.SharedGamePath = string.Empty;
        slot.UseVariants    = slot.UseWhiteDummy = false;
        TouchReplacements();
    }

    /// <summary>Adds a texture slot of a role to a material made here, at a texture path of its own.</summary>
    public void AddTextureSlot(string materialGamePath, MaterialSetup material, TextureType type)
    {
        var slot = new TextureSlot { Type = type, Compression = TextureCompression.Auto };
        slot.Postfix = FreePostfix(materialGamePath, type, material, slot);
        material.Textures.Add(slot);
        TouchReplacements();
    }

    /// <summary>
    /// Switches a material made here to a bundled preset of another shader. Its slots stay (kept
    /// textures stay kept), but the colour table and settings of what it started from are not carried
    /// over — a preset has its own.
    /// </summary>
    public void ChangeShader(ResourceReplacement replacement, ShaderType shader)
    {
        if (replacement.Authored is not { } material || material.ShaderType == shader)
            return;
        material.ShaderType            = shader;
        material.Template              = string.Empty;
        replacement.CloneGameMaterial  = false;
        replacement.CloneModMaterial   = false;
        replacement.TemplatePath       = string.Empty;
        PointMatcapAtLibrary(material);
        TouchReplacements();
    }

    /// <summary>
    /// Loads a preset onto a material made here: its shader, plus a slot for each of its texture roles
    /// the material has none of yet. Slots it has already keep their textures and paths. Like another
    /// shader, the colour table and settings of what it started from are not carried over.
    /// </summary>
    public void LoadPreset(ResourceReplacement replacement, MaterialPreset preset)
    {
        if (replacement.Authored is not { } material)
            return;
        material.ShaderType           = preset.Shader;
        material.Template             = preset.Template;
        replacement.CloneGameMaterial = false;
        replacement.CloneModMaterial  = false;
        replacement.TemplatePath      = string.Empty;

        var added = new List<string>();
        foreach (var type in preset.Textures)
        {
            if (material.Textures.Any(t => t.Type == type))
                continue;
            if (type == TextureType.Reflection && preset.Shader == ShaderType.CharacterReflection)
                continue;   // PointMatcapAtLibrary adds it
            AddTextureSlot(replacement.GamePath, material, type);
            MaterialSetup.FillPlaceholder(material.Textures[^1], preset);
            added.Add(TextureTypeInfo.DisplayName(type));
        }
        if (PointMatcapAtLibrary(material))
            added.Add($"{TextureTypeInfo.DisplayName(TextureType.Reflection)} (MatCap Library)");

        var unusual = material.Textures.Select(t => t.Type).Distinct()
            .Where(t => !ShaderInfo.SupportedTextures(preset.Shader).Contains(t))
            .Select(TextureTypeInfo.DisplayName).ToList();
        var note = $"Applied the {preset.Name} preset to {Path.GetFileName(replacement.GamePath)}; existing textures were kept.";
        if (added.Count > 0)
            note += $" New slots: {string.Join(", ", added)}.";
        if (unusual.Count > 0)
            note += $" {ShaderInfo.DisplayName(preset.Shader)} doesn't normally use {string.Join(", ", unusual)}.";
        Notify(note, Severity.Info);
        TouchReplacements();
    }

    /// <summary>
    /// A matcap material (Character (Reflection)) reads the MatCap Library mod's shared texture until an
    /// image of the user's own replaces it: an empty matcap slot points at it, and one is added if it has
    /// none. True when a slot was added.
    /// </summary>
    private static bool PointMatcapAtLibrary(MaterialSetup material)
    {
        if (material.ShaderType != ShaderType.CharacterReflection)
            return false;
        var slots = material.Textures.Where(t => t.Type == TextureType.Reflection).ToList();
        foreach (var slot in slots)
            if (!slot.IsShared && !slot.UseWhiteDummy && !slot.UseVariants && string.IsNullOrWhiteSpace(slot.SourcePath))
                slot.SharedGamePath = MaterialPatcher.MatcapLibraryDefault;
        if (slots.Count > 0)
            return false;
        material.Textures.Add(new TextureSlot
        {
            Type           = TextureType.Reflection,
            Postfix        = MaterialNaming.DefaultPostfix(TextureType.Reflection),
            SharedGamePath = MaterialPatcher.MatcapLibraryDefault,
            Compression    = TextureCompression.Auto,
        });
        return true;
    }

    /// <summary>
    /// Points a texture slot of a material made here at another game path: a kept slot reads the
    /// texture there, a slot with an image of its own is written there. Empty gives an own slot its
    /// usual path back.
    /// </summary>
    public void SetTexturePath(string materialGamePath, TextureSlot slot, string path)
    {
        path = path.Trim();
        if (path.Length > 0)
        {
            path = PathNormalizer.GamePath(path);
            if (!path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
            {
                Notify("Texture paths must end in .tex.", Severity.Warning);
                return;
            }
        }
        if (slot.IsShared)
        {
            if (path.Length == 0)
                return;   // a kept slot always points somewhere
            slot.SharedGamePath = path;
        }
        else
        {
            // Two slots writing one file would leave only the last one's image there.
            if (path.Length > 0 && Graph.FindAll(path).Any(node => node.AuthoredSlot is { } other && other != slot))
            {
                Notify($"Another texture slot already writes to {Path.GetFileName(path)}. Pick a different path.", Severity.Warning);
                return;
            }
            slot.GamePath = PathNormalizer.SameGamePath(path, ResourceNaming.AuthoredTexturePath(materialGamePath, slot.Postfix)) ? string.Empty : path;
            if (path.Length > 0 && _host.GameData.VanillaFiles.Exists(path))
                Notify($"{Path.GetFileName(path)} is a game texture. Overwriting it affects everything that uses it.", Severity.Warning);
        }
        TouchReplacements();
    }

    /// <summary>
    /// Makes a texture slot of a material made here read the texture at <paramref name="path"/> (the
    /// mod's or the game's) instead of writing one: a kept slot pointing there, whatever it was before.
    /// Its image and settings stay with it. False for a path that is no texture's.
    /// </summary>
    public bool KeepTextureAt(TextureSlot slot, string path)
    {
        path = PathNormalizer.GamePath(path.Trim());
        if (!path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
        {
            Notify("Texture paths must end in .tex.", Severity.Warning);
            return false;
        }
        slot.SharedGamePath = path;
        slot.SharedFrom     = null;
        TouchReplacements();
        return true;
    }

    /// <summary>
    /// A wire dragged from a material's texture slot onto a texture: the slot of that role reads the file
    /// at <paramref name="path"/>. A material not edited here yet is edited first (<see cref="EditMaterial"/>),
    /// so "Revert to mod's material" takes the wire back. False when nothing was changed: a file of the
    /// user's own is waiting to take the material's place, or the material has no slot of that role.
    /// </summary>
    public bool WireTexture(ResourceNode material, TextureType type, string path)
    {
        if (Project == null || material.Kind != ResourceKind.Material)
            return false;
        var replacement = FindReplacement(material.GamePath, OptionFor(material));
        if (replacement is { Authored: null })
            return false;
        replacement ??= EditMaterial(material);
        return replacement?.Authored?.Textures.FirstOrDefault(t => t.Type == type) is { } slot && KeepTextureAt(slot, path);
    }

    /// <summary>
    /// A wire dragged from a model's material slot onto a material: each mesh that loaded the slot's
    /// material gets the name that loads the other one (<see cref="ReassignMaterial"/>, so "Reset mesh
    /// materials" takes the wire back).
    /// </summary>
    public void WireMaterial(ResourceNode model, IReadOnlyList<(int Mesh, string Reference)> meshes)
    {
        foreach (var (mesh, reference) in meshes)
            ReassignMaterial(model, mesh, reference);
    }

    /// <summary>
    /// Points mesh <paramref name="mesh"/> of a model at <paramref name="material"/> (named the way
    /// a model names one: "/mt_c0201e6114_top_a.mtrl"); an empty name gives the mesh back what its
    /// file has. The model is written into the mod with only those names changed — and a material
    /// slot split where meshes that share it now load different materials.
    /// </summary>
    public void ReassignMaterial(ResourceNode model, int mesh, string material)
    {
        if (Project == null || model.Kind != ResourceKind.Model || mesh < 0)
            return;

        var option = OptionFor(model);
        var name = MaterialReference(material);
        if (string.Equals(model.OwnMaterial(mesh), name, StringComparison.Ordinal))
            name = string.Empty;   // what the file has anyway

        var replacement = FindReplacement(model.GamePath, option);
        if (replacement == null)
        {
            if (name.Length == 0)
                return;
            replacement = new ResourceReplacement
            {
                GamePath    = PathNormalizer.GamePath(model.GamePath),
                Option      = option.Serialize(),
                Compression = TextureCompression.Auto,
                IsNew       = model.Origin is OriginKind.Vanilla or OriginKind.Missing or OriginKind.Shared,
                MaterialNamesPerMesh = true,
            };
            Project.Sidecar.Replacements.Add(replacement);
        }

        replacement.UseMeshMaterialNames(model.MeshSlots);
        var names = replacement.MaterialNames;
        while (names.Count <= mesh)
            names.Add(string.Empty);
        names[mesh] = name;
        while (names.Count > 0 && string.IsNullOrWhiteSpace(names[^1]))
            names.RemoveAt(names.Count - 1);

        if (replacement.Authored == null && string.IsNullOrWhiteSpace(replacement.SourcePath) && !replacement.ReassignsMaterials)
            Project.Sidecar.Replacements.Remove(replacement);
        Project.MarkSidecarDirty();
        MarkDirty();
        if (!option.IsDefault && Project.Sidecar.Replacements.Contains(replacement))
            Focus(Target.ForResource(string.Empty, replacement.GamePath, replacement.Option));
    }

    /// <summary>Gives every material slot of a model back what its file has.</summary>
    public void ResetMaterials(ResourceNode model)
    {
        if (Project == null || FindReplacement(model.GamePath, OptionFor(model)) is not { } replacement)
            return;
        replacement.MaterialNames.Clear();
        if (replacement.Authored == null && string.IsNullOrWhiteSpace(replacement.SourcePath))
            Project.Sidecar.Replacements.Remove(replacement);
        Project.MarkSidecarDirty();
        MarkDirty();
    }

    /// <summary>A material name the way a model names one: forward slashes, a leading slash when it is just a file name, ".mtrl" at the end.</summary>
    public static string MaterialReference(string name)
    {
        var text = name.Trim().Replace('\\', '/');
        if (text.Length == 0)
            return string.Empty;
        if (!text.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
            text += ".mtrl";
        return text.TrimStart('/').Contains('/') ? text : "/" + text.TrimStart('/');
    }

    /// <summary>
    /// The option a file goes into when it is put where the mod only references the game's file: the
    /// option of the item added from the game it belongs to, else the mod's default files.
    /// </summary>
    public OptionRef ProvideOption(string gamePath)
    {
        if (Project == null || ResourceNaming.SetKey(PathNormalizer.GamePath(gamePath)) is not { } set)
            return OptionRef.Default;
        foreach (var item in Project.Sidecar.AddedItems)
        {
            if (!item.Models.Any(m => ResourceNaming.SetKey(m) == set))
                continue;
            var option = OptionRef.Parse(item.Option);
            return Project.Meta.OptionExists(option) ? option : OptionRef.Default;
        }
        return OptionRef.Default;
    }

    /// <summary>
    /// The option a replacement of <paramref name="node"/> goes into: a file of the mod's own stays in
    /// its option; a game file goes into the option of the added item it is listed under (found up the
    /// tree), and into the default files when it is the mod's own files that use it.
    /// </summary>
    public OptionRef OptionFor(ResourceNode node)
    {
        if (node.IsModContent)
            return node.Option;

        var seen = new HashSet<ResourceNode>();
        var pending = new Stack<ResourceNode>();
        pending.Push(node);
        while (pending.Count > 0 && seen.Count < 256)
        {
            var current = pending.Pop();
            if (!seen.Add(current))
                continue;
            if (current.Pinned)
                return ProvideOption(current.GamePath);
            if (current.IsModContent)
            {
                // An added item's model once a file of the user's own took its place.
                if (!current.Option.IsDefault && ProvideOption(current.GamePath) == current.Option)
                    return current.Option;
                continue;
            }
            foreach (var parent in Graph.ParentsOf(current))
                pending.Push(parent);
        }
        return OptionRef.Default;
    }

    /// <summary>The bytes of the mod's own file at a game path — never what this plugin wrote over it.</summary>
    private byte[]? ReadOwnFile(OptionRef option, string gamePath)
    {
        if (Project is not { } project)
            return null;
        var key = WriteConflict.KeyFor(option, gamePath);
        var written = project.Sidecar.Ledger.Files.FirstOrDefault(f => WriteConflict.KeyFor(OptionRef.Parse(f.Option), f.GamePath) == key);
        string? rel = written != null ? written.OriginalRelPath : project.Meta.TryGetFile(option, gamePath, out var current) ? current : null;
        return ReadRel(rel);
    }

    /// <summary>The bytes of the file the mod serves at a game path now, in an option or else its default files.</summary>
    private byte[]? CurrentFile(OptionRef option, string gamePath)
    {
        if (Project is not { } project)
            return null;
        foreach (var where in option.IsDefault ? new[] { option } : new[] { option, OptionRef.Default })
            if (project.Meta.TryGetFile(where, gamePath, out var rel) && ReadRel(rel) is { } bytes)
                return bytes;
        return null;
    }

    private byte[]? ReadRel(string? rel)
    {
        if (Project is not { } project || string.IsNullOrEmpty(rel) || !PathNormalizer.IsSafeRel(rel))
            return null;
        try
        {
            var full = PathNormalizer.ToDiskPath(project.FolderPath, rel);
            return File.Exists(full) ? File.ReadAllBytes(full) : null;
        }
        catch (Exception ex)
        {
            StudioServices.Log.Debug(ex, "[Studio] Could not read {0}", rel);
            return null;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // The mod's groups and options
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Opens what an option (or the default files) carries.</summary>
    public void FocusOption(OptionRef option) => Focus(Target.ForRoot(ResourceGraph.OptionRootId(option)));

    /// <summary>
    /// Set when the last change of meta.json's structure could not be written (nothing changed then,
    /// and the user was told). Dialogs clear it before a change and stay open while it is set.
    /// </summary>
    public bool StructureFailed { get; set; }

    /// <summary>
    /// Runs a structural edit of meta.json (see <see cref="ModProject.EditStructure"/>). False when
    /// it could not be written, or the edit itself failed: the open mod is left as it was, the user
    /// is told, and nothing is thrown at the window drawing it.
    /// </summary>
    /// <param name="label">What the save history calls the change, so it can be undone; null when the caller keeps the backup.</param>
    /// <param name="moved">The options the edit gave another address (see <see cref="ModProject.EditStructure"/>).</param>
    private bool TryEditStructure(ModProject project, Action<PenumbraModMeta> edit, string? label = null,
        Func<IReadOnlyDictionary<OptionRef, OptionRef>>? moved = null)
    {
        if (RefusedWhileCopied())
            return false;
        try
        {
            project.EditStructure(edit, label, moved);
            return true;
        }
        catch (Exception ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Could not change meta.json of {0}", project.FolderPath);
            Notify(ex is IOException or UnauthorizedAccessException
                ? $"Could not write meta.json, so nothing changed: {ex.Message}"
                : $"Nothing changed: {ex.Message}", Severity.Error);
            StructureFailed = true;
            return false;
        }
    }

    /// <summary>
    /// Set while the items' own options and groups are saved: those edits wait for a copy or export on the page, and one saved all
    /// the same (its window closes) only names or adds options in meta.json, so it isn't refused and lost.
    /// </summary>
    public bool SavingItems { get; set; }

    /// <summary>Whether a change of the mod's structure is refused, as the mod is being copied or exported; the user is told then.</summary>
    private bool RefusedWhileCopied()
    {
        if (SavingItems || !_editor.IsCopied)
            return false;
        Notify(ModJobs.BusyReason, Severity.Warning);
        StructureFailed = true;
        return true;
    }

    /// <summary>Keeps meta.json in the mod's backups before a change; null, with the user told, when it can't be: the change then can't be undone.</summary>
    private Services.Backups.BackupOperation? BeginBackup(ModProject project, string label)
    {
        if (_host is null)
            return null;
        try
        {
            var cache = Services.Backups.BackupFolder.TryResolve(() => _host.CacheRoot, out var problem) ?? throw new IOException(problem);
            var backup = _host.Backups.Begin(project.FolderPath, project.Meta.Identifier ?? Guid.Empty, label, cache);
            return backup.OrEnd(() =>
            {
                backup.KeepMeta();
                return backup;
            });
        }
        catch (IOException ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Could not back up {0}", project.FolderPath);
            Notify($"This change can't be undone: {ex.Message}", Severity.Warning);
            return null;
        }
    }

    /// <summary>Runs one labelled edit of meta.json; false when nothing changed or it couldn't be written.</summary>
    private bool Edit(string label, Func<PenumbraModMeta, bool> edit)
    {
        bool done = false;
        if (Project is not { } project || !TryEditStructure(project, meta => done = edit(meta), label) || !done)
            return false;
        Revision++;
        return true;
    }

    private string GroupName(string groupId) => Project?.Meta.FindGroupView(groupId)?.Name ?? "group";

    /// <summary>Opens every option of a group, one after the other.</summary>
    public void FocusGroup(string groupId) => Focus(Target.ForRoot(ResourceGraph.GroupRootId(groupId)));

    /// <summary>
    /// Makes options in one write of meta.json: in the group <paramref name="groupId"/>, or in a new
    /// group (<paramref name="newGroup"/>) made first. Returns them in the order of
    /// <paramref name="names"/>, or null when the group cannot take them all (nothing is written then).
    /// </summary>
    public List<OptionRef>? MakeOptions(string? groupId, (string Name, ModGroupType Type)? newGroup, IReadOnlyList<string> names)
    {
        if (Project is not { } project)
            return null;

        List<OptionRef>? made = null;
        string? problem = null;
        bool written = TryEditStructure(project, meta =>
        {
            var into = groupId;
            if (newGroup is { } fresh)
            {
                if (fresh.Type == ModGroupType.Multi && names.Count > PenumbraModMeta.MaxOptions(ModGroupType.Multi))
                {
                    problem = $"A multi-select group can have at most {PenumbraModMeta.MaxOptions(ModGroupType.Multi)} options.";
                    return;
                }
                into = meta.AddGroup(fresh.Name, fresh.Type);
            }
            if (into == null || meta.FindGroupView(into) is not { } group)
            {
                problem = "That group is no longer in the mod.";
                return;
            }
            if (group.Options.Count + names.Count > PenumbraModMeta.MaxOptions(group.Type))
            {
                problem = PenumbraModMeta.WhyNoNewOption(group) ?? $"{group.Name} has no room for {names.Count} more options.";
                return;
            }

            var list = new List<OptionRef>();
            foreach (var name in names)
                if (meta.AddOption(into, name) is { } option)
                    list.Add(option);
            made = list;
        }, newGroup is { } added ? $"Added the group {added.Name}" : names.Count == 1 ? $"Added {names[0]}" : $"Added {names.Count} options");
        if (!written)
            return null;

        if (problem != null)
            Notify(problem, Severity.Warning);
        Revision++;
        return made;
    }

    /// <summary>
    /// Points <paramref name="option"/> at one of the mod's files for its game path (replacing what the
    /// option had there), or takes that entry out of the option again. The file stays in the mod folder.
    /// </summary>
    public void LinkFile(ResourceNode node, OptionRef option, bool link)
    {
        if (Project is not { } project || node.Origin != OriginKind.ModFile)
            return;
        if (!TryEditStructure(project, meta =>
            {
                if (link)
                    meta.SetFile(option, node.GamePath, node.RelPath);
                else if (meta.TryGetFile(option, node.GamePath, out var rel) && PathNormalizer.SameRel(rel, node.RelPath))
                    meta.RemoveFile(option, node.GamePath);
            }, $"{node.FileName} {(link ? "used in" : "taken out of")} {project.Meta.OptionName(option)}"))
            return;
        Revision++;

        var label = project.Meta.OptionLabel(option);
        Notify(link ? $"{node.FileName} is now also used in {label}." : $"{node.FileName} is no longer used in {label}.", Severity.Info);

        // Unlinked from the option it was picked in: show it where it still is.
        if (link || option != node.Option)
            return;
        foreach (var still in project.Meta.FileCarriers())
        {
            if (project.Meta.TryGetFile(still, node.GamePath, out var rel) && PathNormalizer.SameRel(rel, node.RelPath))
            {
                Focus(Target.ForResource(string.Empty, node.GamePath, still.Serialize()));
                break;
            }
        }
    }

    /// <summary>Makes an empty group of options; returns its id.</summary>
    public string? AddGroup(string name, ModGroupType type)
    {
        if (Project is not { } project)
            return null;
        string? id = null;
        if (!TryEditStructure(project, meta => id = meta.AddGroup(name, type), $"Added the group {name}"))
            return null;
        Revision++;
        return id;
    }

    public void RenameGroup(string groupId, string name)
    {
        if (name.Trim().Length > 0)
            Edit($"Renamed {GroupName(groupId)}", meta => meta.RenameGroup(groupId, name.Trim()));
    }

    public void SetGroupDescription(string groupId, string description)
        => Edit($"Description of {GroupName(groupId)}", meta => meta.SetGroupDescription(groupId, description));

    /// <summary>Sets a group's priority: of two groups that change one file, the higher wins.</summary>
    public void SetGroupPriority(string groupId, int priority)
        => Edit($"Priority of {GroupName(groupId)}", meta => meta.SetGroupPriority(groupId, priority));

    /// <summary>Sets the page (from 0) Penumbra lists a group on.</summary>
    public void SetGroupPage(string groupId, int page)
        => Edit($"Page of {GroupName(groupId)}", meta => meta.SetGroupPage(groupId, page));

    /// <summary>Sets an option's priority inside its Multi group: of two options that change one file, the higher wins.</summary>
    public void SetOptionPriority(OptionRef option, int priority)
        => Edit($"Priority of {Project?.Meta.OptionName(option)}", meta => meta.SetOptionPriority(option, priority));

    /// <summary>Makes a Single group Multi or the other way round (see <see cref="PenumbraModMeta.SetGroupType"/>); false when nothing changed.</summary>
    public bool SetGroupType(string groupId, ModGroupType type)
        => Edit($"Selection type of {GroupName(groupId)}", meta => meta.SetGroupType(groupId, type));

    /// <summary>
    /// Renames an option. Files written here for it before keep their folder in the mod (named after
    /// the option as it was); only what is written from now on goes under the new name.
    /// </summary>
    public void RenameOption(OptionRef option, string name)
    {
        if (name.Trim().Length > 0)
            Edit($"Renamed {Project?.Meta.OptionName(option)}", meta => meta.RenameOption(option, name.Trim()));
    }

    public void SetOptionDescription(OptionRef option, string description)
        => Edit($"Description of {Project?.Meta.OptionName(option)}", meta => meta.SetOptionDescription(option, description));

    /// <summary>
    /// Takes an option out of the mod, with the replacements and items set up for it here; with
    /// <paramref name="deleteFiles"/>, its files leave the mod folder too (those nothing else uses).
    /// Backed up first, as one operation (see <see cref="TryRemove"/>).
    /// </summary>
    public void RemoveOption(OptionRef option, bool deleteFiles) => RemoveOptions([option], deleteFiles);

    /// <summary><see cref="RemoveOption"/> for several options, as one operation.</summary>
    public void RemoveOptions(IReadOnlyList<OptionRef> options, bool deleteFiles)
    {
        if (Project is not { } project || options.Count == 0 || options.Any(o => o.IsDefault))
            return;
        var label = options.Count == 1 ? project.Meta.OptionLabel(options[0]) : $"{options.Count} options";
        var moved = new Dictionary<OptionRef, OptionRef>();
        var gone = new List<OptionRef>();
        if (TryRemove(project, label, meta =>
            {
                var files = new List<string>();
                IReadOnlyDictionary<OptionRef, OptionRef> all = moved;
                foreach (var option in options)
                {
                    var now = all.TryGetValue(option, out var address) ? address : option;
                    var own = deleteFiles ? meta.FilesOf(now).Select(f => f.RelPath).ToList() : [];
                    if (!meta.RemoveOption(now, out var step))
                        continue;
                    files.AddRange(own);
                    gone.Add(option);
                    all = OptionMove.Then(all, step);
                }
                moved = all.Where(m => !gone.Contains(m.Key)).ToDictionary(m => m.Key, m => m.Value);
                return gone.Count > 0 ? files : null;
            }) is not { } removal)
            return;
        Forget(project, gone, moved, removal, label);
    }

    /// <summary>Takes a whole group out of the mod; see <see cref="RemoveOption"/>.</summary>
    public void RemoveGroup(string groupId, bool deleteFiles)
    {
        if (Project is not { } project || project.Meta.FindGroupView(groupId) is not { } view)
            return;
        var moved = new Dictionary<OptionRef, OptionRef>();
        var gone = view.FileSets.Select(o => o.Ref).ToList();
        if (TryRemove(project, view.Name, meta =>
            {
                var files = deleteFiles ? gone.SelectMany(o => meta.FilesOf(o)).Select(f => f.RelPath).ToList() : [];
                return meta.RemoveGroup(groupId, out moved) ? files : null;
            }) is not { } removal)
            return;
        Forget(project, gone, moved, removal, view.Name);

        // A group made here (a Parts group) is no longer: otherwise the next update would write it back, or find it changed elsewhere.
        var sidecar = project.Sidecar;
        if (sidecar.OwnedGroups.RemoveAll(g => string.Equals(g.Id, view.Id, StringComparison.OrdinalIgnoreCase)) > 0)
            project.MarkSidecarDirty();
        if (sidecar.Ledger.Groups.RemoveAll(g => string.Equals(g.Id, view.Id, StringComparison.OrdinalIgnoreCase)) > 0)
            project.MarkLedgerDirty();
        GroupsRemoved?.Invoke([view.Id]);
    }

    /// <summary>A removal written into meta.json: its backup, not recorded yet, and the files kept in it that may go from the mod folder.</summary>
    private sealed record Removal(Services.Backups.BackupOperation Backup, IReadOnlyList<string> Files);

    /// <summary>
    /// Runs a removal in one write of meta.json, with meta.json and the files that go with it backed up first as
    /// "Remove {what}". <paramref name="remove"/> gives back those files, or null when there was nothing to remove; one
    /// another entry still uses is left out. Null, with nothing changed and the user told, when the backup can't be made
    /// or meta.json can't be written. <see cref="RecordRemoval"/> records it once its files are deleted.
    /// </summary>
    private Removal? TryRemove(ModProject project, string what, Func<PenumbraModMeta, IReadOnlyList<string>?> remove)
    {
        if (RefusedWhileCopied())
            return null;
        if (Services.Backups.BackupFolder.TryResolve(() => _host.CacheRoot, out var problem) is not { } cache)
        {
            Notify(problem, Severity.Error);
            return null;
        }

        Removal? removal = null;
        Services.Backups.BackupOperation? begun = null;
        try
        {
            static int Drawn(PenumbraModMeta meta) => meta.AllFiles().Count(f => ResourceKinds.NeedsRedraw(f.GamePath));
            bool redraw = false;
            project.EditStructure(meta =>
            {
                int drawn = Drawn(meta);
                // The file on disk is still as it was: only this copy of meta.json is edited until it is saved.
                if (remove(meta) is not { } files)
                    return;
                redraw = Drawn(meta) < drawn;
                var folder = project.FolderPath;
                var referenced = meta.ReferencedRelKeys();
                var kept = files.Where(rel => !PathNormalizer.IsAbsolute(rel) && PathNormalizer.IsSafeRel(rel) && !referenced.Contains(PathNormalizer.RelKey(rel))
                        && File.Exists(PathNormalizer.ToDiskPath(folder, rel)))
                    .DistinctBy(PathNormalizer.RelKey).ToList();
                var backup = begun = _host.Backups.Begin(folder, Services.Backups.ModBackupStore.IdOf(folder), $"Remove {what}", cache);
                backup.KeepMeta();
                foreach (var rel in kept)
                    backup.Keep(rel);
                removal = new Removal(backup, kept);
            });
            if (redraw)
                project.OweRedraw();
            return removal;
        }
        catch (Exception ex)
        {
            begun?.Dispose();
            StudioServices.Log.Warning(ex, "[Studio] Could not remove {0} from {1}", what, project.FolderPath);
            Notify($"Nothing was removed: {ex.Message}", Severity.Error);
            StructureFailed = true;
            return null;
        }
    }

    /// <summary>
    /// Records a removal's backup once its files were deleted: those still there leave it, but for one the next update
    /// deletes. When it can't be recorded, the deleted files are put back; returns why then, else null.
    /// </summary>
    private static string? RecordRemoval(ModProject project, Removal removal)
    {
        string Disk(string rel) => PathNormalizer.ToDiskPath(project.FolderPath, rel);

        var written = WrittenByUpdates(project);
        foreach (var rel in removal.Files.Where(rel => File.Exists(Disk(rel))))
        {
            if (written.Contains(PathNormalizer.RelKey(rel)))
                removal.Backup.Pending(rel);
            else
                removal.Backup.Forget(rel);
        }
        try
        {
            removal.Backup.Commit();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StudioServices.Log.Warning(ex, "[Studio] Could not record the backup of a removal from {0}", project.FolderPath);
            foreach (var rel in removal.Files.Where(rel => !File.Exists(Disk(rel))))
            {
                try
                {
                    File.Copy(removal.Backup.KeptPath(rel), Disk(rel));
                    removal.Backup.Forget(rel);
                }
                catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException)
                {
                    StudioServices.Log.Warning(copyError, "[Studio] Could not put {0} back", rel);
                }
            }
            removal.Backup.CommitDone();   // meta.json did change: this session can still undo that
            return ex.Message;
        }
    }

    /// <summary>The files an update wrote, as comparison keys: the next one deletes those no entry points at.</summary>
    private static HashSet<string> WrittenByUpdates(ModProject project)
        => project.Sidecar.Ledger.Files.Concat(StudioProjectStore.LoadLedger(project.FolderPath)?.Files ?? [])
            .Select(f => PathNormalizer.RelKey(f.RelPath)).ToHashSet(StringComparer.Ordinal);

    /// <summary>Raised once meta.json is written after groups were taken out of the mod here, with their ids.</summary>
    public event Action<IReadOnlyCollection<string>>? GroupsRemoved;

    /// <summary>
    /// Whether the option at <paramref name="index"/> of a group is picked by default (see
    /// <see cref="PenumbraModMeta.SetOptionDefault"/>); false when nothing changed.
    /// </summary>
    public bool SetOptionDefault(string groupId, int index, bool on)
        => Edit($"Default of {GroupName(groupId)}", meta => meta.SetOptionDefault(groupId, index, on));

    /// <summary>
    /// Moves an option <paramref name="delta"/> places down (up when negative) in its group, the order players see. On a mod whose
    /// options are addressed by position, what is set up here for those it passes follows them. False when
    /// nothing moved. Penumbra keeps picks by position: see <see cref="ModEditor.MoveOption"/>.
    /// </summary>
    public bool MoveOption(OptionRef option, int delta)
    {
        if (Project is not { } project || option.IsDefault)
            return false;
        IReadOnlyDictionary<OptionRef, OptionRef> moved = new Dictionary<OptionRef, OptionRef>();
        bool done = false;
        if (!TryEditStructure(project, meta => done = Shift(meta, option, delta, ref moved) != null,
                $"Reordered {project.Meta.OptionName(option)}", () => moved) || !done)
            return false;
        Readdress(project, moved, new Dictionary<string, string>());
        return true;
    }

    /// <summary>Moves a group <paramref name="delta"/> places down (up when negative) among the mod's groups; see <see cref="MoveOption"/>.</summary>
    public bool MoveGroup(string groupId, int delta)
    {
        if (Project is not { } project)
            return false;
        IReadOnlyDictionary<OptionRef, OptionRef> moved = new Dictionary<OptionRef, OptionRef>();
        var groups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool done = false;
        if (!TryEditStructure(project, meta => done = ShiftGroup(meta, groupId, delta, ref moved, groups) != null,
                $"Reordered {GroupName(groupId)}", () => moved) || !done)
            return false;
        Readdress(project, moved, groups);
        return true;
    }

    /// <summary>
    /// Puts options, one after the other, at place <paramref name="at"/> of a group (counted with those of them already in it still where
    /// they are). One of another group becomes an option of this one with everything in it; its files stay where they are. False when
    /// nothing moved.
    /// </summary>
    public bool PlaceOptions(IReadOnlyList<OptionRef> options, string groupId, int at)
    {
        if (Project is not { } project || options.Count == 0 || project.Meta.FindGroupView(groupId) is not { } target)
            return false;
        IReadOnlyDictionary<OptionRef, OptionRef> moved = new Dictionary<OptionRef, OptionRef>();
        OptionRef Now(OptionRef option) => moved.TryGetValue(option, out var now) ? now : option;
        bool done = false;
        int brought = options.Count(o => IndexOf(target, o) < 0);
        if (brought > 0 && target.Options.Count + brought > PenumbraModMeta.MaxOptions(target.Type))
        {
            Notify($"{target.Name} has no room for {brought} more options.", Severity.Warning);
            return false;
        }
        var name = options.Count == 1 ? project.Meta.OptionName(options[0]) : $"{options.Count} options";
        if (!TryEditStructure(project, meta =>
            {
                var before = meta.Revision;
                OptionRef? last = null;
                foreach (var option in options)
                {
                    if (meta.FindGroupView(groupId) is not { } into)
                        return;
                    int insert = last is { } l ? IndexOf(into, Now(l)) + 1 : at;
                    int own = IndexOf(into, Now(option));
                    if (own < 0)
                    {
                        own = into.Options.Count;
                        if (meta.MoveOptionInto(Now(option), groupId, out var step) == null)
                            continue;
                        moved = OptionMove.Then(moved, step);
                    }
                    Shift(meta, Now(option), DropPlaces.Delta(own, insert), ref moved);
                    last = option;
                }
                done = meta.Revision != before;
            }, brought > 0 ? $"Moved {name} into {target.Name}" : $"Reordered {name}", () => moved) || !done)
            return false;
        Readdress(project, moved, new Dictionary<string, string>());
        if (brought > 0)
        {
            Notify($"Moved {name} into {target.Name}.", Severity.Info);
            if (options.Count == 1)
                FocusOption(Now(options[0]));
        }
        return true;
    }

    /// <summary>Moves an option in a mod being edited, adding where that puts others to <paramref name="moved"/>. Where it is now, or null when nothing moved.</summary>
    private static OptionRef? Shift(PenumbraModMeta meta, OptionRef option, int delta, ref IReadOnlyDictionary<OptionRef, OptionRef> moved)
    {
        OptionRef? done = null;
        for (int i = 0; i < Math.Abs(delta) && meta.MoveOption(option, Math.Sign(delta), out var step); i++)
        {
            moved = OptionMove.Then(moved, step);
            option = step.TryGetValue(option, out var now) ? now : option;
            done = option;
        }
        return done;
    }

    /// <summary><see cref="Shift"/> for a group; <paramref name="groups"/> gets the groups addressed by position whose address changed.</summary>
    private static string? ShiftGroup(PenumbraModMeta meta, string groupId, int delta, ref IReadOnlyDictionary<OptionRef, OptionRef> moved, Dictionary<string, string> groups)
    {
        if (meta.FindGroupView(groupId) is not { } view)
            return null;
        var before = meta.Groups.ToDictionary(g => g.Index, g => g.Id);
        int from = view.Index, at = from, sign = Math.Sign(delta);
        string id = view.Id;
        for (int i = 0; i < Math.Abs(delta) && meta.MoveGroup(id, sign, out var step); i++)
        {
            moved = OptionMove.Then(moved, step);
            at += sign;
            id = meta.Groups.First(g => g.Index == at).Id;
        }
        if (at == from)
            return null;
        var after = meta.Groups.ToDictionary(g => g.Index, g => g.Id);
        foreach (var (index, was) in before)
        {
            int now = index == from ? at : from < at && index > from && index <= at ? index - 1 : from > at && index < from && index >= at ? index + 1 : index;
            if (now != index && after.TryGetValue(now, out var address))
                groups[was] = address;
        }
        return id;
    }

    /// <summary>
    /// Lets <paramref name="mine"/>'s files apply over <paramref name="over"/>'s, in Penumbra's order inside a mod: its group
    /// moves to just after that one's and takes that one's priority when it is higher; inside one Multi group its option moves
    /// to just before that one and takes that one's option priority when it is higher. The moves go one place at a time
    /// (see <see cref="MoveGroup"/>, <see cref="MoveOption"/>), so what is set up here follows them. False when nothing changed.
    /// </summary>
    public bool LetWin(OptionRef mine, OptionRef over)
    {
        if (Project is not { } project || mine.IsDefault || over.IsDefault || mine == over
            || project.Meta.FindGroupView(mine.Group) is not { } group || project.Meta.FindGroupView(over.Group) is not { } theirs)
            return false;
        using var one = project.OneChange($"Let {project.Meta.OptionName(mine)} win");
        bool changed = false;
        ModGroupView? GroupAt(int index) => project.Meta.Groups.FirstOrDefault(g => g.Index == index);
        if (group.Index == theirs.Index)
        {
            int at = IndexOf(group, mine), their = IndexOf(group, over);
            if (at < 0 || their < 0)
                return false;
            // Moved up, it sits just before theirs; already before it, theirs stays where it is.
            int winnerAt = at > their ? their + 1 : their;
            // Each step looks the option up again by its place: on a mod without ids its address moves with it.
            for (; at > their; at--)
            {
                if (GroupAt(group.Index) is not { } now || !MoveOption(now.Options[at].Ref, -1))
                    return Changed(changed);
                changed = true;
            }
            if (GroupAt(group.Index) is { } after && winnerAt < after.Options.Count)
            {
                var (option, winner) = (after.Options[at].Ref, after.Options[winnerAt].Ref);
                int priority = project.Meta.OptionPriority(winner);
                if (priority > project.Meta.OptionPriority(option))
                    changed |= TryEditStructure(project, meta => meta.SetOptionPriority(option, priority), "Priority");
            }
        }
        else
        {
            int at = group.Index, their = theirs.Index;
            // Moved down past theirs, it sits just after it, which went one place up; already after it, theirs stays.
            int winnerAt = at < their ? their - 1 : their;
            for (; at < their; at++)
            {
                if (GroupAt(at) is not { } now || !MoveGroup(now.Id, 1))
                    return Changed(changed);
                changed = true;
            }
            if (GroupAt(at) is { } mineNow && GroupAt(winnerAt) is { } winner)
            {
                int priority = project.Meta.GroupPriority(winner.Id);
                if (priority > project.Meta.GroupPriority(mineNow.Id))
                    changed |= TryEditStructure(project, meta => meta.SetGroupPriority(mineNow.Id, priority), "Priority");
            }
        }
        return Changed(changed);

        bool Changed(bool any)
        {
            if (any)
                Revision++;
            return any;
        }
    }

    private static int IndexOf(ModGroupView view, OptionRef option)
    {
        for (int i = 0; i < view.Options.Count; i++)
            if (view.Options[i].Ref == option)
                return i;
        return -1;
    }

    /// <summary>
    /// Raised once meta.json is written after options left the mod or changed address: the options that went
    /// (by their old addresses), those that moved (old address to new), and of those that went the ones whose entries
    /// joined another option (old address to that option's address now, see <see cref="OptionMove.Joined"/>). On a mod
    /// without ids a reorder, removal, move or merge moves others; a merge raises it once per step, in its order.
    /// </summary>
    public event Action<IReadOnlyCollection<OptionRef>, IReadOnlyDictionary<OptionRef, OptionRef>, IReadOnlyDictionary<OptionRef, OptionRef>>? Readdressed;

    private static readonly IReadOnlyDictionary<OptionRef, OptionRef> NoneJoined = new Dictionary<OptionRef, OptionRef>();

    /// <summary>
    /// After options (<paramref name="moved"/>) and groups (<paramref name="groups"/>) changed address without
    /// leaving the mod (meta.json is written by now): the set-ups here, what is open and the option the
    /// item browser adds into follow them. Returns why the set-ups couldn't be saved (written with the next flush then), or null.
    /// </summary>
    private string? Readdress(ModProject project, IReadOnlyDictionary<OptionRef, OptionRef> moved, IReadOnlyDictionary<string, string> groups)
    {
        using var noStep = NoStep();
        var error = project.ReaddressOptions(moved);
        if (error != null)
            Notify($"{StudioProject.FileName} could not be saved ({error}).", Severity.Warning);
        Readdressed?.Invoke(Array.Empty<OptionRef>(), moved, NoneJoined);

        if (Selection is { Kind: TargetKind.Resource } open)
        {
            var root = open.Root;
            if (ResourceGraph.OptionOf(root) is { } option)
                root = moved.TryGetValue(option, out var optionNow) ? ResourceGraph.OptionRootId(optionNow) : root;
            else if (ResourceGraph.GroupOf(root) is { } group && groups.TryGetValue(group, out var groupNow))
                root = ResourceGraph.GroupRootId(groupNow);
            var at = open.Option;
            if (!string.IsNullOrEmpty(at) && moved.TryGetValue(OptionRef.Parse(at), out var atNow))
                at = atNow.Serialize();
            if (root != open.Root || at != open.Option)
                Selection = open with { Root = root, Option = at };
        }
        if (moved.TryGetValue(AddInto, out var into))
            AddInto = into;
        Revision++;
        return error;
    }

    /// <summary>
    /// After a restore put meta.json back with options at the addresses they had before a removal (<paramref name="back"/>, address now to
    /// address restored): it is read again, and what is set up here follows them. Returns as <see cref="Readdress"/> does.
    /// </summary>
    public string? FollowRestore(IReadOnlyDictionary<OptionRef, OptionRef> back)
    {
        if (Project is not { } project)
            return null;
        project.RefreshFromDisk(force: true);
        var groups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (now, restored) in back)
            if (now.Group != restored.Group)
                groups[now.Group] = restored.Group;
        return Readdress(project, back, groups);
    }

    /// <summary>
    /// After options left the mod (meta.json is written by now): what was set up here for them goes
    /// too, and whatever was addressed by position follows the options that moved up (see
    /// <see cref="ModProject.ForgetOptions"/>). The files of <paramref name="removal"/> are deleted from
    /// the mod folder unless something still needs them, and its backup is recorded.
    /// </summary>
    private void Forget(ModProject project, IReadOnlyCollection<OptionRef> gone, Dictionary<OptionRef, OptionRef> moved, Removal removal, string label)
    {
        using var noStep = NoStep();
        var result = project.ForgetOptions(gone, moved, removal.Files,
            (rel, ex) => StudioServices.Log.Debug(ex, "[Studio] Could not delete {0}", rel));
        removal.Backup.OptionsMoved(moved);
        var backupError = RecordRemoval(project, removal);
        FollowRemoval(gone, moved);

        if (result.DroppedReplacements > 0)
            MarkDirty();
        else
            Revision++;

        if (result.SaveError is { } error)
            Notify($"Removed {label} from the mod. No files were deleted because {StudioProject.FileName} could not be saved ({error}).", Severity.Warning);
        else if (backupError != null)
            Notify($"Removed {label} from the mod. No files were deleted because the backup could not be saved ({backupError}).", Severity.Warning);
        else
            Notify($"Removed {label} from the mod.", Severity.Info);
    }

    /// <summary>After options left the mod: what this window kept by option, what is open and the option the item browser adds into follow.</summary>
    private void FollowRemoval(IReadOnlyCollection<OptionRef> gone, IReadOnlyDictionary<OptionRef, OptionRef> moved)
    {
        Readdressed?.Invoke(gone, moved, NoneJoined);

        // An option addressed by position now names the one that moved up into its place.
        bool Shifted(OptionRef option) => gone.Contains(option) || moved.ContainsKey(option);
        if (Selection is { Kind: TargetKind.Resource } selected
            && (ResourceGraph.OptionOf(selected.Root) is { } option && Shifted(option)
                || !string.IsNullOrEmpty(selected.Path) && Shifted(OptionRef.Parse(selected.Option))
                || ResourceGraph.GroupOf(selected.Root) is { } group && gone.Concat(moved.Keys).Any(o => o.Group == group)))
            Selection = new Target(TargetKind.Project);
        AddInto = AfterRemoval(AddInto, gone, moved);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Items added from the game
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>The item added from the game with this subject key, if any.</summary>
    public AddedItem? FindAddedItem(uint key) => Project?.Sidecar.AddedItems.FirstOrDefault(i => i.Key == key);

    /// <summary>The items added from the game whose files are listed under a contents entry.</summary>
    public List<AddedItem> AddedItemsIn(ResourceRoot root)
    {
        if (Project == null || !root.Id.StartsWith("set:", StringComparison.Ordinal))
            return new List<AddedItem>();
        var set = root.Id[4..];
        return Project.Sidecar.AddedItems.Where(i => i.Models.Any(m => ResourceNaming.SetKey(m) == set)).ToList();
    }

    /// <summary>
    /// Adds an item to the mod from the game: its models (one per race with its own) are listed in the
    /// tree with the game's materials and textures under them, ready to be replaced, edited or
    /// reassigned; an animation has none, only its set-up. What is put there goes into <paramref name="option"/>.
    /// </summary>
    public AddedItem? AddItem(PortSubject subject, OptionRef option)
    {
        if (Project == null)
            return null;
        if (FindAddedItem(subject.Key) is { } existing)
        {
            FocusItem(existing);
            return existing;
        }

        var models = AddedItemModels.Paths(subject, subject.MultiRace ? _host.GameData.GetNativeRaces(subject) : Array.Empty<RaceGender>());
        if (models.Count == 0 && subject is GearSubject)
            models = new[] { PlayerGender.Male, PlayerGender.Female }.Select(g => PathNormalizer.GamePath(subject.ModelGamePath(RaceInfo.BaseFor(g)))).ToList();
        if (models.Count == 0 && subject is not AnimationSubject && !subject.MaterialsOnly)
        {
            Notify($"The game has no model for {subject.DisplayName}.", Severity.Warning);
            return null;
        }

        var item = new AddedItem
        {
            Key    = subject.Key,
            Name   = subject.DisplayName,
            Option = (Project.Meta.OptionExists(option) ? option : OptionRef.Default).Serialize(),
            Models = models,
        };
        Project.Sidecar.AddedItems.Add(item);
        Project.MarkSidecarDirty();
        Revision++;
        if (subject is FeatureSubject { StartSkin: { } skin })
            StartSkins[subject.Key] = skin;
        Notify(subject is AnimationSubject
            ? $"Added {subject.DisplayName} to the mod. Add its animation files to its setup."
            : subject.MaterialsOnly
            ? $"Added {subject.DisplayName} to the mod. Drop your textures onto its material."
            : $"Added {subject.DisplayName} to the mod. Drop your files onto its models, materials and textures.", Severity.Info);
        FocusItem(item);
        return item;
    }

    /// <summary>
    /// Puts an item added from the game into <paramref name="option"/>: it is read back there, and what is
    /// put on it from now on goes there (the files it has are moved by the item's own save). False when
    /// it was not added from the game, the option is gone, or it is there already.
    /// </summary>
    public bool PlaceAddedItem(uint key, OptionRef option)
    {
        if (Project is not { } project || FindAddedItem(key) is not { } item || !project.Meta.OptionExists(option)
            || OptionRef.Parse(item.Option) == option)
            return false;
        item.Option = option.Serialize();
        project.MarkSidecarDirty();
        Revision++;
        return true;
    }

    /// <summary>
    /// The skin material each face or body just added starts with, by item: the window puts it on the item once the
    /// item is read from the mod.
    /// </summary>
    public Dictionary<uint, SkinKind> StartSkins { get; } = new();

    /// <summary>The option the item browser adds items into.</summary>
    public OptionRef AddInto { get; set; }

    /// <summary>
    /// Where <paramref name="into"/> points after options left the mod: the default files when it went with them, the
    /// option's new address when it moved up (<see cref="PenumbraModMeta.RemoveGroup"/>), else unchanged.
    /// </summary>
    internal static OptionRef AfterRemoval(OptionRef into, IReadOnlyCollection<OptionRef> gone, IReadOnlyDictionary<OptionRef, OptionRef> moved) =>
        gone.Contains(into) ? OptionRef.Default : moved.TryGetValue(into, out var now) ? now : into;

    // The game's item browser adds to the open mod.
    string IItemShelf.ShelfName      => "mod";
    int    IItemShelf.ShelfCount     => Project?.Sidecar.AddedItems.Count ?? 0;
    uint   IItemShelf.ShelfSelection => 0;
    bool   IItemShelf.OnShelf(uint key) => FindAddedItem(key) != null;
    bool   IItemShelf.HasWork(uint key) => FindAddedItem(key) != null;
    void   IItemShelf.AddToShelf(PortSubject subject) => AddItem(subject, AddInto);

    /// <summary>Opens the entry an added item's files are listed under.</summary>
    public void FocusItem(AddedItem item)
    {
        if (item.Models.Count > 0 && ResourceNaming.SetKey(item.Models[0]) is { } set)
            Focus(Target.ForRoot($"set:{set}"));
    }

    /// <summary>
    /// The files put into the mod for an added item: what was added (not replaced) in its option, in its
    /// model set — counted only while no other added item shares that set and option.
    /// </summary>
    public List<ResourceReplacement> FilesAddedFor(AddedItem item)
    {
        if (Project == null || item.Models.Count == 0 || ResourceNaming.SetKey(item.Models[0]) is not { } set)
            return new List<ResourceReplacement>();
        var option = OptionRef.Parse(item.Option);
        bool shared = Project.Sidecar.AddedItems.Any(i => i != item && OptionRef.Parse(i.Option) == option
                                                         && i.Models.Any(m => ResourceNaming.SetKey(m) == set));
        if (shared)
            return new List<ResourceReplacement>();
        return Project.Sidecar.Replacements
            .Where(r => r.IsNew && OptionRef.Parse(r.Option) == option && ResourceNaming.SetKey(PathNormalizer.GamePath(r.GamePath)) == set)
            .ToList();
    }

    /// <summary>Takes an added item back out of the tree, and with <paramref name="withFiles"/> what was added for it (see <see cref="FilesAddedFor"/>).</summary>
    public void RemoveAddedItem(AddedItem item, bool withFiles)
    {
        if (Project == null)
            return;
        using var noStep = NoStep();   // the item isn't put back with its files
        var files = withFiles ? FilesAddedFor(item) : new List<ResourceReplacement>();
        Project.Sidecar.AddedItems.Remove(item);
        foreach (var replacement in files)
            Project.Sidecar.Replacements.Remove(replacement);
        Project.MarkSidecarDirty();
        if (files.Count > 0)
            MarkDirty();
        else
            Revision++;
        Notify(files.Count > 0 ? $"Removed {item.Name} and its {files.Count} added file(s)." : $"Removed {item.Name} from the list.", Severity.Info);
    }

    /// <summary>
    /// Takes a builder item out of the mod (see <see cref="Services.Live.ItemRemoval"/>): its entries,
    /// metadata entries and part toggle group, in one write of meta.json backed up as "Remove {item}".
    /// False, with the user told, when nothing could be changed.
    /// </summary>
    public bool RemoveItemFiles(string itemName, IReadOnlyList<(OptionRef Option, string GamePath)> files,
        IReadOnlyList<(OptionRef Option, string Identity)> manipulations, IReadOnlyList<string> groupIds, IReadOnlyCollection<AddedItem>? added)
    {
        if (Project is not { } project || RefusedWhileCopied())
            return false;
        using var noStep = NoStep();
        if (Services.Backups.BackupFolder.TryResolve(() => _host.CacheRoot, out var problem) is not { } cache)
        {
            Notify($"Nothing was removed: could not create a backup ({problem}).", Severity.Error);
            return false;
        }

        Services.Live.ItemRemovalResult result;
        try
        {
            result = Services.Live.ItemRemoval.Apply(project, _host.Backups, cache, itemName, files, manipulations, groupIds, added);
        }
        catch (Exception ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Could not remove {0} from {1}", itemName, project.FolderPath);
            Notify($"Nothing was removed: {ex.Message}", Severity.Error);
            StructureFailed = true;
            return false;
        }

        FollowRemoval(result.Gone, result.Moved);
        if (result.Groups > 0)
            GroupsRemoved?.Invoke(groupIds);
        MarkDirty();
        NotifyDone(project, result.Unrecorded, $"Removed {itemName} from the mod.", Severity.Info);
        return true;
    }

    /// <summary>New slots start on Auto: compressed unless the check finds it would change how the texture looks.</summary>
    private static void ApplyTextureDefaults(IEnumerable<TextureSlot> slots)
    {
        foreach (var slot in slots)
            slot.Compression = TextureCompression.Auto;
    }

    /// <summary>Records that a replacement's settings were edited in place (its compression), so the sidecar is written.</summary>
    public void TouchReplacements()
    {
        Project?.MarkSidecarDirty();
        MarkDirty();
    }

    /// <summary>
    /// Drops a replacement or addition; the mod gets back what it had there. A model that also has
    /// its materials reassigned only loses the file of the user's own, and keeps the reassignment.
    /// </summary>
    public bool ClearReplacement(string gamePath, OptionRef option)
    {
        if (Project == null)
            return false;
        var replacement = FindReplacement(gamePath, option);
        if (replacement == null)
            return false;
        if (replacement.Authored == null && replacement.ReassignsMaterials && !string.IsNullOrWhiteSpace(replacement.SourcePath))
        {
            replacement.SourcePath = string.Empty;
            Project.MarkSidecarDirty();
            MarkDirty();
            return true;
        }
        Project.Sidecar.Replacements.Remove(replacement);
        Project.MarkSidecarDirty();
        MarkDirty();
        return true;
    }

    /// <summary>
    /// Puts one save of a builder item into the replacements, as one edit: what it sets replaces any
    /// replacement at the same option and path, what it clears goes. A recipe already there as it is
    /// stays untouched. Returns whether anything changed.
    /// </summary>
    public bool ApplyLive(Services.Live.LivePlan plan)
    {
        if (Project is not { } project)
            return false;
        using var noStep = NoStep();   // the items' save makes its own (see ModStore.Save)
        var replacements = project.Sidecar.Replacements;
        bool changed = false;

        foreach (var (option, gamePath) in plan.Clear)
        {
            var path = PathNormalizer.GamePath(gamePath);
            changed |= replacements.RemoveAll(r => OptionRef.Parse(r.Option) == option && PathNormalizer.GamePath(r.GamePath) == path) > 0;
        }

        foreach (var recipe in plan.Set)
        {
            var option = OptionRef.Parse(recipe.Option);
            var existing = FindReplacement(recipe.GamePath, option);
            if (existing != null && Services.Live.LiveReconciler.Same(existing, recipe))
                continue;
            var copy = recipe.Clone();
            copy.GamePath = PathNormalizer.GamePath(recipe.GamePath);
            copy.Option   = option.Serialize();
            copy.AddedAt  = DateTime.UtcNow;
            copy.IsNew    = existing?.IsNew ?? !project.Meta.TryGetFile(option, copy.GamePath, out _);
            if (existing != null)
                replacements[replacements.IndexOf(existing)] = copy;
            else
                replacements.Add(copy);
            changed = true;
        }

        var edits = project.Sidecar.Manipulations;
        int EditAt(OptionRef option, string identity)
            => edits.FindIndex(e => OptionRef.Parse(e.Option) == option && e.Identity == identity);
        foreach (var (option, identity) in plan.Unwrite)
        {
            if (EditAt(option, identity) is >= 0 and var at)
            {
                edits.RemoveAt(at);
                changed = true;
            }
        }
        foreach (var manipulation in plan.Write)
        {
            var edit = new ManipulationEdit
            {
                Option   = manipulation.Option.Serialize(),
                Identity = manipulation.Identity,
                Json     = manipulation.Removes ? string.Empty : manipulation.Json.ToString(Newtonsoft.Json.Formatting.None),
                Removes  = manipulation.Removes,
                Label    = manipulation.Label,
            };
            var at = EditAt(manipulation.Option, manipulation.Identity);
            if (at >= 0 && edits[at] is var existing && existing.Json == edit.Json && existing.Removes == edit.Removes && existing.Label == edit.Label)
                continue;
            if (at >= 0)
                edits[at] = edit;
            else
                edits.Add(edit);
            changed = true;
        }

        var groups = project.Sidecar.OwnedGroups;
        changed |= groups.RemoveAll(g => plan.ClearGroups.Contains(g.Id, StringComparer.OrdinalIgnoreCase)) > 0;
        foreach (var group in plan.SetGroups)
        {
            var at = groups.FindIndex(g => string.Equals(g.Id, group.Id, StringComparison.OrdinalIgnoreCase));
            if (at >= 0 && groups[at].Json == group.Json && groups[at].Label == group.Label)
                continue;
            if (at >= 0)
                groups[at] = group.Clone();
            else
                groups.Add(group.Clone());
            changed = true;
        }

        if (!changed)
            return false;
        project.MarkSidecarDirty();
        MarkDirty();
        return true;
    }

    /// <summary>
    /// Takes a file out of an option of the mod right away: see the other overload.
    /// </summary>
    public bool RemoveModFile(string gamePath, OptionRef option, bool deleteFile, string expectedRel)
        => RemoveModFile(gamePath, [option], deleteFile, expectedRel).Count > 0;

    /// <summary>
    /// Takes a file out of options of the mod right away, in one write (their meta.json entries; the file itself
    /// stays in the folder unless <paramref name="deleteFile"/> and nothing else uses it), backed up first as one
    /// operation (see <see cref="TryRemove"/>). Penumbra reads the mod again afterwards. <paramref name="expectedRel"/>
    /// is the file the user was asked about: meta.json is read again first, and an entry that points somewhere else by
    /// then (an option moved up in Penumbra, say) stays. Returns the options it went from.
    /// </summary>
    public IReadOnlyList<OptionRef> RemoveModFile(string gamePath, IReadOnlyList<OptionRef> options, bool deleteFile, string expectedRel)
    {
        if (Project is not { } project)
            return [];

        using var noStep = NoStep();   // the removal has its row in the save history
        var fileName = Path.GetFileName(gamePath);
        var done = new List<OptionRef>();
        bool anyChanged = false;
        var removal = TryRemove(project, fileName, meta =>
        {
            string? removedRel = null;
            foreach (var option in options)
            {
                if (RemoveFileIfStill(meta, option, gamePath, expectedRel, out var changed) is { } rel)
                {
                    removedRel = rel;
                    done.Add(option);
                }
                anyChanged |= changed;
            }
            if (removedRel == null)
                return null;
            // The next update deletes one an update wrote, whether that was asked for or not.
            return deleteFile || WrittenByUpdates(project).Contains(PathNormalizer.RelKey(removedRel)) ? [removedRel] : [];
        });
        if (removal == null)
        {
            if (anyChanged && done.Count == 0)
                Notify($"{fileName} changed in the mod, so nothing was removed. Check it and try again.", Severity.Warning);
            return [];
        }

        Notify($"Removed {fileName} from {string.Join(", ", done.Select(project.Meta.OptionLabel))}.", Severity.Info);
        foreach (var option in done)
            ClearReplacement(gamePath, option);
        // Kept while anything else needs it — another entry, or an entry repointed here that goes back to it.
        if (deleteFile)
            project.DeleteUnused(removal.Files,
                (_, ex) => Notify($"The entry was removed, but the file could not be deleted: {ex.Message}", Severity.Warning));
        if (RecordRemoval(project, removal) is { } backupError)
            Notify($"Removed {fileName}. No files were deleted because the backup could not be saved ({backupError}).", Severity.Warning);
        Revision++;
        return done;
    }

    /// <summary>
    /// Points the file an option has at <paramref name="from"/> at <paramref name="to"/> instead, in one write of meta.json;
    /// the file itself stays where it is. Refused, with a message, while a file of the user's own still waits to be written
    /// there, when the option already has a file at <paramref name="to"/>, or when the entry no longer points at
    /// <paramref name="expectedRel"/>.
    /// </summary>
    public bool ChangeGamePath(OptionRef option, string from, string to, string expectedRel)
        => ChangeGamePath([option], from, to, expectedRel);

    /// <summary>
    /// The same in each of <paramref name="options"/>, which have the same file at <paramref name="from"/>: one change of
    /// the save history, made in all of them or, when one of them can't take it, in none.
    /// </summary>
    public bool ChangeGamePath(IReadOnlyList<OptionRef> options, string from, string to, string expectedRel)
    {
        if (Project is not { } project || options.Count == 0)
            return false;
        to = PathNormalizer.GamePath(to);
        if (PathNormalizer.SameGamePath(from, to))
            return false;
        if (options.Any(option => FindReplacement(from, option) != null || FindReplacement(to, option) != null))
        {
            Notify("A file of yours is still being written there. Try again once it is saved.", Severity.Warning);
            return false;
        }

        string? problem = null;
        if (!TryEditStructure(project, meta =>
            {
                problem = options.Select(option => MoveBlock(meta, option, from, to, expectedRel)).FirstOrDefault(why => why != null);
                if (problem != null)
                    return;
                foreach (var option in options)
                    MoveFileEntry(meta, option, from, to, expectedRel);
            }, $"Game path of {Path.GetFileName(from)}"))
            return false;
        if (problem != null)
        {
            Notify(problem, Severity.Warning);
            return false;
        }

        // The next file put at the new path writes over the copy there, as it would have at the old one.
        foreach (var copy in project.Sidecar.AdoptedCopies.Where(c => options.Contains(OptionRef.Parse(c.Option)) && PathNormalizer.SameGamePath(c.GamePath, from)))
        {
            copy.GamePath = to;
            project.MarkLedgerDirty();
        }
        Revision++;
        return true;
    }

    /// <summary>
    /// Moves an option's entry from one game path to another, keeping its file; null when it moved, else why not. Nothing
    /// changes when the entry points elsewhere than <paramref name="expectedRel"/> by now or the option has a file at <paramref name="to"/>.
    /// </summary>
    internal static string? MoveFileEntry(PenumbraModMeta meta, OptionRef option, string from, string to, string expectedRel)
    {
        if (MoveBlock(meta, option, from, to, expectedRel) is { } why)
            return why;
        meta.TryGetFile(option, from, out var rel);
        meta.RemoveFile(option, from);
        meta.SetFile(option, to, rel);
        return null;
    }

    /// <summary>Why <see cref="MoveFileEntry"/> would leave an option's entry where it is, or null.</summary>
    private static string? MoveBlock(PenumbraModMeta meta, OptionRef option, string from, string to, string expectedRel)
        => !meta.TryGetFile(option, from, out var rel) || !PathNormalizer.SameRel(rel, expectedRel)
            ? $"{Path.GetFileName(from)} changed in the mod, so its path stayed. Check it and try again."
         : meta.TryGetFile(option, to, out _) ? $"{meta.OptionLabel(option)} already has a file at that path."
         : null;

    /// <summary>
    /// Puts a copy of files into <paramref name="option"/> as new files of the mod, with the option's
    /// game paths pointed at them in one write of meta.json; the files it used before stay. How the
    /// Material window saves a copy of a material into an option. Null, with <paramref name="error"/>
    /// saying why, when it could not be written: no file is left behind then.
    /// </summary>
    public IReadOnlyList<ModHandoffCopiedFile>? AddFileCopies(OptionRef option, IReadOnlyList<(string GamePath, byte[] Bytes)> files, out string error)
    {
        error = string.Empty;
        if (Project is not { } project)
        {
            error = "The mod is closed.";
            return null;
        }

        IReadOnlyList<ModHandoffCopiedFile> written = [];
        if (!TryEditStructure(project, meta => written = ModHandoffCopies.Write(project.FolderPath, meta, option, files, project.RelKeysInUse(readDisk: true)),
                $"Saved a copy of {Path.GetFileName(files[0].GamePath)}"))
        {
            ModHandoffCopies.Delete(written);
            error = Status?.Text ?? "Could not write the copy.";
            return null;
        }
        Revision++;
        Notify($"Saved a copy of {Path.GetFileName(files[0].GamePath)} into {ModHandoffCopies.Label(project.Meta, option)}.", Severity.Info);
        return written;
    }

    /// <summary>
    /// Puts an item effect change into <paramref name="option"/> in one write of meta.json: its files as new files of the mod and its
    /// IMC edits over the option's of the same rows (see <see cref="global::InstantEdit.Services.ItemEffects.ItemEffectModWrite.Apply"/>).
    /// <paramref name="backup"/> keeps meta.json as it is right before the write and is recorded once the write went through. Null, with
    /// <paramref name="error"/> saying why, when nothing was written.
    /// </summary>
    public IReadOnlyList<ModHandoffCopiedFile>? AddItemEffect(OptionRef option, global::InstantEdit.Services.ItemEffects.ItemEffectSave save,
        Services.Backups.BackupOperation? backup, out string error)
    {
        error = string.Empty;
        if (Project is not { } project)
        {
            error = "The mod is closed.";
            return null;
        }
        if (global::InstantEdit.Services.ItemEffects.ItemEffectModWrite.Problem(project.Meta, option, save.Rows.Target) is { } problem)
        {
            error = problem;
            return null;
        }

        IReadOnlyList<ModHandoffCopiedFile> written = [];
        if (!TryEditStructure(project, meta =>
            {
                backup?.KeepMeta();
                written = global::InstantEdit.Services.ItemEffects.ItemEffectModWrite.Apply(project.FolderPath, meta, option, save,
                    project.RelKeysInUse(readDisk: true));
            }))
        {
            ModHandoffCopies.Delete(written);
            error = Status?.Text ?? "Could not save the effect.";
            return null;
        }
        Revision++;
        var unrecorded = backup?.CommitDone();
        NotifyDone(project, unrecorded, $"Saved the item effect into {ModHandoffCopies.Label(project.Meta, option)}.", Severity.Info);
        return written;
    }

    /// <summary>
    /// Tells the user of a change that is in the mod. With <paramref name="unrecorded"/>, why its backup couldn't be saved in the list, that
    /// is said too, as a warning.
    /// </summary>
    private void NotifyDone(ModProject project, Exception? unrecorded, string text, Severity severity)
    {
        if (unrecorded != null)
        {
            StudioServices.Log.Warning(unrecorded, "[Studio] Could not record the backup of a change to {0}", project.FolderPath);
            text = $"{text.TrimEnd('.')}. {Services.Backups.ModBackupStore.NotSaved}";
            severity = Severity.Warning;
        }
        Notify(text, severity);
    }

    /// <summary>
    /// Saves files as a new variant of the first one, in its variant group (made when the mod has
    /// none), in one write of meta.json. How the Material window saves a material as a variant. Null,
    /// with <paramref name="error"/> saying why, when it could not be written: no file is left behind then.
    /// </summary>
    public global::InstantEdit.Services.Materials.MaterialVariants.Written? AddVariant(string name, IReadOnlyList<(string GamePath, byte[] Bytes)> files,
        out string error)
    {
        error = string.Empty;
        if (Project is not { } project)
        {
            error = "The mod is closed.";
            return null;
        }

        global::InstantEdit.Services.Materials.MaterialVariants.Written? written = null;
        if (!TryEditStructure(project, meta => written = global::InstantEdit.Services.Materials.MaterialVariants.Write(project.FolderPath, meta, name, files,
                project.RelKeysInUse(readDisk: true)), $"Added the variant {name}"))
        {
            if (written != null)
                ModHandoffCopies.Delete(written.Files);
            error = Status?.Text ?? "Could not write the variant.";
            return null;
        }
        Revision++;
        Notify($"Saved {Path.GetFileName(files[0].GamePath)} as the variant {written!.OptionName} in {written.GroupName}.", Severity.Info);
        return written;
    }

    /// <summary>
    /// Points the mod at what a paste copied into its folder (<paramref name="written"/>, see
    /// <see cref="ModPaste"/>) in one write of meta.json, and opens what it made. False when the mod
    /// is closed or meta.json can't take it: the copied files are deleted again then. <paramref name="backup"/>
    /// (begun when the paste replaces something) keeps meta.json as it is right before the write, and is
    /// recorded once the write went through.
    /// </summary>
    public bool ApplyPaste(PastePlan plan, IReadOnlyList<string> written, Services.Backups.BackupOperation? backup = null)
    {
        if (Project is not { } project)
        {
            ModPaste.Delete(written);
            backup?.Dispose();
            return false;
        }

        PasteResult? result = null;
        IReadOnlyDictionary<OptionRef, OptionRef> moved = new Dictionary<OptionRef, OptionRef>();
        var groups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!TryEditStructure(project, meta =>
            {
                backup?.KeepMeta();   // the file as it is now, read again just before this edit
                result = ModPaste.Apply(meta, plan);
                // A duplicate goes from the end to right after what it copies.
                if (plan.AfterOption is { } original && result.Option is { } copy && meta.FindGroupView(original.Group) is { } group
                    && group.Options.FirstOrDefault(o => o.Ref == original) is { } beside)
                    result = result with { Option = Shift(meta, copy, beside.Index + 2 - group.Options.Count, ref moved) ?? copy };
                else if (plan.AfterGroup is { } first && result.GroupId is { } made && meta.FindGroupView(first) is { } firstNow && meta.FindGroupView(made) is { } last)
                    result = result with { GroupId = ShiftGroup(meta, made, firstNow.Index + 1 - last.Index, ref moved, groups) ?? made };
            }) || result == null)
        {
            ModPaste.Delete(written);
            backup?.Dispose();
            return false;
        }
        Revision++;
        if (moved.Count > 0 || groups.Count > 0)
        {
            backup?.OptionsMoved(moved);
            Readdress(project, moved, groups);
        }
        var unrecorded = backup?.CommitDone();

        var what = plan.Target.Kind switch
        {
            PasteKind.NewGroup  => $"the group {result.Name}",
            PasteKind.NewOption => $"{result.Name} into {project.Meta.FindGroupView(result.GroupId ?? string.Empty)?.Name}",
            _                   => $"{plan.Clip.Name} into {project.Meta.OptionLabel(plan.Target.Option)}",
        };
        var missing = plan.Missing.Count > 0 ? $" Skipped {plan.Missing.Count} missing file(s) from {plan.Clip.SourceName}." : string.Empty;
        NotifyDone(project, unrecorded, $"{plan.Verb} {what}.{missing}", plan.Missing.Count > 0 ? Severity.Warning : Severity.Info);

        if (result.Option is { } option)
            FocusOption(option);
        else if (result.GroupId is { } group)
            FocusGroup(group);
        return true;
    }

    /// <summary>
    /// Puts a move into the mod (its files copied by now, <paramref name="written"/>, see <see cref="ModEditor.Move"/>)
    /// in one write of meta.json, and points the set-ups here at the target (<see cref="OptionMove.Retarget"/>).
    /// Once the sidecar is written, the files the move left behind go (those nothing still needs, see
    /// <see cref="MoveLeftBehind"/>), <paramref name="backup"/> is recorded and the target opens. Penumbra's
    /// settings stay as they are. False when the mod is closed or the move can't go in: the copies are
    /// deleted again and the backup isn't recorded.
    /// </summary>
    public bool ApplyMove(MovePlan plan, bool replaceClashes, IReadOnlyList<string> written, Services.Backups.BackupOperation backup)
    {
        if (Project is not { } project)
        {
            ModPaste.Delete(written);
            backup.Dispose();
            return false;
        }

        using var noStep = NoStep();
        // Read before the write. The picks stay, so what was in use from the source may need one now.
        bool wasOn = _editor.Settings.IsOn(plan.Source.Option) == true;

        MoveResult? result = null;
        var leftBehind = new List<string>();
        try
        {
            project.EditStructure(meta =>
            {
                leftBehind = MoveLeftBehind(meta, plan);
                result = OptionMove.Apply(meta, plan, replaceClashes);
            });
        }
        catch (Exception ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Could not move {0} in {1}", plan.Name, project.FolderPath);
            Notify(ex is IOException or UnauthorizedAccessException ? $"Nothing was moved: could not write meta.json ({ex.Message})."
                 : ex.Message.EndsWith("Nothing was moved.", StringComparison.Ordinal) ? ex.Message
                 : $"Nothing was moved: {ex.Message}", Severity.Error);
            StructureFailed = true;
            result = null;   // set before meta.json failed to save: nothing was moved
        }
        if (result == null)
        {
            ModPaste.Delete(written);
            backup.Dispose();
            return false;
        }
        Revision++;

        // The ledger is written before any file goes: the next update reads it from disk.
        string? saveError = null;
        if (OptionMove.Retarget(project.Sidecar, project.FolderPath, plan, result))
        {
            project.MarkLedgerDirty();
            try
            {
                project.Flush();
                project.DeleteSidecarIfEmpty();
            }
            catch (Exception ex)
            {
                saveError = ex.Message;   // kept dirty: written with the next flush
            }
        }
        Readdressed?.Invoke(result.Gone, result.Moved, OptionMove.Joined(plan, result));
        if (saveError == null)
        {
            // Only files the backup holds: a target file changed since the plan stays.
            var kept = backup.Entry.Files.Select(f => PathNormalizer.RelKey(f.RelPath)).ToHashSet(StringComparer.Ordinal);
            project.DeleteUnused(leftBehind.Where(rel => kept.Contains(PathNormalizer.RelKey(rel))),
                (rel, ex) => StudioServices.Log.Debug(ex, "[Studio] Could not delete {0}", rel));
        }
        var unrecorded = backup.CommitDone();

        var meta = project.Meta;
        var text = $"Moved {plan.Name} into {meta.OptionLabel(result.Target)}.";
        if (result.RemovedGroupName is { } removed)
            text += $" {removed} was removed from the mod.";
        if (PicksMayShift(plan, result, _host.PenumbraIpc.IsAvailable))
            text += " Selected options may have shifted. Check them in Penumbra.";
        if (saveError != null)
            text += $" No files were deleted because {StudioProject.FileName} could not be saved ({saveError}).";
        NotifyDone(project, unrecorded, text, saveError != null ? Severity.Warning : Severity.Info);
        // Whether the target is picked is known once Penumbra read the mod again (this frame) and is asked again (the next).
        if (wasOn)
        {
            _movePick = (Status!, result.Target);
            _editor.Settings.Refresh();
        }

        // The selection goes to the target below, so only the item browser's option has to follow what moved up.
        AddInto = AfterRemoval(AddInto, result.Gone, result.Moved);
        FocusOption(result.Target);
        return true;
    }

    /// <summary>
    /// Whether a move can leave other options picked: Penumbra keeps picks by position, and the reload that puts them back by
    /// name (<c>GroupShrinkReload</c>) doesn't run while it isn't there.
    /// </summary>
    internal static bool PicksMayShift(MovePlan plan, MoveResult result, bool penumbraAvailable)
        => !penumbraAvailable && result.Gone.Contains(plan.Source.Option);

    /// <summary>
    /// Puts a group's merge into the mod (its files copied by now, <paramref name="written"/>, see <see cref="ModEditor.Merge"/>)
    /// in one write of meta.json, and points the set-ups here at where each option went (<see cref="GroupMerge.Retarget"/>).
    /// Then, as <see cref="ApplyMove"/> does, the files it left behind go, <paramref name="backup"/> is recorded
    /// and the target group opens. False when the mod is closed or the merge can't go in: the copies
    /// are deleted again and the backup isn't recorded.
    /// </summary>
    public bool ApplyMerge(MergePlan plan, bool replaceClashes, IReadOnlyList<string> written, Services.Backups.BackupOperation backup)
    {
        if (Project is not { } project)
        {
            ModPaste.Delete(written);
            backup.Dispose();
            return false;
        }

        using var noStep = NoStep();
        GroupMergeResult? result = null;
        try
        {
            project.EditStructure(meta => result = GroupMerge.Apply(meta, plan, replaceClashes));
        }
        catch (Exception ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Could not merge {0} into {1} in {2}", plan.FromName, plan.IntoName, project.FolderPath);
            Notify(ex is IOException or UnauthorizedAccessException ? $"Nothing was merged: meta.json could not be written ({ex.Message})."
                 : ex.Message.EndsWith("Nothing was merged.", StringComparison.Ordinal) ? ex.Message
                 : $"Nothing was merged: {ex.Message}", Severity.Error);
            StructureFailed = true;
            result = null;   // set before meta.json failed to save: nothing was merged
        }
        if (result == null)
        {
            ModPaste.Delete(written);
            backup.Dispose();
            return false;
        }
        Revision++;

        // The ledger is written before any file goes: the next update reads it from disk.
        string? saveError = null;
        if (GroupMerge.Retarget(project.Sidecar, project.FolderPath, result))
        {
            project.MarkLedgerDirty();
            try
            {
                project.Flush();
                project.DeleteSidecarIfEmpty();
            }
            catch (Exception ex)
            {
                saveError = ex.Message;   // kept dirty: written with the next flush
            }
        }
        // Step by step, as the set-ups followed (see GroupMerge.Retarget).
        foreach (var step in result.Steps)
        {
            if (step.Join is { } join && step.Result is { } joined)
                Readdressed?.Invoke(joined.Gone, joined.Moved, OptionMove.Joined(join, joined));
            else
                Readdressed?.Invoke(Array.Empty<OptionRef>(), step.Moved, NoneJoined);
        }
        if (saveError == null)
        {
            // Only files the backup holds.
            var kept = backup.Entry.Files.Select(f => PathNormalizer.RelKey(f.RelPath)).ToHashSet(StringComparer.Ordinal);
            project.DeleteUnused(plan.LeftBehind.Where(rel => kept.Contains(PathNormalizer.RelKey(rel))),
                (rel, ex) => StudioServices.Log.Debug(ex, "[Studio] Could not delete {0}", rel));
        }
        var unrecorded = backup.CommitDone();

        var text = $"{plan.FromName} merged into {plan.IntoName}.";
        if (saveError != null)
            text += $" No file was deleted: {StudioProject.FileName} could not be saved ({saveError}).";
        NotifyDone(project, unrecorded, text, saveError != null ? Severity.Warning : Severity.Info);

        AddInto = GroupMerge.Follow(AddInto, result);
        _editor.Settings.Refresh();
        FocusGroup(result.Into);
        return true;
    }

    /// <summary>The status a move with entries in use just gave, and its target, until the picks after it are read.</summary>
    private (StatusMessage Status, OptionRef Target)? _movePick;

    /// <summary>
    /// Called once per frame, after the picks were read: when the moved entries were in use and the
    /// target isn't picked after the move, the move's status (if still shown) says to pick it.
    /// </summary>
    public void SettleMoveStatus()
    {
        if (_movePick is not { } pending)
            return;
        _movePick = null;
        if (Project is not { } project || pending.Target.IsDefault || !ReferenceEquals(Status, pending.Status)
            || _editor.Settings.IsOn(pending.Target) == true)
            return;
        var meta = project.Meta;
        Notify($"{pending.Status.Text} Select {meta.OptionName(pending.Target)} in {meta.FindGroupView(pending.Target.Group)?.Name} to enable it.",
            pending.Status.Severity);
    }

    /// <summary>
    /// The files a move leaves behind in the mod folder: the old places of those it copies, and the
    /// target's own files at the paths it replaces (never one a moved entry points at). They go into its
    /// backup, and are deleted after it once nothing needs them.
    /// </summary>
    internal static List<string> MoveLeftBehind(PenumbraModMeta meta, MovePlan plan)
    {
        var rels = plan.Entries.Where(e => e.CopiesFile && !e.KeepInSource).Select(e => e.FromRel).ToList();
        foreach (var clash in plan.Clashes)
            if (meta.TryGetFile(plan.Target, clash, out var rel) && PathNormalizer.IsSafeRel(rel)
                && !plan.Entries.Any(e => PathNormalizer.SameRel(e.ToRel, rel)))
                rels.Add(rel);   // a manipulation's identity or a swap has no file here
        return rels.DistinctBy(PathNormalizer.RelKey).ToList();
    }

    /// <summary>Copies a local file into the mod once, over its file at the game path (see <see cref="ModEditor.ReplaceFile"/>).</summary>
    public bool ReplaceFile(string gamePath, OptionRef option, string source, bool vanilla) => _editor.ReplaceFile(gamePath, option, source, vanilla);

    /// <summary>Copies a local file into the mod once, for the file several options have at the game path (see <see cref="ModEditor.ReplaceFile(string, IReadOnlyList{OptionRef}, string)"/>).</summary>
    public void ReplaceFile(string gamePath, IReadOnlyList<OptionRef> options, string source) => _editor.ReplaceFile(gamePath, options, source);

    /// <summary>Copies a local file over one of the mod's files, for every entry using it (see <see cref="ModEditor.ReplaceFileEverywhere"/>).</summary>
    public void ReplaceFileEverywhere(string relPath, string source) => _editor.ReplaceFileEverywhere(relPath, source);

    /// <summary>Why the mod's options, groups and entries stay as they are just now (see <see cref="ModEditor.EntriesBlock"/>); null when they can change.</summary>
    public string? EntriesBlock => _editor.EntriesBlock;

    /// <summary>
    /// Finishes a file copied into the mod: an added one gets its entry in one write of meta.json,
    /// and the backup is recorded. False when the mod is closed or meta.json can't take the entry:
    /// an added file is deleted again then.
    /// </summary>
    public bool ApplyReplace(ReplaceDone done)
    {
        if (Project is not { } project)
        {
            if (done.Target.Adds)
            {
                ModPaste.Delete(new[] { done.FullPath });
                done.Backup?.Dispose();
            }
            else
                done.Backup?.CommitDone();
            return false;
        }
        if (done.Target.Adds)
        {
            // One write for every option the file is for: all of them get the entry, or none.
            var path = PathNormalizer.GamePath(done.GamePath);
            if (!TryEditStructure(project, meta =>
                {
                    foreach (var option in done.Entries)
                        meta.SetFile(option, path, done.Target.RelPath);
                }))
            {
                ModPaste.Delete(new[] { done.FullPath });
                done.Backup?.Dispose();
                return false;
            }
            Revision++;
        }
        var unrecorded = done.Backup?.CommitDone();

        using var noStep = NoStep();   // the file has its row in the save history
        // A set-up still at that path is made again from the new file: a link to a local file set up
        // before goes (the mod's own file has the copy now), materials reassigned stay.
        foreach (var option in done.Entries)
        {
            if (FindReplacement(done.GamePath, option) is not { } record)
                continue;
            if (!string.IsNullOrWhiteSpace(record.SourcePath))
                ClearReplacement(done.GamePath, option);
            else
                TouchReplacements();
        }
        NotifyDone(project, unrecorded, done.Unique ? $"Made {Path.GetFileName(done.GamePath)} unique in {project.Meta.OptionLabel(done.Option)}."
             : done.Options is { Count: > 1 } several
                ? $"{Path.GetFileName(done.GamePath)} ← {Path.GetFileName(done.Source)} in {string.Join(", ", several.Select(project.Meta.OptionLabel))}"
                : $"{Path.GetFileName(done.GamePath)} ← {Path.GetFileName(done.Source)}", Severity.Info);
        return true;
    }

    /// <summary>
    /// Takes the entry <paramref name="option"/> / <paramref name="gamePath"/> out of <paramref name="meta"/>
    /// when it still points at <paramref name="expectedRel"/>; returns the file it pointed at, or null.
    /// <paramref name="changed"/> says it points at another file now (left as it is).
    /// </summary>
    internal static string? RemoveFileIfStill(PenumbraModMeta meta, OptionRef option, string gamePath, string expectedRel, out bool changed)
    {
        changed = false;
        if (!meta.TryGetFile(option, gamePath, out var rel))
            return null;
        if (!PathNormalizer.SameRel(rel, expectedRel))
        {
            changed = true;
            return null;
        }
        return meta.RemoveFile(option, gamePath) ? rel : null;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Writing the mod
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Raised with the keys (<see cref="WriteConflict.KeyFor"/>) of the files an update made the mod's own (see <see cref="AdoptWritten"/>).</summary>
    public event Action<IReadOnlyList<string>>? Adopted;

    /// <summary>
    /// After an update of the open mod was written: the replacements it wrote from files outside the
    /// mod (<paramref name="written"/>, as the update had them) go, with their ledger lines, so what
    /// they wrote stays as the mod's own files and nothing follows those files any more (see
    /// <see cref="SourceLinks.AdoptWritten"/>). Saved at once; nothing is written into the mod for
    /// it. Returns the keys of the files let go of.
    /// </summary>
    public IReadOnlyList<string> AdoptWritten(IEnumerable<ResourceReplacement> written)
    {
        if (Project is not { } project)
            return Array.Empty<string>();
        using var noStep = NoStep();   // the write has its row in the save history
        var keys = SourceLinks.AdoptWritten(project.Sidecar, project.FolderPath, written);
        if (keys.Count == 0)
            return keys;
        project.Sidecar.PruneAdoptedCopies(project.Meta);
        project.MarkLedgerDirty();
        Revision++;
        Flush();
        project.DeleteSidecarIfEmpty();
        Adopted?.Invoke(keys);
        return keys;
    }

    /// <summary>
    /// A deep copy of everything an update of the mod needs — every replaced resource, the mod's
    /// meta.json — taken on the render thread so the worker never reads what the UI is editing.
    /// </summary>
    public WriteRequest CreateWriteRequest(IReadOnlyDictionary<string, ConflictChoice> resolutions)
    {
        var project = Project ?? throw new InvalidOperationException("No mod is open.");
        project.RefreshFromDisk();   // lay it out on what is on disk now, if Penumbra changed it

        return new WriteRequest
        {
            ModPath           = project.FolderPath,
            ModFolderName     = project.FolderName,
            Meta              = project.Meta.Clone(),
            PreviousLedger    = project.Sidecar.Ledger.Clone(),
            Sidecar           = StudioProjectStore.DeepClone(project.Sidecar),
            CreatedHere      = project.CreatedHere,
            Replacements      = project.Sidecar.Replacements.Select(r => r.Clone()).ToList(),
            Manipulations     = project.Sidecar.Manipulations.Select(m => m.Clone()).ToList(),
            OwnedGroups       = project.Sidecar.OwnedGroups.Select(g => g.Clone()).ToList(),
            Backups           = _host.Backups,
            CacheRoot         = () => _host.CacheRoot,
            Vanilla           = _host.GameData.VanillaFiles,
            PluginDirectory   = _host.PluginDirectory,
            CacheDirectory    = _host.TextureCacheDirectory,
            ConvertTexture    = _host.PenumbraTextures.Available ? _host.PenumbraTextures.Convert : null,
            CheckTexture      = _host.PenumbraTextures.Available ? _host.PenumbraTextures.ConvertChecked : null,
            Resolutions       = new Dictionary<string, ConflictChoice>(resolutions),
            Revision          = SetUpRevision,
        };
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Persistence
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Records that the replacements changed: saved shortly, and written into the mod once edits settle.</summary>
    public void MarkDirty()
    {
        Revision++;
        SetUpRevision++;
        _sinceSetUpChange.Restart();
        _editedAt = DateTimeOffset.UtcNow;
        _dirty = true;
        _sinceDirty.Restart();
    }

    /// <summary>Called once per frame: writes pending edits once they have settled.</summary>
    public void FlushIfDue()
    {
        bool metaPending = Project is { MetaDirty: true };
        if ((_dirty || metaPending || Project is { SidecarDirty: true }) && _sinceDirty.Elapsed >= SaveDelay)
            Flush();
        else if ((metaPending || Project is { SidecarDirty: true }) && !_sinceDirty.IsRunning)
            _sinceDirty.Restart();
    }

    /// <summary>Writes pending edits now — before the mod is updated, on window close and plugin unload.</summary>
    public void Flush()
    {
        var project = Project;
        if (project == null)
        {
            _dirty = false;
            return;
        }

        SettleStep();
        if (_dirty)
        {
            _dirty = false;
            project.MarkSidecarDirty();
        }

        try
        {
            project.Flush();
        }
        catch (Exception ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Could not save {0}", project.FolderPath);
            Notify($"Could not save the mod's files: {ex.Message}", Severity.Error);
        }
        _sinceDirty.Reset();
    }
}
