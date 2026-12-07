namespace InstantEdit.Services.Animations.Timeline;

/// <summary>The timeline a bending gear prop's clip carries inside a game prop set's weapon.pap.</summary>
internal static class PropTmlb
{
    /// <summary> The longest clip name the game's timeline string takes. </summary>
    private const int MaxClipName = 31;

    /// <summary>
    /// <paramref name="templateTmlb"/> with its one C009 naming <paramref name="clip"/>: the game binds the clip
    /// only when that entry names the pap entry itself. The header and the C009 last <paramref name="frames"/>, the clip's own
    /// length, as vanilla prop clips do (w1926 cbew_sp54_c0101 269, w1955 cbew_sp65_2lp 160): the slot's own entry, the template,
    /// lasts 5 (w1912 cbbw_msg_cocking). Every other byte of the template stays.
    /// </summary>
    /// <exception cref="InvalidDataException">The template isn't a timeline, has no C009 or more than one, the name is empty or over 31 characters, or the length is out of range.</exception>
    internal static byte[] Named(byte[] templateTmlb, string clip, int frames)
    {
        if (clip.Length is 0 or > MaxClipName)
            throw new InvalidDataException($"Prop clip names must be 1 to {MaxClipName} characters (got {clip.Length}).");
        if (frames is < 1 or > TimelineDocument.MaxFrames)
            throw new InvalidDataException($"Prop clip length of {frames} frames is out of range.");
        var file = TmbFile.Parse(templateTmlb);
        var motions = file.Entries.Where(e => e.Magic == "C009").ToArray();
        if (motions.Length != 1)
            throw new InvalidDataException($"Prop timeline template must contain one C009 entry, found {motions.Length}.");
        file.SetString(motions[0].Id, clip);
        if (motions[0].Int32(12) != frames) file.SetInt32(motions[0].Id, 12, frames);
        if (file.Length != frames) file.SetLength(frames);
        return file.ToArray();
    }

    /// <summary> A clip's length in timeline frames from its Havok duration in seconds, at least 1. </summary>
    internal static int Frames(float seconds) =>
        float.IsFinite(seconds) ? (int)Math.Clamp(Math.Round(seconds * TimelineDocument.Fps), 1, TimelineDocument.MaxFrames) : 1;
}
