using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using InstantEdit.Services.Animations;

namespace InstantEdit.Services.PenumbraMods;

/// <summary> Makes a new mod in Penumbra's folder and turns it on for a character. </summary>
internal sealed class NewModWriter(PenumbraIpc penumbra, ModActivation activation, IFramework framework, IPluginLog log, SemaphoreSlim exportGate)
{
    /// <summary> Penumbra's mod folder. Ends off the framework thread. </summary>
    /// <exception cref="IOException">There is none to write to; the message is for the user.</exception>
    public async Task<string> ModRootAsync()
    {
        var root = await framework.RunOnFrameworkThread(penumbra.GetModDirectory).ConfigureAwait(false);
        await FrameworkThread.LeaveFrameworkThread();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new IOException("Penumbra's mod folder is unavailable.");
        root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Penumbra's mod folder can't be a linked folder.");
        return root;
    }

    /// <summary>
    /// Makes the mod <paramref name="name"/> from what <paramref name="write"/> puts into an empty folder, and turns it on above the other
    /// mods in the collection of the character at <paramref name="objectIndex"/>. Returns the warnings.
    /// </summary>
    /// <exception cref="IOException">Nothing was saved; the message is for the user.</exception>
    public async Task<IReadOnlyList<string>> CreateAsync(string name, int objectIndex, Action<string> write)
    {
        name = name.Trim();
        if (!ModPaths.IsSafeNewModName(name))
            throw new IOException($"\"{name}\" isn't a valid mod name.");
        var collection = await penumbra.GetCollectionTargetAsync(objectIndex).ConfigureAwait(false)
            ?? throw new IOException("Your character's Penumbra collection is unavailable.");
        await exportGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var listed = await framework.RunOnFrameworkThread(() => penumbra.TryGetModList(out var mods) ? mods : null).ConfigureAwait(false)
                ?? throw new IOException("Could not retrieve the Penumbra mod list.");
            var root = await ModRootAsync().ConfigureAwait(false);
            if (listed.Keys.Any(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) ||
                listed.Values.Any(value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase)) ||
                Directory.Exists(Path.Combine(root, name)) || File.Exists(Path.Combine(root, name)))
                throw new IOException($"Another mod is already called {name}. Pick another name.");
            var target = Path.GetFullPath(Path.Combine(root, name));
            if (!PathRules.IsPathWithin(target, root))
                throw new IOException("The new mod folder is outside Penumbra's mod folder.");
            var staging = Path.Combine(root, $".instant-edit-new-mod-{Guid.NewGuid():N}.tmp");
            try
            {
                Directory.CreateDirectory(staging);
                write(staging);
                Directory.Move(staging, target);
            }
            catch (InvalidDataException e)
            {
                throw new IOException(e.Message);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(staging))
                        Directory.Delete(staging, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    log.Debug(e, "Could not delete {Folder}.", staging);
                }
            }
        }
        finally
        {
            exportGate.Release();
        }
        var warnings = new List<string>();
        if (await activation.AddNewModAsync(name).ConfigureAwait(false) is { } added)
            warnings.Add(added.Message);
        var configure = await activation.ConfigureModForCollectionAsync(name, collection.Id, collection.Name, redraw: false).ConfigureAwait(false);
        if (!configure.Success)
            warnings.Add(configure.Message);
        warnings.AddRange(configure.WarningList);
        return warnings;
    }

    /// <summary> Writes files into a mod's folder at their own game paths; returns them as an option's Files. </summary>
    /// <exception cref="InvalidDataException">A game path can't be a file of a mod.</exception>
    public static JsonObject WriteFiles(string folder, IEnumerable<KeyValuePair<string, byte[]>> files)
    {
        var mapped = new JsonObject();
        foreach (var (gamePath, bytes) in files)
        {
            var normalized = PathRules.NormalizeGamePath(gamePath).ToLowerInvariant();
            if (!AnimationDependencies.SafeGamePath(normalized))
                throw new InvalidDataException($"{gamePath} can't be added to a mod.");
            var relative = normalized.Replace('/', '\\');
            var full = Path.GetFullPath(Path.Combine(folder, relative));
            if (!PathRules.IsPathWithin(full, folder))
                throw new InvalidDataException($"{gamePath} can't be added to a mod.");
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
            mapped[normalized] = relative;
        }
        return mapped;
    }
}
