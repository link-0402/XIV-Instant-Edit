using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InstantEdit.Services;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Ui;
using StudioResourceKind = InstantEdit.Studio.Models.Resources.ResourceKind;
using TextureRole = InstantEdit.Ui.TextureRole;

namespace InstantEdit.Studio.Services.CleanUp;

internal enum TextureFormatChoice
{
    /// <summary>BC5 for index maps, BC7 for the rest; a texture of one colour may become 16 × 16.</summary>
    Auto,

    /// <summary>The format it has (only resized).</summary>
    Keep,
    Bc1,
    Bc3,
    Bc4,
    Bc5,
    Bc7,
}

/// <summary>
/// One texture file of the mod, with every material use the mod's materials give it. <paramref name="Length"/> and
/// <paramref name="LastWriteUtc"/> are the file's when it was listed: one that differs later is left alone.
/// </summary>
internal sealed record TextureCandidate(string RelPath, string DiskPath, TexInfo Info, long Length, DateTime LastWriteUtc, IReadOnlyList<TextureUse> Uses,
    bool Selectable, bool Preselected, string? Note, IReadOnlyList<string> GamePaths)
{
    /// <summary>Why the file couldn't be read, in a word or two (<see cref="Note"/> has the sentence), or null. <see cref="Info"/> is empty then.</summary>
    public string? Unreadable { get; init; }
}

/// <param name="MaxSide">The longest side to halve the texture to; <see cref="int.MaxValue"/> keeps its size.</param>
internal sealed record TextureJob(TextureCandidate Candidate, TextureFormatChoice Format, int MaxSide);

internal sealed record CleanUpResult(int Changed, int Kept, IReadOnlyList<string> Problems, int Pending, long BytesSaved)
{
    /// <summary>The files changed, but the backup list couldn't be saved (<see cref="ModBackupStore.NotSaved"/>).</summary>
    public bool Unrecorded { get; set; }

    /// <summary>It was stopped before the last file; what it counts is done and stays.</summary>
    public bool Cancelled { get; init; }

    /// <summary>The files changed, but Penumbra didn't read the mod again.</summary>
    public bool NotReloaded { get; init; }
}

/// <summary>
/// A mod's textures, resized and compressed: what can be changed and what starts ticked, and the
/// changes themselves, each original backed up and every result checked before it replaces the file.
/// Mod Optimizer's texture tools, on Instant Edit's encode-and-check (<see cref="VerifiedEncode"/>).
/// Dalamud-free; Penumbra comes in through <see cref="TexConvert"/> and <see cref="IModReloader"/>.
/// </summary>
internal static class TextureCleanUp
{
    /// <summary>The smallest side at which a texture starts ticked.</summary>
    public const int PreselectSide = 4096;

    /// <summary>Why a texture can't be picked, or null when it can.</summary>
    public static string? WhyNotSelectable(TexInfo info)
    {
        if (!info.Is2D)
            return "Only 2D textures can be changed, not arrays, cubes or volumes.";
        if (info.Format == TextureCost.Bc6H || ((info.Format >> 12) & 0xF) == 2)
            return "HDR and floating-point textures can't be changed.";
        if (TextureCost.BitsPerPixel(info.Format) is null)
            return $"Its format ({TextureCost.FormatName(info.Format)}) is unknown.";
        if (Math.Max(info.Width, info.Height) > TextureFiles.MaxDimension)
            return "Larger than the maximum texture size.";
        return null;
    }

    /// <summary>Why a texture can't be given a format (keeping one the encoder can't write), or null when it can.</summary>
    public static string? WhyNotFormat(TexInfo info, TextureFormatChoice format)
    {
        if (format != TextureFormatChoice.Keep)
            return null;
        try
        {
            TextureFiles.OutputType(info.Format);
            return null;
        }
        catch (NotSupportedException)
        {
            return $"Its format ({TextureCost.FormatName(info.Format)}) can't be rewritten. Pick Auto or a BC format.";
        }
    }

    /// <summary>Whether a job keeps the texture's format and its size, which leaves nothing to do.</summary>
    public static bool ChangesNothing(TextureJob job)
        => job.Format == TextureFormatChoice.Keep && job.MaxSide >= Math.Max(job.Candidate.Info.Width, job.Candidate.Info.Height);

    /// <summary>The size a job gives its texture.</summary>
    public static (int Width, int Height) PlannedSize(TextureJob job)
        => VerifiedEncode.Restricted(job.Candidate.Info.Width, job.Candidate.Info.Height, Math.Max(VerifiedEncode.MinSide, job.MaxSide));

    /// <summary>About how large a job leaves its file. Auto may make it smaller still (a texture of one colour), and the check may refuse the result.</summary>
    public static long EstimatedBytes(TextureJob job)
    {
        var info = job.Candidate.Info;
        var (width, height) = PlannedSize(job);
        if (job.Format == TextureFormatChoice.Auto && width == info.Width && height == info.Height && !CompressionCapture.Compressible(info))
            return job.Candidate.Length;   // Auto leaves it as it is
        var auto = job.Candidate.Uses.Count > 0 && job.Candidate.Uses.All(use => use.Role == TextureRole.Index) ? TextureCost.Bc5 : TextureCost.Bc7;
        return TextureCost.HeaderSize + TextureCost.Vram(TargetOf(job) ?? auto, width, height, info.Mips > 1 ? TextureFiles.FullMipCount(width, height) : 1);
    }

    /// <summary>The TEX format a job asks for, or null for Auto.</summary>
    private static uint? TargetOf(TextureJob job) => job.Format switch
    {
        TextureFormatChoice.Keep => job.Candidate.Info.Format,
        TextureFormatChoice.Bc1  => TextureCost.Bc1,
        TextureFormatChoice.Bc3  => TextureCost.Bc3,
        TextureFormatChoice.Bc4  => TextureCost.Bc4,
        TextureFormatChoice.Bc5  => TextureCost.Bc5,
        TextureFormatChoice.Bc7  => TextureCost.Bc7,
        _                        => null,
    };

    /// <summary>
    /// The mod's textures in a resource graph, each file once, with the uses its materials give it. One that can't be
    /// read is listed with the reason, and can't be picked.
    /// </summary>
    public static IReadOnlyList<TextureCandidate> Scan(ResourceGraph graph, Func<ResourceNode, byte[]?> readFile, CancellationToken token = default)
    {
        var materials = new Dictionary<string, SkinMaterial?>(StringComparer.OrdinalIgnoreCase);
        SkinMaterial? Material(ResourceNode node)
        {
            if (materials.TryGetValue(node.Id, out var known))
                return known;
            SkinMaterial? material = null;
            try
            {
                if (readFile(node) is { } bytes)
                    material = SkinMaterial.Read(bytes);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or IndexOutOfRangeException or EndOfStreamException) { }
            return materials[node.Id] = material;
        }

        var result = new List<TextureCandidate>();
        foreach (var group in graph.Nodes.Values
                     .Where(n => n.Kind == StudioResourceKind.Texture && n.Origin == OriginKind.ModFile && n.DiskPath.Length > 0)
                     .GroupBy(n => n.DiskPath, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var first = group.First();
            if (ReadInfo(first.DiskPath) is not { } file)
                continue;
            var info = file.Info;
            var uses = new List<TextureUse>();
            foreach (var node in group)
            {
                var parents = graph.ParentsOf(node).Where(p => p.Kind == StudioResourceKind.Material).ToArray();
                var fallback = () => TextureRoleClassifier.Classify(InstantEdit.Ui.ResourceKinds.Texture, null, node.GamePath, node.DiskPath);
                // No material of the mod reads it: checked as its path says, with any opacity both cut out and blended.
                if (parents.Length == 0)
                    foreach (var use in AutoCompression.UsesFor(node.GamePath, node.DiskPath))
                        if (!uses.Contains(use))
                            uses.Add(use);
                foreach (var parent in parents)
                    foreach (var use in CompressionCapture.UsesIn(Material(parent), parent.GamePath, node.GamePath, fallback))
                        if (!uses.Contains(use))
                            uses.Add(use);
            }

            var why = file.Problem ?? WhyNotSelectable(info);
            var normal = uses.Any(u => u.Role == TextureRole.Normal);
            var index = uses.Any(u => u.Role == TextureRole.Index);
            var note = why
                ?? (normal ? "Normal map: compressing it can change cut-outs, so it starts unticked."
                : index ? "Index map, so it starts unticked."
                : info.IsBlockCompressed ? "Already compressed, so it starts unticked."
                : Math.Max(info.Width, info.Height) < PreselectSide ? $"Smaller than {PreselectSide}, so it starts unticked."
                : null);
            var preselected = why is null && !normal && !index && TextureCost.IsCompressibleColour(info.Format) && Math.Max(info.Width, info.Height) >= PreselectSide;
            result.Add(new TextureCandidate(first.RelPath.Replace('\\', '/'), first.DiskPath, info, file.Length, file.LastWriteUtc, uses, why is null, preselected, note,
                group.Select(n => n.GamePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()) { Unreadable = file.Unreadable });
        }
        return result.OrderBy(c => c.RelPath, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>A texture file's header, or why it can't be read (in short, and as a sentence); null for a file that is gone.</summary>
    private static (TexInfo Info, long Length, DateTime LastWriteUtc, string? Unreadable, string? Problem)? ReadInfo(string path)
    {
        long length = 0;
        DateTime written = default;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                return null;
            (length, written) = (file.Length, file.LastWriteTimeUtc);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[TextureCost.HeaderSize];
            return stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && TextureCost.Read(head) is { } info
                ? (info, length, written, null, null)
                : (default, length, written, "Broken", "Not a readable game texture.");
        }
        catch (Exception ex) when (FileRetry.IsLock(ex))
        {
            return (default, length, written, "In use", "Another program has it open. Look again later.");
        }
        catch (IOException ex)
        {
            return (default, length, written, "Unreadable", $"Could not be read: {ex.Message}");
        }
    }

    /// <summary>
    /// Resizes and compresses the given textures, one after another: each original is backed up, the
    /// result checked, and only a passing result replaces the file. Cancelling keeps what is done, and
    /// the result says how much that is. Penumbra reads the mod again once at the end.
    /// </summary>
    public static async Task<CleanUpResult> ApplyAsync(ModProject project, IReadOnlyList<TextureJob> jobs, TexConvert convert, ModBackupStore backups,
        string cacheRoot, IModReloader penumbra, StudioSettings settings, IProgress<CheckProgress>? progress, CancellationToken token)
    {
        var folder = project.FolderPath;
        await PendingCleanup.RetryAsync(settings, _ => false, token, folder).ConfigureAwait(false);
        int changed = 0, kept = 0;
        long saved = 0;
        bool unrecorded = false, cancelled = false, reloaded = true;
        var problems = new List<string>();
        using var operation = backups.Begin(folder, ModBackupStore.IdOf(folder), "Textures", cacheRoot);
        var work = Path.Combine(Path.GetTempPath(), "InstantEdit", "texture-cleanup", Guid.NewGuid().ToString("N"));
        try
        {
            for (var i = 0; i < jobs.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var job = jobs[i];
                var relPath = job.Candidate.RelPath;
                var name = Path.GetFileName(relPath);
                progress?.Report(new CheckProgress($"Encoding {name}", i, jobs.Count));
                var info = job.Candidate.Info;
                var maxSide = job.MaxSide < Math.Max(info.Width, info.Height) ? job.MaxSide : (int?)null;
                if (ChangesNothing(job))
                {
                    problems.Add($"{name}: left unchanged — pick a size or a format.");
                    continue;
                }

                string full;
                byte[] original;
                try
                {
                    full = ModPaths.Resolve(folder, relPath);
                    original = await File.ReadAllBytesAsync(full, token).ConfigureAwait(false);
                    if (original.LongLength != job.Candidate.Length || File.GetLastWriteTimeUtc(full) != job.Candidate.LastWriteUtc || TextureCost.Read(original) != info)
                    {
                        problems.Add($"{name}: left unchanged — the file changed since the list was made. Check again.");
                        continue;
                    }
                    operation.Keep(relPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    problems.Add($"{name}: left unchanged — couldn't back it up ({ex.Message}).");
                    continue;
                }

                var jobWork = Path.Combine(work, i.ToString());
                Directory.CreateDirectory(jobWork);
                VerifiedEncodeResult result;
                try
                {
                    result = await VerifiedEncode.RunAsync(new VerifiedEncodeRequest(TextureFiles.NormalizeMipOffsets(original), info, job.Candidate.Uses, TargetOf(job),
                        maxSide, AllowSingleColor: job.Format == TextureFormatChoice.Auto), convert, jobWork, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    operation.Forget(relPath);
                    throw;
                }
                catch (Exception ex)
                {
                    operation.Forget(relPath);
                    problems.Add($"{name}: left unchanged — Penumbra couldn't encode it ({ex.Message}).");
                    continue;
                }

                if (result.Outcome != VerifiedEncodeOutcome.Encoded)
                {
                    operation.Forget(relPath);
                    if (result.Outcome == VerifiedEncodeOutcome.FailedCheck)
                    {
                        kept++;
                        problems.Add($"{name}: left unchanged — {result.Check!.Problem}.");
                    }
                    else
                    {
                        problems.Add($"{name}: left unchanged — {(info.IsBlockCompressed ? "already compressed" : "Auto can't compress it")}. Pick a size or a format.");
                    }
                    continue;
                }

                var encoded = result.Encoded!;
                try
                {
                    lock (ModFiles.Gate)
                    {
                        var temp = full + ".instant-edit-tmp";
                        try
                        {
                            File.WriteAllBytes(temp, encoded);
                            File.Move(temp, full, overwrite: true);
                        }
                        catch
                        {
                            try { File.Delete(temp); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                            throw;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    operation.Forget(relPath);
                    problems.Add($"{name}: left unchanged — couldn't write it ({ex.Message}).");
                    continue;
                }
                operation.Wrote(relPath, TextureFiles.Hash(encoded));
                changed++;
                saved += original.LongLength - encoded.LongLength;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            cancelled = true;
        }
        finally
        {
            try
            {
                operation.Entry.Label = changed == 1 ? "Changed 1 texture" : $"Changed {changed} textures";
                unrecorded = operation.CommitDone() is not null;   // a texture another program opened just now must not lose the others their backup
            }
            finally
            {
                if (changed > 0)
                    reloaded = penumbra.Reload(project.FolderName);
                try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return new CleanUpResult(changed, kept, problems, 0, saved) { Unrecorded = unrecorded, Cancelled = cancelled, NotReloaded = !reloaded };
    }
}
