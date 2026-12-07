using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.PenumbraMods;
using Penumbra.Api.Helpers;

namespace InstantEdit.Services.Physics;

/// <summary>
/// The bones the game's physics moves on a character: every bone a chain of its loaded <c>.phyb</c> files names. A sway layer
/// leaves them out of what it adds, as the game would move them again.
/// </summary>
internal static class PhysicsDrivenBones
{
    /// <summary>Every bone a node of a chain of <paramref name="files"/> names, nodes without a bone left out.</summary>
    public static ImmutableHashSet<string> From(IEnumerable<PhybFile> files) =>
        files.SelectMany(file => file.Simulators).SelectMany(simulator => simulator.Chains).SelectMany(chain => chain.Nodes)
            .Select(node => node.Bone.Text).Where(bone => bone.Length > 0).ToImmutableHashSet(StringComparer.Ordinal);

    /// <summary> <see cref="From"/> over files' bytes; a file that isn't a physics file only leaves its own bones out. </summary>
    internal static ImmutableHashSet<string> FromBytes(IEnumerable<(string Game, byte[] Bytes)> files, Action<string, Exception> skipped)
    {
        var parsed = new List<PhybFile>();
        foreach (var (game, bytes) in files)
        {
            try { parsed.Add(PhybFile.Parse(bytes)); }
            catch (Exception e) when (e is InvalidDataException or ArgumentException) { skipped(game, e); }
        }
        return From(parsed);
    }

    /// <summary>
    /// The physics bones of the character at object index <paramref name="actor"/>: the <c>.phyb</c> files Penumbra's resource
    /// tree lists for it, read as its collection loads them. Null when they can't be known (no Penumbra, no tree); a file that
    /// can't be read is left out. This never throws but for cancellation. The tree is asked for on the framework thread, the files read off it.
    /// </summary>
    public static async Task<ImmutableHashSet<string>?> ReadAsync(PenumbraIpc penumbra, IDataManager data, IFramework framework, IPluginLog log,
        ushort actor, CancellationToken token)
    {
        try
        {
            var trees = await framework.RunOnFrameworkThread(() => penumbra.GetResourceTrees([actor], withUiData: false)).ConfigureAwait(false);
            if (trees is not [{ } tree])
                return null;
            var paths = Walk(tree.Nodes)
                .Where(node => (node.GamePath ?? node.ActualPath)?.EndsWith(".phyb", StringComparison.OrdinalIgnoreCase) == true)
                .Select(node => (Game: node.GamePath ?? "", Actual: Source(node.GamePath, node.ActualPath)))
                .Where(path => path.Actual.Length > 0).Distinct().ToArray();
            var files = new List<(string Game, byte[] Bytes)>();
            foreach (var (game, actual) in paths)
            {
                token.ThrowIfCancellationRequested();
                var bytes = await Task.Run(() => Read(data, actual), token).ConfigureAwait(false);
                // One unreadable file only leaves its own bones out, so the others are still greyed.
                if (bytes == null)
                {
                    log.Debug($"The physics file {game} could not be read for sway layers.");
                    continue;
                }
                files.Add((game, bytes));
            }
            return FromBytes(files, (game, e) => log.Debug(e, $"The physics file {game} could not be read for sway layers."));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            log.Debug(e, "The character's physics bones could not be read for sway layers.");
            return null;
        }
    }

    /// <summary>
    /// The path to read a tree node's file from: a mod's file on disk as the tree has it, else its game path with forward slashes.
    /// For a file no mod replaces Penumbra's actual path is the game path with backslashes, which a game path check refuses.
    /// </summary>
    public static string Source(string? gamePath, string? actualPath) =>
        !string.IsNullOrEmpty(actualPath) && Path.IsPathFullyQualified(actualPath) ? actualPath
            : (string.IsNullOrEmpty(gamePath) ? actualPath ?? "" : gamePath).Replace('\\', '/');

    /// <summary>A loaded file's bytes: a mod's file on disk, else the game's own; null when it isn't there or is too large.</summary>
    private static byte[]? Read(IDataManager data, string actual)
    {
        if (Path.IsPathFullyQualified(actual))
        {
            TextureFiles.EnsureLocalPath(actual);
            var info = new FileInfo(actual);
            return info.Exists && info.Length is > 0 and <= PhybFile.MaxFileBytes ? File.ReadAllBytes(info.FullName) : null;
        }
        return AnimationDependencies.SafeGamePath(actual) ? data.GetFile(actual)?.Data : null;
    }

    private static IEnumerable<ResourceNodeDto> Walk(List<ResourceNodeDto>? nodes)
    {
        foreach (var node in nodes ?? [])
        {
            yield return node;
            foreach (var child in Walk(node.Children))
                yield return child;
        }
    }
}
