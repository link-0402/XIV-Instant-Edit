using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Painter;
using InstantEdit.Services.Previews;
using InstantEdit.Services.TextureEditor;
using InstantEdit.Studio.Services;

namespace InstantEdit.Ui.TextureEditing;

/// <summary>
/// The "Only paint on" masks. Their sources come from the On Screen row the editor was opened from: the texture's
/// material (its colour table and index map) and the model that draws it (its LOD-0 triangles for this material,
/// without the submeshes the character hides). Both are read once per open on a worker; the masks themselves are made
/// at the texture's size on a worker whenever their settings change, and painting waits for them.
/// </summary>
internal sealed partial class TextureEditorWindow
{
    private sealed record ModelInput(string GamePath, string File, bool Vanilla, IReadOnlyList<string> Materials);

    // Models: every model on the character that draws the material (body skin sits under the top, hands, legs and feet).
    // TextureGamePath: the edited texture's, which the material's normal slot is compared with.
    private sealed record MaskInputs(string MaterialGamePath, string MaterialFile, IReadOnlyList<(string GamePath, string File)> Textures,
        IReadOnlyList<ModelInput> Models, int ObjectIndex, long Address, string TextureGamePath);

    // RowColours: the 32 rows' base colours, for the row swatches; null without a rows mask.
    // Normal: whether the material uses the texture as its normal map; null when the material couldn't be read.
    // Mirror: how the meshes lay out their sides, for the overlays.
    private sealed record MaskSources(int Generation, DecodedTexture? Index, Vector3[]? RowColours, IReadOnlyList<(Vector2[] Uvs, int[] Indices)> Meshes,
        bool? Normal, MirrorLayoutKind Mirror);

    private sealed record BuiltMask(int Generation, string Key, byte[]? Weights);

    private readonly PainterLiveReader live;
    private Task<MaskSources>? maskSourcesTask;
    private MaskSources? maskSources;
    // False when the editor was opened without an On Screen row: no masks or UV lines.
    private bool maskInputsKnown;
    private bool rowsMaskOn;
    private bool uvMaskOn;
    private readonly SortedSet<int> maskRows = [];
    private Task<BuiltMask>? maskBuild;
    private string maskBuiltFor = MaskKeyOff;
    private string? maskBuildKey;
    // The settings whose mask failed to build; painting stays off for them.
    private string? maskFailedFor;
    private bool MaskFailed => maskFailedFor != null && maskFailedFor == MaskKey();
    // The weights strokes and fills use; null paints everywhere.
    private byte[]? paintMask;

    private const string MaskKeyOff = "off";

    private bool RowsMaskAvailable => maskSources?.Index != null;
    private bool UvMaskAvailable => maskSources is { Meshes.Count: > 0 };

    /// <summary> Painting waits while the mask it should use is still being read or made. </summary>
    private bool MaskPending => (rowsMaskOn || uvMaskOn) && (maskSourcesTask != null || maskBuild != null) || MaskKey() != maskBuiltFor;

    private string MaskKey()
    {
        var rows = rowsMaskOn && RowsMaskAvailable;
        var uvs = uvMaskOn && UvMaskAvailable;
        return !rows && !uvs ? MaskKeyOff : $"{(rows ? string.Join(',', maskRows) : "-")}|{uvs}";
    }

    /// <summary> What the masks need from the On Screen tree, read on the framework thread; null without a row or an actor. </summary>
    private static MaskInputs? MaskInputsFor(ResourceView? texture, ActorView actor)
    {
        if (texture is null || actor.Entity is not { } entity || ResourceViews.ParentMaterial(actor, texture) is not { } material)
            return null;
        var materialPath = PainterVisibility.NormalizePath(material.GamePath);
        var models = actor.RootsByModel.Concat(actor.Roots).SelectMany(root => root.Flattened)
            .Where(node => node.IsModel && node.Children.Any(child =>
                (child.Kinds & ResourceKinds.Material) != 0 && PainterVisibility.NormalizePath(child.GamePath) == materialPath))
            .GroupBy(node => (PainterVisibility.NormalizePath(node.GamePath), node.ActualPath))
            .Select(group => group.First())
            .Select(model => new ModelInput(model.GamePath, model.ActualPath, model.SourceState == ResourceSourceState.GameData,
                model.Children.Where(child => (child.Kinds & ResourceKinds.Material) != 0).Select(child => child.GamePath).ToList()))
            .ToList();
        var textures = material.Children.Where(child => (child.Kinds & ResourceKinds.Texture) != 0).Select(child => (child.GamePath, child.ActualPath)).ToList();
        return new MaskInputs(material.GamePath, material.ActualPath, textures, models, entity.ObjectIndex, entity.Address.ToInt64(), texture.GamePath);
    }

    /// <summary>
    /// Reads the index map, the model's triangles for this material and how they lay out the texture's sides on a worker, and
    /// whether the material uses the texture as its normal map. Framework thread.
    /// </summary>
    private void LoadMaskSources(MaskInputs? inputs)
    {
        maskInputsKnown = inputs != null;
        if (inputs is null)
            return;
        var loading = generation;
        maskSourcesTask = Task.Run(async () =>
        {
            (DecodedTexture? Texture, Vector3[]? Colours, bool? Normal) index = default;
            try
            {
                index = await ReadIndexAsync(inputs).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                log.Warning(error, "The Texture Editor could not read the material's index map; the rows mask is off.");
            }
            IReadOnlyList<(Vector3[] Positions, Vector2[] Uvs, int[] Indices)> meshes = [];
            try
            {
                meshes = await ReadMeshesAsync(inputs).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                log.Warning(error, "The Texture Editor could not read the model's UVs; the UV mask and UV lines are off.");
            }
            return new MaskSources(loading, index.Texture, index.Texture is null ? null : index.Colours, meshes.Select(mesh => (mesh.Uvs, mesh.Indices)).ToList(),
                index.Normal, MirrorLayout.Detect(meshes));
        });
    }

    /// <summary>
    /// The material's Dawntrail index map at full size, read from the file the character loads, and its rows' base colours;
    /// nulls without one. Normal: whether the material's normal slot holds the edited texture; null when the material can't be read.
    /// </summary>
    private async Task<(DecodedTexture? Texture, Vector3[]? Colours, bool? Normal)> ReadIndexAsync(MaskInputs inputs)
    {
        if (await ReadResourceAsync(inputs.MaterialGamePath, inputs.MaterialFile).ConfigureAwait(false) is not { } bytes)
            return default;
        var material = MaterialDocument.From(MtrlReader.Read(bytes));
        var normalSlot = material.Slots.FirstOrDefault(s => s.SamplerId == MaterialDocument.NormalSampler && s.Path.Length > 0);
        var normal = normalSlot != null && TextureKey(normalSlot.Path) == TextureKey(inputs.TextureGamePath);
        var slot = material.Slots.FirstOrDefault(s => s.SamplerId == LegacyConversion.IndexSampler && s.Path.Length > 0);
        var row = slot is null ? default : inputs.Textures.FirstOrDefault(t => TextureKey(t.GamePath) == TextureKey(slot.Path));
        if (!PaintMaskSource.RowsAvailable(material.Table?.Kind ?? ColorTableKind.None, row.GamePath != null))
            return (null, null, normal);
        var colours = material.Table!.Rows.Select(r => r.Diffuse).ToArray();
        return await ReadResourceAsync(row.GamePath!, row.File).ConfigureAwait(false) is { } tex
            ? (TextureDecoder.Decode(tex, int.MaxValue), colours, normal)
            : (null, null, normal);
    }

    /// <summary> The LOD-0 triangles for this material that the character draws, from every model that uses it, with their positions. </summary>
    private async Task<IReadOnlyList<(Vector3[] Positions, Vector2[] Uvs, int[] Indices)>> ReadMeshesAsync(MaskInputs inputs)
    {
        if (inputs.Models.Count == 0)
            return [];
        var character = await live.ReadAsync(inputs.ObjectIndex, inputs.Address).ConfigureAwait(false);
        var meshes = new List<(Vector3[] Positions, Vector2[] Uvs, int[] Indices)>();
        foreach (var model in inputs.Models)
        {
            if (await ReadResourceAsync(model.GamePath, model.File).ConfigureAwait(false) is not { } bytes)
                continue;
            var mesh = ModelMeshReader.Read(bytes);
            var masks = character?.MasksFor(new PainterModelRef(model.GamePath, model.Vanilla ? model.GamePath : model.File, model.Vanilla));
            meshes.AddRange(PaintMaskSource.PositionedMeshesFor(mesh, model.GamePath, model.Materials, inputs.MaterialGamePath, masks is { Count: > 0 } ? masks : null));
        }
        return meshes;
    }

    /// <summary> A mod file from disk, a game file from the game data. </summary>
    private async Task<byte[]?> ReadResourceAsync(string gamePath, string file)
    {
        if (Path.IsPathRooted(file))
            return await File.ReadAllBytesAsync(file).ConfigureAwait(false);
        var path = file.Length > 0 ? file : gamePath;
        return (await data.GetFileAsync<Lumina.Data.FileResource>(path, CancellationToken.None).ConfigureAwait(false))?.Data;
    }

    /// <summary> A texture path to compare by: normalised, without the DX11 "--" file-name prefix. </summary>
    private static string TextureKey(string path)
    {
        var normal = PainterVisibility.NormalizePath(path);
        var slash = normal.LastIndexOf('/');
        var name = normal[(slash + 1)..];
        return normal[..(slash + 1)] + (name.StartsWith("--", StringComparison.Ordinal) ? name[2..] : name);
    }

    /// <summary> Every frame: takes read sources and made masks, and starts making the mask the settings ask for. </summary>
    private void PumpMasks(TextureEditorDocument doc)
    {
        if (maskSourcesTask is { IsCompleted: true } read)
        {
            maskSourcesTask = null;
            if (read.IsCompletedSuccessfully && read.Result.Generation == generation)
            {
                maskSources = read.Result;
                if (read.Result.Mirror != MirrorLayoutKind.Unknown)
                    mirrorLayout = read.Result.Mirror;
                if (read.Result.Normal is { } normal)
                    textureIsNormal = normal;
                // Overlays already on the stack show the verdicts at once; not an undo step.
                if (SyncOverlays(doc))
                {
                    doc.Touch();
                    schedule.Changed(Environment.TickCount64);
                    RecomposePreview();
                }
            }
        }
        if (maskBuild is { IsCompleted: true } built)
        {
            maskBuild = null;
            if (!built.IsCompletedSuccessfully)
            {
                log.Warning(built.Exception?.GetBaseException()!, "The Texture Editor could not make its paint mask.");
                // Not tried again until the settings change.
                maskFailedFor = maskBuildKey;
            }
            else if (built.Result.Generation == generation)
            {
                paintMask = built.Result.Weights;
                maskBuiltFor = built.Result.Key;
            }
        }
        var key = MaskKey();
        if (maskSourcesTask != null || maskBuild != null || key == maskBuiltFor || key == maskFailedFor)
            return;
        if (key == MaskKeyOff)
        {
            paintMask = null;
            maskBuiltFor = key;
            return;
        }
        var (width, height) = (doc.Original.Width, doc.Original.Height);
        var index = rowsMaskOn ? maskSources?.Index : null;
        var meshes = uvMaskOn ? maskSources?.Meshes : null;
        var rows = maskRows.ToArray();
        var building = generation;
        maskBuildKey = key;
        maskBuild = Task.Run(() => new BuiltMask(building, key, PaintMask.Combine(
            index is null ? null : PaintMask.Rows(index, rows, width, height),
            meshes is { Count: > 0 } ? PaintMask.Uvs(meshes, width, height) : null)));
    }

    /// <summary> Forgets the masks and their sources. </summary>
    private void DropMasks()
    {
        maskSourcesTask = null;
        maskSources = null;
        maskInputsKnown = false;
        maskBuild = null;
        maskBuiltFor = MaskKeyOff;
        maskBuildKey = null;
        maskFailedFor = null;
        paintMask = null;
        rowsMaskOn = false;
        uvMaskOn = false;
        maskRows.Clear();
    }
}
