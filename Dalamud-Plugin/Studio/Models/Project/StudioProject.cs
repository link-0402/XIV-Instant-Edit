using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Studio.Models.Project;

/// <summary>
/// What Edit mode keeps about one mod beyond what Penumbra's meta.json can hold: the resources the
/// user is replacing or adding from files of their own, and a ledger of what it last wrote into the
/// mod, so each update only rewrites what a replacement changed and tidies up after itself, without
/// ever touching anything it did not write or anything changed elsewhere since.
///
/// Stored as <see cref="FileName"/> inside the mod folder, so it travels with the mod. Penumbra
/// ignores it (it lists it among the folder's unused files). A mod only has one while something of
/// the user's own is in it; Build mode never writes one. A replacement only ever points at the mod's
/// own files for good, stored relative to the mod folder: a file from elsewhere on this PC is copied
/// in by the next update and the replacement is let go of then (see <see cref="SourceLinks"/>), so
/// the mod never follows a file outside it, and a shared mod carries no user name or folder layout.
/// </summary>
[Serializable]
public class StudioProject
{
    public const string FileName = ".instant-edit-project.json";

    /// <summary>2 since port set-ups live in Build mode only; 1 could also hold them (see <see cref="ReleasePortSetUps"/>).</summary>
    public int FormatVersion { get; set; } = 2;

    /// <summary>Whether XIV Instant Edit made this mod folder, so writing into it needs no backup first.</summary>
    public bool CreatedHere { get; set; }

    /// <summary>
    /// Read from older sidecars only: named the file in Instant Edit's config folder that kept the
    /// local paths of their replacements. Let go of when the mod is opened (see <see cref="SourceLinks.LetGoOfLocalFiles"/>).
    /// </summary>
    public Guid? LocalId { get; set; }

    /// <summary>Resources of the mod being replaced, added or made here.</summary>
    public List<ResourceReplacement> Replacements { get; set; } = new();

    /// <summary>Metadata entries of the mod set or taken out here (EQP, EST, EQDP, IMC), each written through the ledger.</summary>
    public List<ManipulationEdit> Manipulations { get; set; } = new();

    /// <summary>Groups this plugin makes in the mod (an item's part toggles), each written through the ledger.</summary>
    public List<OwnedGroup> OwnedGroups { get; set; } = new();

    /// <summary>
    /// What the mod was last updated with. Written by the update itself (see
    /// <see cref="StudioProjectStore.SaveLedger"/>); saving the set-ups keeps whatever is on disk.
    /// </summary>
    public WriteLedger Ledger { get; set; } = new();

    /// <summary>
    /// Gear and character features added to the mod from the game: their game files are listed in the
    /// mod's tree so they can be replaced, made or edited like the mod's own. Only what the game item
    /// is and where its files go is kept — whatever is put there is an ordinary replacement.
    /// </summary>
    public List<AddedItem> AddedItems { get; set; } = new();

    /// <summary>
    /// Builder materials provided elsewhere (<see cref="MaterialSetup.Provided"/>): no file of the mod stands for one,
    /// so this is all a mod window can read it back from.
    /// </summary>
    public List<ProvidedMaterial> ProvidedMaterials { get; set; } = new();

    public ProjectUiState Ui { get; set; } = new();

    // ── Read from older sidecars only ────────────────────────────────────────
    // Test builds of 0.3 made new mods in Edit mode and kept their port set-ups here ("Items", and
    // "Stash" for removed ones), mapping the mod's files to local source files for good. They are
    // read only so that they can be let go of; nothing writes them again.

    [JsonProperty("Items")]
    public JToken? LegacyItems { get; set; }

    [JsonProperty("Stash")]
    public JToken? LegacyStash { get; set; }

    /// <summary>Set when reading let go of port set-ups (see <see cref="ReleasePortSetUps"/>), so the file is written again without them.</summary>
    [JsonIgnore]
    public bool ReleasedPorts { get; private set; }

    /// <summary>
    /// Drops the ledger's lines for the files <paramref name="replacement"/> writes, keeping each file
    /// they name in <see cref="AdoptedCopies"/>; returns those files' keys.
    /// </summary>
    internal List<string> DropLedgerLines(ResourceReplacement replacement)
    {
        var outputs = SourceLinks.OutputKeys(replacement).Distinct(StringComparer.Ordinal).ToList();
        var drop = outputs.ToHashSet(StringComparer.Ordinal);
        foreach (var line in Ledger.Files.Where(f => !f.Removed && f.RelPath.Length > 0 && drop.Contains(WriteConflict.KeyFor(OptionRef.Parse(f.Option), f.GamePath))))
        {
            var key = WriteConflict.KeyFor(OptionRef.Parse(line.Option), line.GamePath);
            AdoptedCopies.RemoveAll(c => WriteConflict.KeyFor(OptionRef.Parse(c.Option), c.GamePath) == key);
            AdoptedCopies.Add(new AdoptedCopy { GamePath = line.GamePath, Option = line.Option, RelPath = line.RelPath });
        }
        Ledger.Files.RemoveAll(f => drop.Contains(WriteConflict.KeyFor(OptionRef.Parse(f.Option), f.GamePath)));
        return outputs;
    }

    /// <summary>Forgets the copies the option no longer points at (see <see cref="AdoptedCopies"/>). Returns whether any went.</summary>
    internal bool PruneAdoptedCopies(PenumbraModMeta meta)
        => AdoptedCopies.RemoveAll(c => !meta.TryGetFile(OptionRef.Parse(c.Option), c.GamePath, out var rel) || !PathNormalizer.SameRel(rel, c.RelPath)) > 0;

    /// <summary>
    /// Files an update copied into the mod from files of the user's own, whose replacements were let go
    /// of: the next file put at the same place is written over the copy (backed up first), while the
    /// option still points at it, rather than beside it, so no unused copy is left in the mod.
    /// </summary>
    public List<AdoptedCopy> AdoptedCopies { get; set; } = new();

    /// <summary>Whether there is nothing left worth keeping: no replacement, and nothing written by one.</summary>
    [JsonIgnore]
    public bool IsEmpty => Replacements.Count == 0 && Ledger.Files.Count == 0 && AddedItems.Count == 0 && AdoptedCopies.Count == 0
                           && ProvidedMaterials.Count == 0 && Manipulations.Count == 0 && OwnedGroups.Count == 0 && Ledger.Manipulations.Count == 0 && Ledger.Groups.Count == 0;

    /// <summary>
    /// Lets go of port set-ups an older sidecar holds: their local source paths are forgotten, and
    /// what they wrote becomes the mod's own — dropped from the ledger, so no update ever takes it
    /// back out of the mod. Only what the replacements wrote stays recorded (the groups and
    /// manipulations older ledgers listed were written by ports alone, and are no longer read).
    /// Returns whether there was anything to let go of.
    /// </summary>
    public bool ReleasePortSetUps()
    {
        if (LegacyItems == null && LegacyStash == null)
            return false;
        LegacyItems = null;
        LegacyStash = null;

        var owned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var replacement in Replacements)
        {
            var option = OptionRef.Parse(replacement.Option);
            owned.Add(WriteConflict.KeyFor(option, replacement.GamePath));
            if (replacement.Authored is { } material)
                foreach (var tex in material.Textures)
                    owned.Add(WriteConflict.KeyFor(option, ResourceNaming.SlotTexturePath(replacement.GamePath, tex)));
        }
        Ledger.Files.RemoveAll(f => !owned.Contains(WriteConflict.KeyFor(OptionRef.Parse(f.Option), f.GamePath)));
        FormatVersion = 2;
        ReleasedPorts = true;
        return true;
    }
}

/// <summary>
/// One resource of the mod being replaced, added or made here. Textures are converted as they are
/// written into the mod (a .tex is copied as it is); every other kind of file is copied in unchanged.
/// One made from a file outside the mod is written once and then let go of (see <see cref="SourceLinks"/>).
/// </summary>
[Serializable]
public class ResourceReplacement
{
    /// <summary>The game path the file is served at.</summary>
    public string GamePath { get; set; } = string.Empty;

    /// <summary>Which option carries it (the persisted form of an OptionRef; empty = the mod's default files).</summary>
    public string Option { get; set; } = string.Empty;

    /// <summary>The file it comes from: one of the mod's own, or a file of the user's own until the next update copies it in.</summary>
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>
    /// The game file it is a copy of, for a file the game only loads from one path (an item's effect, under the
    /// set's own effect number); empty for every other replacement. Copied in by the next update and let go of
    /// then, like a file of the user's own.
    /// </summary>
    public string GameSource { get; set; } = string.Empty;

    /// <summary>What an image is compressed to. Ignored for a .tex source and for anything that is not a texture.</summary>
    public TextureCompression Compression { get; set; } = TextureCompression.Auto;

    /// <summary>True when the option did not have this game path before: it is added rather than repointed.</summary>
    public bool IsNew { get; set; }

    public DateTime AddedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// A material made here rather than taken from a file: its shader and texture slots (whose
    /// images are converted beside it). Built from a bundled preset, or from the game's own material
    /// at this path when <see cref="CloneGameMaterial"/> is set. <see cref="SourcePath"/> is unused then.
    /// </summary>
    public MaterialSetup? Authored { get; set; }

    /// <summary>For an authored material: start from the game's own material at this path (or <see cref="TemplatePath"/>) instead of a preset.</summary>
    public bool CloneGameMaterial { get; set; }

    /// <summary>
    /// For an authored material: start from the mod's own material at this path (or
    /// <see cref="TemplatePath"/>) — what the option has there, else the game's — keeping its shader,
    /// colour table and settings. How a material of the mod is edited here.
    /// </summary>
    public bool CloneModMaterial { get; set; }

    /// <summary>For an authored material cloned from another one: that material's game path. Empty = its own path.</summary>
    public string TemplatePath { get; set; } = string.Empty;

    /// <summary>
    /// For an option's copy of a material cloned from its own path: the option (as <see cref="Option"/> is written) whose own
    /// file it was copied from, read while its own option has none yet. Null when not known.
    /// </summary>
    public string? TemplateOption { get; set; }

    /// <summary>
    /// For a model: the material each of its meshes is pointed at instead (as a model names one,
    /// "/mt_c0201e6114_top_a.mtrl"), by mesh — or by material slot, for set-ups saved before
    /// <see cref="MaterialNamesPerMesh"/>; an empty entry keeps the mesh's own. Applied to
    /// <see cref="SourcePath"/> when one is set, else to the mod's own model at this path (or the
    /// game's) — which is how a model of the mod gets its materials reassigned.
    /// </summary>
    public List<string> MaterialNames { get; set; } = new();

    /// <summary>
    /// True when <see cref="MaterialNames"/> are by mesh of the model's first LOD rather than by
    /// material slot: meshes that share a slot can then load different materials, and the model is
    /// written with that slot split for them. Set-ups saved before this was possible are by slot.
    /// </summary>
    public bool MaterialNamesPerMesh { get; set; }

    /// <summary>
    /// The name each mesh is pointed at (empty keeps its own), given the slot each mesh uses
    /// (<paramref name="meshSlots"/>): <see cref="MaterialNames"/> as they are, or read through the
    /// slots for a set-up saved by slot.
    /// </summary>
    public List<string> MeshMaterialNames(IReadOnlyList<int> meshSlots)
    {
        if (MaterialNamesPerMesh)
            return MaterialNames.ToList();
        return meshSlots.Select(s => s >= 0 && s < MaterialNames.Count ? MaterialNames[s] : string.Empty).ToList();
    }

    /// <summary>Converts a set-up saved by slot to one by mesh (see <see cref="MaterialNamesPerMesh"/>).</summary>
    public void UseMeshMaterialNames(IReadOnlyList<int> meshSlots)
    {
        if (MaterialNamesPerMesh)
            return;
        MaterialNames = MeshMaterialNames(meshSlots);
        while (MaterialNames.Count > 0 && string.IsNullOrWhiteSpace(MaterialNames[^1]))
            MaterialNames.RemoveAt(MaterialNames.Count - 1);
        MaterialNamesPerMesh = true;
    }

    public bool IsAuthored => Authored != null;

    /// <summary>Whether any of the model's material slots is pointed somewhere else.</summary>
    public bool ReassignsMaterials => MaterialNames.Any(n => !string.IsNullOrWhiteSpace(n));

    /// <summary>A model that only has its materials reassigned: no file of the user's own.</summary>
    public bool OnlyReassigns => Authored == null && string.IsNullOrWhiteSpace(SourcePath) && ReassignsMaterials;

    /// <summary>The game path an authored clone starts from.</summary>
    public string TemplateGamePath => string.IsNullOrWhiteSpace(TemplatePath) ? GamePath : TemplatePath;

    /// <summary>A file the builder makes rather than takes: a model with its materials renamed, a dummy model, a texture slot. Null for every other replacement.</summary>
    public GeneratedFile? Generated { get; set; }

    /// <summary>
    /// A texture of a material made here: how that material reads it, which Auto's check and the mipmaps follow. Null when
    /// that isn't known (a copy of another material, a set-up saved before this was kept) or doesn't shape the file.
    /// </summary>
    public TextureReading? Reading { get; set; }

    /// <summary>The option's entry at <see cref="GamePath"/> is taken out (the mod's file stays on disk); undone when the replacement goes.</summary>
    public bool Removes { get; set; }

    /// <summary>An authored material made dyeable from its diffuse: what its colour table is made from. Null for every other replacement.</summary>
    [JsonProperty]
    internal DyeableBuildSource? Dyeable { get; set; }

    public ResourceReplacement Clone()
    {
        var copy = (ResourceReplacement)MemberwiseClone();
        copy.Authored      = Authored?.Clone();
        copy.MaterialNames = MaterialNames.ToList();
        copy.Generated     = Generated?.Clone();
        return copy;
    }
}

/// <summary>How a material reads one of its textures, from the preset the material is made from (see <c>AutoCompression.ReadingOf</c>).</summary>
[Serializable]
public sealed record TextureReading
{
    public TextureType Type { get; init; }

    public string ShaderPackage { get; init; } = string.Empty;

    /// <summary>The material's alpha cutoff, 0 for none; null when its preset isn't known, so a cut-out and blending both count.</summary>
    public float? AlphaThreshold { get; init; }

    public bool Translucent { get; init; }
}

/// <summary>A file of the mod an update copied in from a file of the user's own (see <see cref="StudioProject.AdoptedCopies"/>).</summary>
[Serializable]
public class AdoptedCopy
{
    public string GamePath { get; set; } = string.Empty;

    /// <summary>The option whose entry points at it (persisted OptionRef; empty = default files).</summary>
    public string Option { get; set; } = string.Empty;

    /// <summary>The file, relative to the mod folder.</summary>
    public string RelPath { get; set; } = string.Empty;
}

/// <summary>What a <see cref="GeneratedFile"/> makes.</summary>
public enum GeneratedKind { Model, DummyModel, Texture }

/// <summary>
/// A file the mod builder makes the way a build would: a model whose meshes point at the item's
/// materials (and hair meshes get their second UV map), a dummy model shaped on the game's, or a
/// texture made from a slot of a material (placeholder, alpha overlay, made mask, converted image).
/// </summary>
[Serializable]
public class GeneratedFile
{
    public GeneratedKind Kind { get; set; }

    /// <summary>Model: the material each mesh links to (see ModelMaterialLinks); null links by name, as a build does.</summary>
    public List<int>? Links { get; set; }

    /// <summary>Model, dummy model: the item's material names for this race, as a model names them.</summary>
    public List<string> WrittenNames { get; set; } = new();

    /// <summary>Model: per written name, whether its material is hair (its meshes need a second UV map).</summary>
    public List<bool> HairNames { get; set; } = new();

    /// <summary>Dummy model: the game model it is shaped on.</summary>
    public string BaseModelPath { get; set; } = string.Empty;

    /// <summary>Texture: a copy of the slot it is made from.</summary>
    public TextureSlot? Slot { get; set; }

    /// <summary>Texture: its material's shader.</summary>
    public ShaderType Shader { get; set; }

    /// <summary>Texture: what an opacity in the normal's blue is multiplied by (see PresetChecks.OpacityScale).</summary>
    public float OpacityScale { get; set; } = 1f;

    /// <summary>Texture, an index or mask of a material made dyeable: the diffuse and settings it is made from. Null otherwise.</summary>
    [JsonProperty]
    internal DyeableBuildSource? Dyeable { get; set; }

    /// <summary>Texture, a normal of a material made dyeable: the diffuse whose alpha goes into its blue. Empty otherwise.</summary>
    public string OpacityFrom { get; set; } = string.Empty;

    public GeneratedFile Clone()
    {
        var copy = (GeneratedFile)MemberwiseClone();
        copy.Links        = Links?.ToList();
        copy.WrittenNames = WrittenNames.ToList();
        copy.HairNames    = HairNames.ToList();
        copy.Slot         = Slot?.Clone();
        return copy;
    }
}

/// <summary>
/// A piece of gear or a character feature added to a mod from the game: which one, the option its
/// files go into, and the game paths of its models (one per race that has its own). Its models are
/// listed in the mod's tree, with the game's materials and textures under them, until files of the
/// user's own take their place.
/// </summary>
[Serializable]
public class AddedItem
{
    /// <summary>The subject's key (gear: the item's row id; features: see FeatureSubject).</summary>
    public uint Key { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Which option its files go into (persisted OptionRef; empty = the mod's default files).</summary>
    public string Option { get; set; } = string.Empty;

    /// <summary>The game paths of its models.</summary>
    public List<string> Models { get; set; } = new();

    public DateTime AddedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// What XIV Instant Edit last wrote into the mod, and what the replacements asked for at the time.
/// An update compares against it: what a replacement still asks for the same way is left as the mod
/// has it, however it was changed since; what no replacement makes any more is taken back out.
/// </summary>
[Serializable]
public class WriteLedger
{
    /// <summary>When the mod was last updated from the replacements.</summary>
    public DateTime? UpdatedAt { get; set; }

    public List<LedgerFile> Files { get; set; } = new();

    public List<LedgerManipulation> Manipulations { get; set; } = new();

    public List<LedgerGroup> Groups { get; set; } = new();

    public WriteLedger Clone() => new()
    {
        UpdatedAt     = UpdatedAt,
        Files         = Files.Select(f => f.Clone()).ToList(),
        Manipulations = Manipulations.Select(m => m.Clone()).ToList(),
        Groups        = Groups.Select(g => g.Clone()).ToList(),
    };
}

/// <summary>A metadata entry of one option set (or taken out) here, as compact meta.json.</summary>
[Serializable]
public class ManipulationEdit
{
    /// <summary>The option it is in (persisted OptionRef; empty = default files).</summary>
    public string Option { get; set; } = string.Empty;

    /// <summary>What the entry is about (<see cref="PenumbraModMeta.IdentityOf"/>).</summary>
    public string Identity { get; set; } = string.Empty;

    /// <summary>The whole manipulation as written; empty for a removal.</summary>
    public string Json { get; set; } = string.Empty;

    /// <summary>Takes the mod's entry out instead.</summary>
    public bool Removes { get; set; }

    /// <summary>The item it belongs to, for the conflict label.</summary>
    public string Label { get; set; } = string.Empty;

    public ManipulationEdit Clone() => (ManipulationEdit)MemberwiseClone();
}

/// <summary>A group this plugin makes in the mod, as compact meta.json.</summary>
[Serializable]
public class OwnedGroup
{
    public string Id { get; set; } = string.Empty;
    public string Json { get; set; } = string.Empty;

    /// <summary>The item it belongs to, for the conflict label.</summary>
    public string Label { get; set; } = string.Empty;

    public OwnedGroup Clone() => (OwnedGroup)MemberwiseClone();
}

/// <summary>A metadata entry this plugin last wrote (or took out), and what the mod had there before.</summary>
[Serializable]
public class LedgerManipulation
{
    public string Option { get; set; } = string.Empty;
    public string Identity { get; set; } = string.Empty;

    /// <summary>The entry as written; null when it was taken out.</summary>
    public string? Written { get; set; }

    /// <summary>The mod's entry before the first write, put back when the edit goes; null when it had none.</summary>
    public string? Original { get; set; }

    public LedgerManipulation Clone() => (LedgerManipulation)MemberwiseClone();
}

/// <summary>A group this plugin last wrote, and the mod's group of that id before the first write.</summary>
[Serializable]
public class LedgerGroup
{
    public string Id { get; set; } = string.Empty;
    public string Written { get; set; } = string.Empty;

    /// <summary>The mod's group of that id before the first write, put back when the edit goes; null when it had none.</summary>
    public string? Original { get; set; }

    public LedgerGroup Clone() => (LedgerGroup)MemberwiseClone();
}

/// <summary>One file this plugin wrote into the mod, and the meta.json entry pointing at it.</summary>
[Serializable]
public class LedgerFile
{
    public string GamePath { get; set; } = string.Empty;
    public string RelPath  { get; set; } = string.Empty;

    /// <summary>The option whose entry points at it (persisted OptionRef; empty = default files).</summary>
    public string Option { get; set; } = string.Empty;

    /// <summary>The file's hash as this plugin last wrote it. A file is only ever overwritten or deleted while it still has this hash.</summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>What the entry pointed at before this plugin repointed it — restored when the replacement goes. Null when the entry was added.</summary>
    public string? OriginalRelPath { get; set; }

    /// <summary>
    /// What the replacement asked for when the file was last written: a key over its source file and
    /// settings, or over what it produced. An update with the same key has nothing new to write.
    /// Null for files written by versions that kept no key: their bytes are compared instead.
    /// </summary>
    public string? Intent { get; set; }

    /// <summary>Size and timestamp of the file right after it was written, to notice a change made elsewhere without reading it (-1 / 0 when unknown).</summary>
    public long Length { get; set; } = -1;
    public long WrittenTicks { get; set; }

    /// <summary>
    /// The file was changed elsewhere (in Penumbra's editor, say) after it was written here, and that
    /// change is kept: a material made here gets later changes carried over onto it, anything else is
    /// only replaced again when the user says so.
    /// </summary>
    public bool EditedElsewhere { get; set; }

    /// <summary>
    /// The file was written, but meta.json could not be pointed at it then (it couldn't be read or
    /// saved): the next update points the entry at it, even when the file itself has nothing new.
    /// </summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool EntryNotPointed { get; set; }

    /// <summary>For a material made here: its shader and the texture of each role, so changes made here can be carried over onto a copy edited elsewhere.</summary>
    public LedgerMaterial? Material { get; set; }

    /// <summary>
    /// The entry was taken out of the option rather than pointed at a file (no <see cref="RelPath"/>,
    /// no hash): put back to <see cref="OriginalRelPath"/> when the removal goes.
    /// </summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool Removed { get; set; }

    public LedgerFile Clone()
    {
        var copy = (LedgerFile)MemberwiseClone();
        copy.Material = Material?.Clone();
        return copy;
    }
}

/// <summary>A material as it was made here: the shader package, and a texture game path per role.</summary>
[Serializable]
public class LedgerMaterial
{
    public string Shader { get; set; } = string.Empty;
    public Dictionary<string, string> Textures { get; set; } = new();

    public LedgerMaterial Clone() => new() { Shader = Shader, Textures = new Dictionary<string, string>(Textures) };
}

/// <summary>Per-mod view state, so reopening a mod shows it as it was left.</summary>
[Serializable]
public class ProjectUiState
{
    /// <summary>Id of the left-pane entry last selected.</summary>
    public string? SelectedRoot { get; set; }

    /// <summary>Tree nodes the user folded away.</summary>
    public List<string> Collapsed { get; set; } = new();
}

/// <summary>
/// Reads and writes <see cref="StudioProject"/> sidecars. Two writers share one: the render thread
/// saves the replacements, and an update of the mod (on a worker) saves its ledger. Each only
/// replaces its own part of the file on disk, under <see cref="ModFiles.Gate"/>, so neither undoes
/// the other. Port set-ups an older sidecar still holds are let go of as it is read, by every reader.
/// </summary>
internal static class StudioProjectStore
{
    private static readonly JsonSerializerSettings Settings = new()
    {
        Formatting             = Formatting.Indented,
        ContractResolver       = new WritableOnlyResolver(),
        ObjectCreationHandling = ObjectCreationHandling.Replace,
        NullValueHandling      = NullValueHandling.Ignore,
        MissingMemberHandling  = MissingMemberHandling.Ignore,
    };

    public static string PathIn(string folder) => Path.Combine(folder, StudioProject.FileName);

    /// <summary>Reads the sidecar of a mod folder; null when there is none. Throws on a file that is not a sidecar.</summary>
    public static StudioProject? Load(string folder)
    {
        var path = PathIn(folder);
        if (!File.Exists(path))
            return null;
        var project = JsonConvert.DeserializeObject<StudioProject>(File.ReadAllText(path), Settings)
            ?? throw new InvalidDataException("empty project file");
        project.ReleasePortSetUps();
        SourceLinks.FromSidecar(project, folder);
        return project;
    }

    /// <summary>Removes a sidecar that holds nothing any more, so the mod is a plain Penumbra mod again.</summary>
    public static void Delete(string folder)
    {
        lock (ModFiles.Gate)
        {
            var path = PathIn(folder);
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    /// <summary>Writes the whole sidecar, ledger included: for a new mod folder, or a copy of one.</summary>
    public static void Save(string folder, StudioProject project)
    {
        lock (ModFiles.Gate)
            Write(folder, project);
    }

    /// <summary>
    /// Writes the set-ups, keeping the ledger the sidecar on disk has: an update may have written a
    /// newer one than this copy holds. With <paramref name="withLedger"/> (or when the file on disk
    /// cannot be read), this copy's ledger is written too.
    /// </summary>
    public static void SaveSetUps(string folder, StudioProject project, bool withLedger)
    {
        lock (ModFiles.Gate)
        {
            var onDisk = withLedger ? null : TryLoad(folder);
            if (onDisk == null)
            {
                Write(folder, project);
                return;
            }

            var ours = project.Ledger;
            try
            {
                project.Ledger = onDisk.Ledger;
                Write(folder, project);
            }
            finally
            {
                project.Ledger = ours;
            }
        }
    }

    /// <summary>
    /// Writes a new ledger into the sidecar on disk, keeping everything else as the file has it now
    /// (the set-ups may have been saved since <paramref name="fallback"/> was taken). A sidecar that
    /// is missing or cannot be read is written whole from <paramref name="fallback"/>.
    /// </summary>
    public static void SaveLedger(string folder, WriteLedger ledger, StudioProject fallback)
    {
        lock (ModFiles.Gate)
        {
            var project = TryLoad(folder) ?? DeepClone(fallback);
            project.Ledger = ledger;
            Write(folder, project);
        }
    }

    /// <summary>
    /// After options changed address in a mod no editor has open: what the sidecar on disk has set up for them follows (see
    /// <see cref="OptionMove.Readdress"/>). Throws when it can't be read or written.
    /// </summary>
    public static void Readdress(string folder, IReadOnlyDictionary<OptionRef, OptionRef> moved)
    {
        lock (ModFiles.Gate)
        {
            if (Load(folder) is { } project && OptionMove.Readdress(project, moved))
                Write(folder, project);
        }
    }

    /// <summary>The ledger the sidecar on disk has, or null when there is no readable one.</summary>
    public static WriteLedger? LoadLedger(string folder)
    {
        lock (ModFiles.Gate)
            return TryLoad(folder)?.Ledger;
    }

    private static StudioProject? TryLoad(string folder)
    {
        try
        {
            return Load(folder);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the sidecar: to a temporary file first, then moved over the old one. The mod's own files
    /// a replacement is made from are written relative to the mod folder, and a file of the user's own
    /// not yet copied in by name only (see <see cref="SourceLinks.ForSidecar"/>): no path of this PC
    /// goes into the mod folder.
    /// </summary>
    private static void Write(string folder, StudioProject project)
    {
        Directory.CreateDirectory(folder);
        var path = PathIn(folder);
        var written = DeepClone(project);
        SourceLinks.ForSidecar(written, folder);

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonConvert.SerializeObject(written, Settings), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public static StudioProject DeepClone(StudioProject project)
        => JsonConvert.DeserializeObject<StudioProject>(JsonConvert.SerializeObject(project, Settings), Settings)!;

    /// <summary>Whether two ledgers say the same thing, whenever they were written — so an update that changed nothing leaves the sidecar alone.</summary>
    public static bool SameLedger(WriteLedger a, WriteLedger b)
    {
        static string Text(WriteLedger ledger)
        {
            var copy = ledger.Clone();
            copy.UpdatedAt = null;
            return JsonConvert.SerializeObject(copy, Settings);
        }
        return Text(a) == Text(b);
    }

    /// <summary>Leaves out read-only conveniences (IsAuthored, RaceGender, IsShared …): only what can be read back is written.</summary>
    private sealed class WritableOnlyResolver : DefaultContractResolver
    {
        protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization memberSerialization)
        {
            var property = base.CreateProperty(member, memberSerialization);
            if (!property.Writable)
                property.ShouldSerialize = _ => false;
            return property;
        }
    }
}

/// <summary>
/// The files a replacement is made from (its own file, each image of a material made here, a dyeable
/// diffuse and its models). The mod editor only keeps those that are the mod's own: one from elsewhere
/// on this PC is converted into the mod by the next update, and the replacement goes then, its result
/// now the mod's own file (see <see cref="StudioProject.Adopt"/>). In the sidecar the mod's own files
/// are written relative to the mod folder and anything else by name only, so a shared mod carries no
/// path of this PC; in memory both are full paths.
/// </summary>
internal static class SourceLinks
{
    /// <summary>Calls <paramref name="map"/> with each file field of every replacement of the sidecar and its key, and sets the field to what it returns.</summary>
    public static void Visit(StudioProject project, Func<string, string, string> map)
    {
        foreach (var replacement in project.Replacements)
            Visit(replacement, map);
    }

    /// <summary>Calls <paramref name="map"/> with each file field of a replacement and its key, and sets the field to what it returns.</summary>
    public static void Visit(ResourceReplacement replacement, Func<string, string, string> map)
    {
        var key = $"{replacement.Option}|{PathNormalizer.GamePath(replacement.GamePath)}";
        replacement.SourcePath = map(key, replacement.SourcePath);
        if (replacement.Generated?.Slot is { } slot)
            VisitSlot(slot, $"{key}|gen", map);
        if (replacement.Generated is { } generated)
        {
            if (generated.Dyeable is { } made)
                generated.Dyeable = Mapped(made, $"{key}|gen|dye", map);
            generated.OpacityFrom = map($"{key}|gen|opacity", generated.OpacityFrom);
        }
        if (replacement.Dyeable is { } dyeable)
            replacement.Dyeable = Mapped(dyeable, $"{key}|dye", map);
        if (replacement.Authored is not { } material)
            return;
        material.SourcePath = map($"{key}|mtrl", material.SourcePath);
        for (int i = 0; i < material.Textures.Count; i++)
            VisitSlot(material.Textures[i], $"{key}|{i}|{material.Textures[i].Type}", map);
    }

    /// <summary>Every file field of a texture slot: its image, the maps it is made from, its variants, its dyeable masks. Its image is keyed <paramref name="key"/> itself.</summary>
    private static void VisitSlot(TextureSlot slot, string key, Func<string, string, string> map)
    {
        slot.SourcePath          = map(key, slot.SourcePath);
        slot.AlphaSourcePath     = map($"{key}|alpha", slot.AlphaSourcePath);
        slot.MetallicSourcePath  = map($"{key}|metal", slot.MetallicSourcePath);
        slot.OcclusionSourcePath = map($"{key}|ao", slot.OcclusionSourcePath);
        slot.NormalSourcePath    = map($"{key}|normal", slot.NormalSourcePath);
        for (int i = 0; i < slot.VariantPaths.Count; i++)
            slot.VariantPaths[i] = map($"{key}|v{i}", slot.VariantPaths[i]);
        for (int i = 0; i < slot.DyeableMasks.Count; i++)
            slot.DyeableMasks[i].Path = map($"{key}|mask{i}", slot.DyeableMasks[i].Path);
    }

    /// <summary>A dyeable source with its diffuse, each model file and each mask mapped.</summary>
    private static DyeableBuildSource Mapped(DyeableBuildSource source, string key, Func<string, string, string> map)
        => source with
        {
            DiffusePath = map(key, source.DiffusePath),
            Models      = source.Models.Select((m, i) => m with { Path = map($"{key}|m{i}", m.Path) }).ToList(),
            Masks       = source.Masks?.Select((m, i) => m with { Path = map($"{key}|mask{i}", m.Path) }).ToList(),
        };

    /// <summary>Whether <paramref name="path"/> is a full path inside <paramref name="folder"/> (the mod's own file).</summary>
    public static bool IsInMod(string path, string folder)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || string.IsNullOrWhiteSpace(folder))
            return false;
        try
        {
            var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Whether any file a replacement is made from is not the mod's own: it is copied in by the next update, and the replacement let go of then.</summary>
    public static bool LinksOutside(ResourceReplacement replacement, string folder)
    {
        bool outside = !string.IsNullOrWhiteSpace(replacement.GameSource);   // a copy of a game file is the mod's own once written
        Visit(replacement.Clone(), (_, path) =>
        {
            outside |= !string.IsNullOrWhiteSpace(path) && !IsInMod(path, folder);
            return path;
        });
        return outside;
    }

    /// <summary>The keys (<see cref="WriteConflict.KeyFor"/>) of the files a replacement writes: its own, and a material's texture slots.</summary>
    public static IEnumerable<string> OutputKeys(ResourceReplacement replacement)
    {
        var option = OptionRef.Parse(replacement.Option);
        yield return WriteConflict.KeyFor(option, replacement.GamePath);
        if (replacement.Authored is not { } material)
            yield break;
        foreach (var tex in material.Textures.Where(t => !t.IsShared))
            yield return WriteConflict.KeyFor(option, ResourceNaming.SlotTexturePath(replacement.GamePath, tex));
    }

    /// <summary>
    /// After an update of the mod in <paramref name="folder"/> was written: each replacement of
    /// <paramref name="written"/> (as the update had them) made from a file outside the mod is let go
    /// of, with its ledger lines, so what it wrote stays as the mod's own file. Done for the one
    /// <paramref name="sidecar"/> still has as it was written; one changed since is written (and let
    /// go of) by the next update, and one taken out since keeps its lines, so the next update takes its
    /// file back out. Returns the keys of the files let go of.
    /// </summary>
    public static List<string> AdoptWritten(StudioProject sidecar, string folder, IEnumerable<ResourceReplacement> written)
    {
        var keys = new List<string>();
        foreach (var done in written)
        {
            if (!LinksOutside(done, folder))
                continue;
            var option = OptionRef.Parse(done.Option);
            var at = sidecar.Replacements.FindIndex(r => OptionRef.Parse(r.Option) == option && PathNormalizer.SameGamePath(r.GamePath, done.GamePath));
            if (at < 0 || !Services.Live.LiveReconciler.Same(sidecar.Replacements[at], done))
                continue;
            sidecar.Replacements.RemoveAt(at);
            keys.AddRange(sidecar.DropLedgerLines(done));
        }
        return keys;
    }

    /// <summary>
    /// After an update of a mod whose window closed before it finished: each replacement of
    /// <paramref name="written"/> made from a file outside the mod that the sidecar on disk still has
    /// as it was written is let go of, with its ledger lines. One taken back before the window closed
    /// keeps its lines, so the next update takes its file back out. The mod can't be opened again
    /// until this is done (see <c>StudioHost.OpenMod</c>), so the sidecar on disk is what the window
    /// left. A sidecar with nothing left is removed. Under <see cref="ModFiles.Gate"/>.
    /// </summary>
    public static void AdoptOnDisk(string folder, IEnumerable<ResourceReplacement> written)
    {
        lock (ModFiles.Gate)
        {
            var sidecar = StudioProjectStore.Load(folder);
            if (sidecar == null)
                return;
            // As the sidecar on disk has them: written to it and read back (a file outside the mod by its name only).
            var asOnDisk = written.Where(r => LinksOutside(r, folder)).Select(r =>
            {
                var one = new StudioProject();
                one.Replacements.Add(r.Clone());
                var stored = StudioProjectStore.DeepClone(one);
                ForSidecar(stored, folder);
                var read = StudioProjectStore.DeepClone(stored);
                FromSidecar(read, folder);
                return read.Replacements[0];
            });
            bool changed = AdoptWritten(sidecar, folder, asOnDisk).Count > 0;
            changed |= sidecar.PruneAdoptedCopies(PenumbraModMeta.Load(folder));
            if (!changed)
                return;
            if (sidecar.IsEmpty)
                StudioProjectStore.Delete(folder);
            else
                StudioProjectStore.Save(folder, sidecar);
        }
    }

    /// <summary>What opening a mod let go of in its sidecar (see <see cref="LetGoOfLocalFiles"/>).</summary>
    public readonly record struct LetGo(bool Changed, IReadOnlyList<string> NotCopied);

    /// <summary>
    /// A sidecar read as a mod is opened: what older versions kept outside the mod is let go of. The
    /// local paths an older sidecar kept in Instant Edit's config folder are read back one last time;
    /// then each replacement made from a file outside the mod goes. One that was written leaves what it
    /// wrote as the mod's own file. One never written leaves the mod as it is, and its file is named in
    /// <see cref="LetGo.NotCopied"/> to be picked again. One whose file was written but meta.json never
    /// pointed at it stays until the next update points it there.
    /// </summary>
    public static LetGo LetGoOfLocalFiles(StudioProject sidecar, string folder)
    {
        bool hadId = sidecar.LocalId != null;
        OldLocalSources.Restore(sidecar);
        sidecar.LocalId = null;

        var notCopied = new List<string>();
        bool changed = false;
        foreach (var replacement in sidecar.Replacements.Where(r => LinksOutside(r, folder)).ToList())
        {
            var outputs = OutputKeys(replacement).ToHashSet(StringComparer.Ordinal);
            var lines = sidecar.Ledger.Files.Where(f => !f.Removed && outputs.Contains(WriteConflict.KeyFor(OptionRef.Parse(f.Option), f.GamePath))).ToList();
            if (lines.Any(f => f.EntryNotPointed))
            {
                changed = true;   // written again at once, naming its file by name only
                continue;
            }
            if (lines.Count == 0)
                notCopied.Add(FirstOutside(replacement, folder));
            sidecar.Replacements.Remove(replacement);
            sidecar.DropLedgerLines(replacement);
            changed = true;
        }
        return new LetGo(changed || hadId, notCopied);
    }

    /// <summary>The name of the first file outside the mod a replacement is made from.</summary>
    private static string FirstOutside(ResourceReplacement replacement, string folder)
    {
        string? first = null;
        Visit(replacement.Clone(), (_, path) =>
        {
            if (first == null && !string.IsNullOrWhiteSpace(path) && !IsInMod(path, folder))
                first = NameOf(path);
            return path;
        });
        return first ?? Path.GetFileName(replacement.GamePath);
    }

    /// <summary>Moves the mod's own files a sidecar's replacements are made from to the same places under another folder (the mod renamed, or copied).</summary>
    public static void Rebase(StudioProject project, string from, string to)
        => Visit(project, (_, path) => IsInMod(path, from) ? Path.Combine(to, Path.GetRelativePath(from, path)) : path);

    /// <summary>Marks a path in the sidecar as relative to the mod folder, so a bare file name is never taken for one.</summary>
    private const string InModPrefix = "mod:";

    /// <summary>Takes a sidecar about to be written to the sidecar's form: the mod's own files relative to <paramref name="folder"/>, any other full path by its name only.</summary>
    public static void ForSidecar(StudioProject copy, string folder)
        => Visit(copy, (_, path) =>
            string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) ? path
            : IsInMod(path, folder) ? InModPrefix + Path.GetRelativePath(folder, path)
            : NameOf(path));

    /// <summary>Takes a sidecar just read from the sidecar's form: a path marked as the mod's own becomes its full path; anything else stays as it is.</summary>
    public static void FromSidecar(StudioProject project, string folder)
        => Visit(project, (_, path) =>
        {
            if (!path.StartsWith(InModPrefix, StringComparison.Ordinal))
                return path;
            try
            {
                var full = Path.GetFullPath(Path.Combine(folder, path[InModPrefix.Length..]));
                return IsInMod(full, folder) ? full : NameOf(full);
            }
            catch (Exception)
            {
                return NameOf(path[InModPrefix.Length..]);
            }
        });

    /// <summary>The name of a file (or folder) a path ends in.</summary>
    internal static string NameOf(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\', '/'));
        return name.Length > 0 ? name : "source";
    }
}

/// <summary>
/// Where older versions kept the local paths of a sidecar's replacements: one small file per
/// sidecar in Instant Edit's config folder, named by <see cref="StudioProject.LocalId"/>, while the
/// sidecar held each file's name only. Read once more as a mod is opened (so its files are told apart
/// from the mod's own), then deleted (see <see cref="SourceLinks.LetGoOfLocalFiles"/>).
/// </summary>
internal static class OldLocalSources
{
    public const string FolderName = "mod-sources";

    private static readonly object Sync = new();
    private static string? _root;
    private static bool _resolved;

    /// <summary>The folder the files are in, under the plugin's config folder; null while it is not known. Tests set it.</summary>
    public static string? Root
    {
        get
        {
            lock (Sync)
            {
                if (!_resolved)
                    _root = Resolve(out _resolved);
                return _root;
            }
        }
        set
        {
            lock (Sync)
            {
                _root     = value;
                _resolved = true;
            }
        }
    }

    private static string? Resolve(out bool final)
    {
        try
        {
            var dir = ConfigDirectory();
            final = dir != null;
            return dir != null ? Path.Combine(dir, FolderName) : null;
        }
        catch (Exception)
        {
            final = true;   // no Dalamud to ask (offline tools and tests)
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? ConfigDirectory() => StudioServices.PluginInterface?.ConfigDirectory.FullName;

    public static string FileFor(string root, Guid id) => Path.Combine(root, $"{id:N}.json");

    /// <summary>Puts the local paths kept for a sidecar back in place of the file names it holds. Quiet when there is nothing kept for it.</summary>
    public static void Restore(StudioProject project)
    {
        if (project.LocalId is not { } id || Root is not { } root || Read(FileFor(root, id)) is not { } file)
            return;
        SourceLinks.Visit(project, (key, path) =>
            !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path)
            && file.Sources.TryGetValue(key, out var full) && !string.IsNullOrWhiteSpace(full)
            && string.Equals(SourceLinks.NameOf(full), path, StringComparison.OrdinalIgnoreCase)
                ? full
                : path);
    }

    /// <summary>Deletes the file kept for a sidecar, once the sidecar was written without it. Quiet when there is none or it can't be deleted.</summary>
    public static void Forget(Guid id)
    {
        try
        {
            if (Root is { } root && File.Exists(FileFor(root, id)))
                File.Delete(FileFor(root, id));
        }
        catch (Exception)
        {
            // Left behind; nothing reads it again.
        }
    }

    private static LocalSourceFile? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonConvert.DeserializeObject<LocalSourceFile>(File.ReadAllText(path)) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed class LocalSourceFile
    {
        public Dictionary<string, string> Sources { get; set; } = new(StringComparer.Ordinal);
    }
}
