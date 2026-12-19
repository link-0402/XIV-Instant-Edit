using System.Buffers.Binary;
using System.Text.RegularExpressions;
using InstantEdit.Models;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.PreviewMods;

namespace InstantEdit.Services.FaceAsymmetry;

internal enum FaceCheckKind { Ready, Asymmetric, Unsupported }

/// <summary> The parts of a face Make face asymmetric can split: the skin (the main face material) and the brows and lashes (the hair materials). </summary>
[Flags]
internal enum FaceParts { None = 0, Skin = 1, Brows = 2 }

/// <summary> One face texture to widen in place: the path the game requests, in its dx11 form, and the material that reads it. </summary>
internal sealed record FaceTextureJob(string Kind, uint Sampler, string GamePath, byte[] Original, SeamImage Image, string MaterialPath);

/// <summary> The preview's files before the textures are encoded: the converted model and the textures, each at its own path. </summary>
internal sealed record FaceAsymmetryPlan(string ModelPath, byte[] Model, IReadOnlyList<FaceTextureJob> Textures, IReadOnlyList<string> Changes);

internal sealed record FaceCheck(FaceCheckKind Kind, string Reason, FaceAsymmetryPlan? Plan);

/// <summary> A face drawn: its model's game path and the file it resolved to; a null file stands for any file at that path (a preview's face). </summary>
internal sealed record FaceKey(string ModelPath, string? ActualPath);

/// <summary> A face check, the face it checked (null when that face isn't known) and the parts it looked at. </summary>
internal sealed record FaceCheckResult(FaceCheck Check, FaceKey? Face, FaceParts Parts = FaceParts.Skin);

/// <summary> Why a run, apply or discard failed, and the face it was for; null when that face isn't known. </summary>
internal sealed record FaceError(string Message, FaceKey? Face);

/// <summary>
/// Turns a captured face into the asymmetric preview's files, and decides where each lands when the
/// preview is applied. The skin part widens the UV set 1 textures of the main face material (<c>_fac_a</c>), the
/// brows part those of the face's hair materials (brows and lashes). Textures keep their paths and materials stay as they are.
/// </summary>
internal static class FaceAsymmetryPlanner
{
    public const string PreviewSourceReason = "Apply or discard the preview first.";
    public const string NoMaterialReason = "The face has no main face material.";
    public const string TooWideReason = "The face textures would be wider than 4096.";
    public const string MissingTextureReason = "A face texture could not be read.";
    public const string SharedTextureReason = "A face texture is also used by another material.";
    /// <summary> Why a part that would split the face model is refused when the check may not split it (the automatic mode). </summary>
    public const string UnsplitReason = "Press Make asymmetric to split this face first.";
    /// <summary>
    /// The record kinds of the preview's model and, in previews made before textures were widened in place, materials (see <see cref="Records"/>);
    /// textures use <see cref="TextureKind"/> and <see cref="BrowsTextureKind"/>.
    /// </summary>
    public const string ModelKind = "face model";
    public const string MaterialKind = "face material";
    public const string BrowsMaterialKind = "brows material";
    private const string HairShader = "hair.shpk";
    private const int MaxWidth = 4096;
    private static readonly Regex FaceMaterialName = new(@"^mt_c\d{4}f\d{4}(?<rest>_.+\.mtrl)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsMaterialKind(string kind) => kind is MaterialKind or BrowsMaterialKind;

    /// <summary> A widened skin texture's kind, by its sampler: "face normal texture". </summary>
    public static string TextureKind(uint sampler) => "face " + NeckSeamFixer.Label(sampler) + " texture";

    /// <summary> A widened brows texture's kind, by its sampler: "brows normal texture". </summary>
    public static string BrowsTextureKind(uint sampler) => "brows " + NeckSeamFixer.Label(sampler) + " texture";

    private static readonly uint[] TextureSamplers = [SkinMaterial.DiffuseSampler, SkinMaterial.NormalSampler, SkinMaterial.MaskSampler];

    /// <summary>
    /// What one part gives the plan: Ready with its files, Asymmetric when it needs nothing, Unsupported with why.
    /// <see cref="Note"/> is the change line of a part left alone beside one that goes ahead. <see cref="Split"/> holds the
    /// game paths of the materials whose meshes the part splits (or, on a face already split, has split).
    /// </summary>
    private sealed record Part(FaceCheckKind Kind, string Reason, string Note, IReadOnlyList<FaceMeshEdit> Edits, IReadOnlyList<string> Split,
        IReadOnlyList<FaceTextureJob> Jobs, IReadOnlyList<string> Changes)
    {
        public static readonly Part Done = new(FaceCheckKind.Asymmetric, "", "", [], [], [], []);

        public static Part Refused(string reason, string note) => new(FaceCheckKind.Unsupported, reason, note, [], [], [], []);
    }

    /// <summary>
    /// Checks each of <paramref name="parts"/> on its own. Ready, with one plan, when any of them can be split; a part
    /// that can't is then named in the plan's changes. Otherwise Unsupported with the first refused part's reason, or
    /// Asymmetric when every part already has its own sides.
    /// </summary>
    /// <param name="previewMods">Mod folders that hold previews: a face whose files come from one is refused.</param>
    /// <param name="sources">Where each captured file came from, keyed by normalized game path.</param>
    /// <param name="oneSideExtent">For a face already split: how much of a one-side texture's width the face uses (0.5 or 1),
    /// which the split model can't tell; the game's own model at that path can.</param>
    /// <param name="splitModel">False to leave the model as it is (the automatic mode): a part that would split it is refused
    /// with <see cref="UnsplitReason"/>, so only the textures of a face already split change.</param>
    public static FaceCheck Check(NeckSeamModelInput face, IReadOnlySet<string> previewMods, IReadOnlyDictionary<string, NeckSeamSource> sources,
        FaceParts parts = FaceParts.Skin, float oneSideExtent = 1f, bool splitModel = true)
    {
        IEnumerable<string> paths = [face.GamePath, .. face.Materials.SelectMany(m => m.Textures.Keys.Prepend(m.GamePath))];
        if (paths.Any(path => sources.TryGetValue(PathRules.NormalizeGamePath(path), out var source) &&
                              source.State == ResourceSourceState.LoadedMod && previewMods.Contains(source.ModDirectory)))
            return Refuse(PreviewSourceReason);

        try
        {
            var model = SkinModel.Read(face.Bytes);
            var results = new List<(Part Part, Func<string, Part> Refused)>();
            if (parts.HasFlag(FaceParts.Skin))
                results.Add((Try(() => Writable(Skin(face, model, oneSideExtent), model), SkinRefused), SkinRefused));
            if (parts.HasFlag(FaceParts.Brows))
                results.Add((Try(() => Writable(Brows(face, model), model), BrowsRefused), BrowsRefused));
            // Refused before the shared textures, so a part left unsplit doesn't count among the split materials.
            if (!splitModel)
                for (var i = 0; i < results.Count; i++)
                    if (results[i].Part.Edits.Count > 0)
                        results[i] = (results[i].Refused(UnsplitReason), results[i].Refused);
            RefuseSharedTextures(face, results);
            var ready = results.Select(r => r.Part).Where(p => p.Kind == FaceCheckKind.Ready).ToList();
            if (ready.Count == 0)
                return results.Select(r => r.Part).FirstOrDefault(p => p.Kind == FaceCheckKind.Unsupported) is { } refused
                    ? Refuse(refused.Reason)
                    : new FaceCheck(FaceCheckKind.Asymmetric, "", null);

            var edits = ready.SelectMany(p => p.Edits).ToList();
            List<string> changes = [.. ready.SelectMany(p => p.Changes)];
            var duplicated = edits.Sum(e => e.DuplicateOf.Length);
            if (duplicated > 0)
                changes.Add($"Duplicated {duplicated} centre vertices");
            changes.AddRange(results.Select(r => r.Part).Where(p => p.Kind == FaceCheckKind.Unsupported).Select(p => p.Note));
            return new FaceCheck(FaceCheckKind.Ready, "", new FaceAsymmetryPlan(PathRules.NormalizeGamePath(face.GamePath),
                edits.Count > 0 ? model.WithFaceSplit(edits) : face.Bytes,
                ready.SelectMany(p => p.Jobs).DistinctBy(j => j.GamePath, StringComparer.OrdinalIgnoreCase).ToList(), changes));
        }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            return Refuse(e.Message);
        }
    }

    /// <summary>
    /// Refuses a ready part whose textures another material of the face reads, one the plan doesn't split: widened in
    /// place, they would no longer fit that material's UVs. Refusing a part takes its materials out of the split ones, so
    /// this repeats until nothing changes.
    /// </summary>
    private static void RefuseSharedTextures(NeckSeamModelInput face, List<(Part Part, Func<string, Part> Refused)> results)
    {
        for (var changed = true; changed;)
        {
            changed = false;
            var split = results.Where(r => r.Part.Kind == FaceCheckKind.Ready).SelectMany(r => r.Part.Split)
                .Select(PathRules.NormalizeGamePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var read = face.Materials.Where(m => !split.Contains(PathRules.NormalizeGamePath(m.GamePath)))
                .SelectMany(TexturePaths).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < results.Count; i++)
            {
                var (part, refused) = results[i];
                if (part.Kind != FaceCheckKind.Ready || !part.Jobs.Any(j => read.Contains(PathRules.NormalizeGamePath(j.GamePath))))
                    continue;
                results[i] = (refused(SharedTextureReason), refused);
                changed = true;
            }
        }
    }

    /// <summary> Every texture a material names, in the form the game requests it, and those the capture read for it. </summary>
    private static IEnumerable<string> TexturePaths(NeckSeamMaterialInput input)
    {
        IEnumerable<string> named;
        try
        {
            var material = SkinMaterial.Read(input.Bytes);
            named = material.Textures.Select((texture, i) => PathRules.Dx11TexturePath(texture, material.TextureFlags[i])).ToList();
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentException or IndexOutOfRangeException)
        {
            named = [];
        }
        return named.Concat(input.Textures.Keys).Select(PathRules.NormalizeGamePath);
    }

    /// <summary> A part's result; what it can't read or write refuses the part, not the face. </summary>
    private static Part Try(Func<Part> part, Func<string, Part> refused)
    {
        try
        {
            return part();
        }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            return refused(e.Message);
        }
    }

    /// <summary> The part, once the model takes its edits: a mesh the split can't write refuses its own part only. </summary>
    private static Part Writable(Part part, SkinModel model)
    {
        if (part.Edits.Count > 0)
            _ = model.WithFaceSplit(part.Edits);
        return part;
    }

    private static Part SkinRefused(string reason) => Part.Refused(reason, "Skin left alone: " + LowerFirst(reason));

    /// <summary> A brows refusal in the brows' own words, from the reason the shared checks give for a face. </summary>
    private static Part BrowsRefused(string reason)
    {
        var (alone, note) = reason switch
        {
            FaceUvLayout.OutsideReason => ("The brows' UVs reach outside the texture.", "their UVs reach outside the texture."),
            FaceUvLayout.NotMirroredReason => ("The brows' UV map isn't mirrored at the centre, so it can't be split.", "their UV map isn't mirrored at the centre."),
            MissingTextureReason => ("A brow texture could not be read.", "a brow texture could not be read."),
            TooWideReason => ("The brow textures would be wider than 4096.", "their textures would be wider than 4096."),
            SharedTextureReason => ("A brow texture is also used by another material.", "a brow texture is also used by another material."),
            _ => (reason, LowerFirst(reason)),
        };
        return Part.Refused(alone, "Brows and lashes left alone: " + note);
    }

    private static string LowerFirst(string text) => text.Length == 0 ? text : char.ToLowerInvariant(text[0]) + text[1..];

    /// <summary> The skin: the main face material's meshes split and its textures widened, or on a face already split its one-side textures mirrored. </summary>
    private static Part Skin(NeckSeamModelInput face, SkinModel model, float oneSideExtent)
    {
        if (Main(face) is not ({ } main, { } material))
            return SkinRefused(NoMaterialReason);
        var meshes = MeshesOf(model, main.GamePath);
        var layout = FaceUvLayout.Analyze(meshes);
        if (layout.Kind == FaceLayoutKind.Asymmetric)
            return FaceUvLayout.MirrorsAtCentre(meshes) ? TexturesOnly(main, material, oneSideExtent) : Part.Done;
        if (layout.Kind == FaceLayoutKind.Unsupported)
            return SkinRefused(layout.Reason);
        var jobs = new List<FaceTextureJob>();
        if (Widen(main, material, layout.Extent, maxAspectRatio: 1, defaultIfAllEven: true, TextureKind, jobs) is { } refusal)
            return SkinRefused(refusal);
        return new Part(FaceCheckKind.Ready, "", "", layout.Edits, [main.GamePath], jobs,
            ["Face model: UVs split down the middle", .. jobs.Count > 0 ? TextureChanges("Face textures", jobs) : ["Face textures: already asymmetric"]]);
    }

    /// <summary>
    /// The brows and lashes: every hair material whose meshes are mirrored is split, at the widest extent among them
    /// (they share textures), and its textures widened. A hair material already split, or with no LOD 0 mesh, is left;
    /// one that can't be split is left with a change line, and refuses the part only when no other can be split.
    /// </summary>
    private static Part Brows(NeckSeamModelInput face, SkinModel model)
    {
        var mirrored = new List<(NeckSeamMaterialInput Input, SkinMaterial Material, IReadOnlyList<FaceMesh> Meshes, FaceLayout Layout)>();
        var refused = new List<(string GamePath, string Reason)>();
        foreach (var (input, material) in HairMaterials(face))
        {
            var meshes = MeshesOf(model, input.GamePath);
            if (!meshes.Any(m => m.Lod == 0))
                continue;
            var layout = FaceUvLayout.Analyze(meshes);
            if (layout.Kind == FaceLayoutKind.Unsupported)
                refused.Add((input.GamePath, layout.Reason));
            else if (layout.Kind == FaceLayoutKind.Mirrored)
                mirrored.Add((input, material, meshes, layout));
        }
        if (mirrored.Count == 0)
            return refused.Count > 0 ? BrowsRefused(refused[0].Reason) : Part.Done;

        var extent = mirrored.Max(m => m.Layout.Extent);
        var edits = new List<FaceMeshEdit>();
        var jobs = new List<FaceTextureJob>();
        foreach (var (input, material, meshes, layout) in mirrored)
        {
            edits.AddRange((layout.Extent == extent ? layout : FaceUvLayout.Analyze(meshes, extent)).Edits);
            if (Widen(input, material, extent, maxAspectRatio: 2, defaultIfAllEven: true, BrowsTextureKind, jobs) is { } refusal)
                return BrowsRefused(refusal);
        }
        return new Part(FaceCheckKind.Ready, "", "", edits, mirrored.Select(m => m.Input.GamePath).ToList(), jobs,
            ["Brows and lashes: UVs split down the middle", .. jobs.Count > 0 ? TextureChanges("Brow textures", jobs) : ["Brow textures: already asymmetric"], .. refused.Select(r => HairLeftAlone(r.GamePath, r.Reason))]);
    }

    /// <summary> "Brows and lashes: etc_e left alone, its UVs reach outside the texture.": a hair material that can't be split beside ones that are. </summary>
    private static string HairLeftAlone(string materialPath, string reason)
    {
        // "mt_c0801f0002_etc_e.mtrl" is the "etc_e" material.
        var name = Path.GetFileNameWithoutExtension(FileName(materialPath));
        var parts = name.Split('_');
        var why = reason switch
        {
            FaceUvLayout.OutsideReason => "its UVs reach outside the texture.",
            FaceUvLayout.NotMirroredReason => "its UV map isn't mirrored at the centre.",
            _ => LowerFirst(reason),
        };
        return $"Brows and lashes: {(parts.Length >= 2 ? parts[^2] + "_" + parts[^1] : name)} left alone, {why}";
    }

    /// <summary>
    /// Widens the material's UV set 1 textures that are still in the one-side layout at <paramref name="extent"/>,
    /// each at its own path; already-asymmetric textures are left as they are. One job per file: samplers,
    /// and materials of the same part, naming the same texture share it. The reason when a texture can't be read or would
    /// be too wide, else null.
    /// </summary>
    private static string? Widen(NeckSeamMaterialInput input, SkinMaterial material, float extent, int maxAspectRatio,
        bool defaultIfAllEven, Func<uint, string> kind, List<FaceTextureJob> jobs)
    {
        var (textures, refusal) = OneSideTextures(input, material, extent, maxAspectRatio, defaultIfAllEven);
        if (refusal is not null)
            return refusal;
        foreach (var (sampler, requested, original, image) in textures!)
        {
            if (jobs.Any(j => string.Equals(j.GamePath, requested, StringComparison.OrdinalIgnoreCase)))
                continue;
            var widened = FaceTextureMirror.Build(image, extent, sampler == SkinMaterial.NormalSampler);
            jobs.Add(new FaceTextureJob(kind(sampler), sampler, requested, original, widened, PathRules.NormalizeGamePath(input.GamePath)));
        }
        return null;
    }

    /// <summary>
    /// The skin of a face already split this tool's way: its textures still in the one-side layout (<see cref="FaceTextureLayout"/>,
    /// and no wider than tall once mirrored) are mirrored to fit it at their own paths, the model stays as it is. A texture
    /// too even to tell follows the diffuse's verdict, else the others'. Nothing to do when every texture fits already.
    /// </summary>
    private static Part TexturesOnly(NeckSeamMaterialInput main, SkinMaterial material, float extent)
    {
        var (textures, refusal) = OneSideTextures(main, material, extent, maxAspectRatio: 1, defaultIfAllEven: false);
        if (refusal is not null)
            return SkinRefused(refusal);
        var jobs = new List<FaceTextureJob>();
        foreach (var (sampler, requested, original, image) in textures!)
            jobs.Add(new FaceTextureJob(TextureKind(sampler), sampler, requested, original,
                FaceTextureMirror.Build(image, extent, sampler == SkinMaterial.NormalSampler), PathRules.NormalizeGamePath(main.GamePath)));
        if (jobs.Count == 0)
            return Part.Done;
        return new Part(FaceCheckKind.Ready, "", "", [], [main.GamePath], jobs,
            ["Face model: already split", .. TextureChanges("Face textures", jobs)]);
    }

    /// <summary>
    /// Whether the face is already split this tool's way while some of its main material's textures are still made for
    /// one side (what Make asymmetric would mirror): sampling them through the face's UVs reads the wrong places.
    /// </summary>
    /// <param name="oneSideExtent">As for <see cref="Check"/>.</param>
    public static bool TexturesStillOneSide(NeckSeamModelInput face, float oneSideExtent = 1f)
    {
        if (Main(face) is not ({ } main, { } material))
            return false;
        try
        {
            var meshes = MeshesOf(SkinModel.Read(face.Bytes), main.GamePath);
            if (FaceUvLayout.Analyze(meshes).Kind != FaceLayoutKind.Asymmetric || !FaceUvLayout.MirrorsAtCentre(meshes))
                return false;
            var (textures, refusal) = OneSideTextures(main, material, oneSideExtent, maxAspectRatio: 1, defaultIfAllEven: false);
            return refusal is null && textures is { Count: > 0 };
        }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>
    /// The material's textures in the one-side layout (<see cref="FaceTextureLayout"/>) whose widened width does not
    /// exceed <paramref name="maxAspectRatio"/> times their height and <see cref="MaxWidth"/>; a texture too even to
    /// tell follows the diffuse's verdict, else the others', else <paramref name="defaultIfAllEven"/>.
    /// </summary>
    private static (List<(uint Sampler, string Requested, byte[] Original, SeamImage Image)>? Textures, string? Refusal) OneSideTextures(
        NeckSeamMaterialInput input, SkinMaterial material, float extent, int maxAspectRatio, bool defaultIfAllEven)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var eligible = new List<(uint Sampler, string Requested, byte[] Original, SeamImage Image, bool? OneSide)>();
        foreach (var sampler in TextureSamplers)
        {
            if (!material.Samplers.TryGetValue(sampler, out var index))
                continue;
            var requested = PathRules.Dx11TexturePath(material.Textures[index], material.TextureFlags[index]);
            if (!seen.Add(requested))
                continue;
            if (!input.Textures.TryGetValue(requested, out var original) || original.Length < 10)
                return (null, MissingTextureReason);
            var width = BinaryPrimitives.ReadUInt16LittleEndian(original.AsSpan(8));
            var height = BinaryPrimitives.ReadUInt16LittleEndian(original.AsSpan(10));
            // One-side skin textures are 1:2 (or 1:1 at extent 0.5) so mirroring keeps width <= height; brows can be 1:1.
            // A texture past that ratio (e.g. a square split makeup repainted on one side) is already split.
            if (2 * width * extent > height * maxAspectRatio)
                continue;
            if (2 * width * extent > MaxWidth)
                return (null, TooWideReason);
            var image = SeamTextures.Decode(original);
            var score = FaceTextureLayout.Score(image, sampler == SkinMaterial.NormalSampler);
            eligible.Add((sampler, requested, original, image, score is { } value ? value >= FaceTextureLayout.OneSideScore : null));
        }
        var fallback = eligible.FirstOrDefault(t => t.Sampler == SkinMaterial.DiffuseSampler).OneSide
                       ?? eligible.Select(t => t.OneSide).FirstOrDefault(v => v is not null)
                       ?? defaultIfAllEven;
        return (eligible.Where(t => t.OneSide ?? fallback).Select(t => (t.Sampler, t.Requested, t.Original, t.Image)).ToList(), null);
    }

    /// <summary> The meshes of the face model that use the material at <paramref name="materialPath"/>. </summary>
    private static IReadOnlyList<FaceMesh> MeshesOf(SkinModel model, string materialPath)
    {
        // The model names its materials by file ("/mt_c0801f0001_fac_a.mtrl"), the capture by game path;
        // FFXIV's face slot overwrites race and face id digits, so a multi-face sculpt or second-clan
        // face loads mt_c0801f0002_... or mt_c1301f0101_... under a different face name in the model.
        var fileName = FileName(materialPath);
        if (model.Materials.FirstOrDefault(m => string.Equals(FileName(m), fileName, StringComparison.OrdinalIgnoreCase)) is { } exact)
            return model.MeshesOf(exact);
        if (FaceMaterialSuffix(fileName) is not { } suffix)
            return [];
        var matches = model.Materials.Where(m => string.Equals(FaceMaterialSuffix(FileName(m)), suffix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return matches.Count switch
        {
            0 => [],
            1 => model.MeshesOf(matches[0]),
            _ => matches.SelectMany(model.MeshesOf).ToList(),
        };
    }

    private static string? FaceMaterialSuffix(string fileName)
        => FaceMaterialName.Match(fileName) is { Success: true } match ? match.Groups["rest"].Value : null;

    /// <summary> The face's brows and lashes materials: those drawn with the hair shader. </summary>
    public static IReadOnlyList<NeckSeamMaterialInput> BrowsMaterials(NeckSeamModelInput face) => HairMaterials(face).Select(m => m.Input).ToList();

    private static IEnumerable<(NeckSeamMaterialInput Input, SkinMaterial Material)> HairMaterials(NeckSeamModelInput face)
    {
        foreach (var candidate in face.Materials)
        {
            SkinMaterial read;
            try
            {
                read = SkinMaterial.Read(candidate.Bytes);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            if (string.Equals(read.ShaderPackage, HairShader, StringComparison.OrdinalIgnoreCase))
                yield return (candidate, read);
        }
    }

    /// <summary> How much of a one-side texture's width the game's own face model at that path uses (0.5 or 1); 1 when it isn't mirrored. </summary>
    public static float OneSideExtent(byte[] gameModel)
    {
        var model = SkinModel.Read(gameModel);
        var name = model.Materials.FirstOrDefault(m => m.EndsWith("_fac_a.mtrl", StringComparison.OrdinalIgnoreCase));
        var layout = FaceUvLayout.Analyze(name is null ? [] : model.MeshesOf(name));
        return layout.Kind == FaceLayoutKind.Mirrored ? layout.Extent : 1f;
    }

    /// <summary> "Face textures: 1024 x 2048 to 2048 x 2048 (base, normal, mask)", one line per size. </summary>
    private static IEnumerable<string> TextureChanges(string label, IReadOnlyList<FaceTextureJob> jobs)
        => jobs.GroupBy(j => (Width: (int)BinaryPrimitives.ReadUInt16LittleEndian(j.Original.AsSpan(8)), Height: j.Image.Height, NewWidth: j.Image.Width))
            .Select(group => $"{label}: {group.Key.Width} x {group.Key.Height} to {group.Key.NewWidth} x {group.Key.Height} " +
                             $"({string.Join(", ", group.Select(j => j.Sampler == SkinMaterial.DiffuseSampler ? "base" : NeckSeamFixer.Label(j.Sampler)))})");

    /// <summary>
    /// The preview's file records (the model, then the textures), which decide where applying writes each file. A mod
    /// file is written over its source. A game-data file goes at its own path beside the model in its mod, else beside
    /// the first mod texture, else into the fix mod, so turning a mod off never mixes old and new. Applying skips a mod
    /// file the preview leaves as it was (a split face's model).
    /// </summary>
    /// <param name="encoded">The encoded textures, keyed by <see cref="FaceTextureJob.GamePath"/>.</param>
    public static List<PreviewModFile> Records(FaceAsymmetryPlan plan, IReadOnlyDictionary<string, byte[]> encoded,
        IReadOnlyDictionary<string, NeckSeamSource> sources)
    {
        var model = SourceOf(sources, plan.ModelPath);
        var textures = plan.Textures.Select(texture => (Job: texture, Source: SourceOf(sources, texture.GamePath))).ToList();
        PreviewModFile Record(string kind, string gamePath, byte[] bytes, PreviewSource source, bool newFile) => new()
        {
            Kind = kind, GamePath = gamePath, PreviewRelativePath = "Files/" + gamePath, PreviewSha256 = PreviewSource.Hash(bytes), Source = source, NewFile = newFile,
        };

        // Where game-data files join the mod files: the model's mod, else the first mod texture's; null when all is game data.
        var home = model.IsModFile ? model : textures.Select(t => t.Source).FirstOrDefault(source => source.IsModFile);
        PreviewModFile Placed(string kind, string gamePath, byte[] bytes, NeckSeamSource source)
            => source.IsModFile || home is null ? Record(kind, gamePath, bytes, source, false) : Record(kind, gamePath, bytes, home, true);

        var records = new List<PreviewModFile> { Placed(ModelKind, plan.ModelPath, plan.Model, model) };
        foreach (var (texture, source) in textures)
        {
            if (!encoded.TryGetValue(texture.GamePath, out var bytes))
                throw new InvalidDataException($"The {texture.Kind} was not encoded.");
            records.Add(Placed(texture.Kind, texture.GamePath, bytes, source));
        }
        return records;
    }

    /// <summary> What applying leaves for the user to know: a file written in another mod than the model's now depends on it. </summary>
    /// <param name="files">Where the preview's other files land.</param>
    public static IReadOnlyList<string> Warnings(PreviewSource model, IEnumerable<PreviewSource> files)
    {
        if (!model.IsModFile)
            return [];
        return files.Where(file => file.IsModFile && !string.Equals(model.ModDirectory, file.ModDirectory, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(file => file.ModDirectory, StringComparer.OrdinalIgnoreCase)
            .Select(file => $"{file.ModName} now needs {model.ModName}'s face model.").ToList();
    }

    /// <summary> The face's main material, the one <see cref="Check"/> changes: the first <c>_fac_a</c> material that reads as face skin. </summary>
    public static NeckSeamMaterialInput? MainMaterial(NeckSeamModelInput face) => Main(face)?.Input;

    private static (NeckSeamMaterialInput Input, SkinMaterial Material)? Main(NeckSeamModelInput face)
    {
        foreach (var candidate in face.Materials)
        {
            if (!PathRules.NormalizeGamePath(candidate.GamePath).EndsWith("_fac_a.mtrl", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var read = SkinMaterial.Read(candidate.Bytes);
                if (read.IsFaceSkin)
                    return (candidate, read);
            }
            catch (InvalidDataException) { }
        }
        return null;
    }

    /// <summary>
    /// What writing the face leaves for the user to know in one source mod, from its mappings: a drawn file
    /// the mod also maps to other game paths ("Face Mod: c0801f0002_fac.mdl is also used for other faces.").
    /// </summary>
    /// <param name="drawn">The face model's and its widened textures' game paths, each with the mod-relative file the face draws
    /// from this mod, or null when it comes from elsewhere.</param>
    public static IReadOnlyList<string> OptionWarnings(string modName, IReadOnlyList<(string GamePath, string? RelativePath)> drawn,
        ModMetadata.ModMappings mappings)
    {
        var lines = new List<string>();
        foreach (var relativePath in drawn.Select(d => d.RelativePath).OfType<string>()
                     .DistinctBy(ModMetadata.NormalizeCanonicalGamePath, StringComparer.OrdinalIgnoreCase))
            if (ModMetadata.ModPathKeys(relativePath).Any(key => mappings.GamePaths.TryGetValue(key, out var mapped) && mapped is null))
                lines.Add($"{modName}: {FileName(relativePath)} is also used for other faces.");
        return lines;
    }

    /// <summary> The face model in a character's resource tree, or null. </summary>
    public static ResourceNode? FaceNode(IReadOnlyList<ResourceNode> roots)
    {
        foreach (var node in roots)
        {
            if (node.GamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) && NeckSeamAnalyzer.IsFaceModel(node.GamePath))
                return node;
            if (FaceNode(node.Children) is { } child)
                return child;
        }
        return null;
    }

    private static FaceCheck Refuse(string reason) => new(FaceCheckKind.Unsupported, reason, null);

    private static string FileName(string path)
    {
        var normalized = PathRules.NormalizeGamePath(path);
        return normalized[(normalized.LastIndexOf('/') + 1)..];
    }

    private static NeckSeamSource SourceOf(IReadOnlyDictionary<string, NeckSeamSource> sources, string gamePath)
        => sources.TryGetValue(PathRules.NormalizeGamePath(gamePath), out var source)
            ? source
            : throw new InvalidDataException($"The source of {gamePath} is unknown. Check the face again.");
}
