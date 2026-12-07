using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Plugin.Services;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Ui.SoundLibrary;

/// <summary>
/// The Sound library window's audio files: the file dialog the Timeline's sound import uses, which dropped files it takes, and each
/// file turned into a sound the way the Timeline imports one (an .scd as it is, other audio built on the game's template sound, through
/// ffmpeg for the types that need it). Conversions run on a worker.
/// </summary>
internal sealed class SoundLibraryImport(IDataManager data, IPluginLog log, MediaTools? tools)
{
    private readonly FileDialogManager dialog = new();
    private readonly object templateLock = new();
    private byte[]? template;
    private string? lastFolder;

    /// <summary>Whether sounds can come from links (the plugin has its sound tools folder).</summary>
    public bool LinksAvailable => tools != null;

    public MediaTools? Tools => tools;

    public void DrawFileDialog() => dialog.Draw();

    /// <summary>Opens the file dialog for sounds to add (<paramref name="several"/>) or one to put in place of a sound.</summary>
    public void Choose(bool several, Action<IReadOnlyList<string>> picked) =>
        dialog.OpenFileDialog(several ? "Choose sounds to add" : "Choose a sound to put in its place", TimelineWindowViews.SoundFilter, (success, files) =>
        {
            if (!success || files.Count == 0)
                return;
            lastFolder = Path.GetDirectoryName(files[0]);
            picked(files);
        }, several ? 0 : 1, lastFolder, false);

    /// <summary>Why dropped paths can't be added: files only, each an audio or video file the import takes.</summary>
    public static string? RejectDrop(DroppedPaths paths)
    {
        if (paths.Files.Count == 0)
            return SoundLibraryViews.DropHint;
        return paths.Files.FirstOrDefault(file => !AudioImport.Extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) is { } foreign
            ? $"{Path.GetFileName(foreign)} is not an audio or video file."
            : null;
    }

    /// <summary>A file as a sound on a worker; <paramref name="token"/> stops an ffmpeg run.</summary>
    public Task<TimelineImport> Convert(string file, CancellationToken token) => Task.Run(() => Sound(file, token), token);

    /// <summary>A file as a sound, as the Timeline imports one. Blocks while ffmpeg runs: off the framework thread.</summary>
    public TimelineImport Sound(string file, CancellationToken token) =>
        TimelineImports.Sound(file, 1f, (path, level) => AudioImport.FromFile(path, Template(), level, tools?.FfmpegPath, token),
            bytes => ScdFile.TrySeconds(bytes), bytes =>
            {
                // Throws for tables that don't parse.
                if (ScdFile.Info(bytes).SoundCount == 0)
                    throw new InvalidDataException("This SCD file has no sounds.");
            });

    /// <summary>The vanilla sound .wav and .ogg imports are built on, read once from game data.</summary>
    private byte[] Template()
    {
        lock (templateLock)
        {
            if (template != null)
                return template;
            byte[]? bytes = null;
            try { bytes = data.GetFile(ScdBuilder.TemplatePath)?.Data; }
            catch (Exception e) when (e is not OutOfMemoryException) { log.Warning(e, "Could not read the template sound for imports."); }
            if (bytes == null)
                throw new InvalidDataException("Couldn't read the game's template sound, so .wav and .ogg files can't be imported. You can still import .scd files.");
            try { ScdBuilder.CheckTemplate(bytes); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                log.Warning(e, "The template sound for imports changed.");
                throw new InvalidDataException("The game's template sound changed, so .wav and .ogg files can't be imported. You can still import .scd files.");
            }
            return template = bytes;
        }
    }
}
