using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations;

internal sealed partial class AnimationEditService
{
    private const string NoBodyMotion = "This animation has no body motion for this race.";

    /// <summary>
    /// The body PAP the game loads for the loader's timeline <paramref name="key"/> on <paramref name="race"/>, through
    /// <paramref name="resolve"/> (the PAP load table), so a race that borrows another's copy reads that copy. The standing
    /// idle's key reads resident/idle.
    /// </summary>
    internal static string DonorPapPath(string key, string race, Func<string, string> resolve)
    {
        var file = key == "normal/idle" ? "resident/idle" : key;
        var path = $"chara/human/{race}/animation/a0001/bt_common/{file}.pap";
        if (!AnimationDependencies.SafeGamePath(path) || file.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException(NoBodyMotion);
        return resolve(path);
    }

    /// <summary>
    /// The body motion entry a timeline's TMB plays: its first motion (C009) that isn't a face or lip motion (cf*). Null
    /// when it names none or can't be read.
    /// </summary>
    internal static string? DonorMotionName(byte[] tmb)
    {
        try
        {
            return TmbFile.Parse(tmb).Entries.FirstOrDefault(entry => entry.Magic == "C009" && !string.IsNullOrEmpty(entry.Text) &&
                                                                      !entry.Text.StartsWith("cf", StringComparison.Ordinal))?.Text;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Decodes the loader's <paramref name="item"/> as the collection of the character playing <paramref name="source"/>
    /// loads it now: the body PAP its race plays, the entry its TMB names, on that collection's skeleton of the race the
    /// file was made for. Returns the clip and that race. Nothing in game changes.
    /// </summary>
    public async Task<(MotionClip Clip, string Race)> DecodeLibraryClipAsync(AnimationTimelineSource source, AnimationLibraryItem item, Action<string> status,
        CancellationToken token)
    {
        var race = CharacterRace(source) ?? throw new InvalidOperationException("The character's race is unknown.");
        var table = PapTable;
        var path = DonorPapPath(item.Key, race, p => table?.Resolve(p) ?? p);
        var collection = source.Capture.CollectionId;
        byte[] pap;
        try { pap = (await resources.ReadAsync(collection, path, token).ConfigureAwait(false)).Bytes; }
        catch (FileNotFoundException) { throw new FileNotFoundException(NoBodyMotion); }
        string? entry = null;
        try { entry = DonorMotionName((await resources.ReadAsync(collection, $"chara/action/{item.Key}.tmb", token).ConfigureAwait(false)).Bytes); }
        catch (Exception error) when (error is not OperationCanceledException) { }
        var clip = await DecodePapAsync(pap, path, entry, source.Capture, async skeleton => (await resources.ReadAsync(collection, skeleton, token)).Bytes,
            status, token).ConfigureAwait(false);
        return (clip, PapRace(new AnimationPap(pap), path));
    }
}
