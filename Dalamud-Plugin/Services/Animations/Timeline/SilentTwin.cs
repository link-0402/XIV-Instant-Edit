using System.Collections.Immutable;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// A clip's silent twin: its PAP with every sound (C063), effect (C012) and async effect (C173) removed from each
/// embedded timeline. The PAP's entries, its Havok and every other timeline entry stay as they were.
/// <see cref="Has"/> and <see cref="Strip"/> throw <see cref="InvalidDataException"/> for a timeline they can't read.
/// </summary>
internal static class SilentTwin
{
    /// <summary>The entry kinds a silent twin leaves out.</summary>
    public static readonly ImmutableHashSet<string> Magics = ["C063", "C012", "C173"];

    /// <summary>Whether any of the PAP's timelines plays a sound or an effect.</summary>
    public static bool Has(byte[] pap)
    {
        var file = new AnimationPap(pap);
        return Enumerable.Range(0, file.Entries.Length)
            .Any(i => TmbFile.Parse(file.TimelineBytes(i)).Entries.Any(e => Magics.Contains(e.Magic)));
    }

    /// <summary>The PAP with its sounds and effects removed from every timeline; null when it has none.</summary>
    public static byte[]? Strip(byte[] pap)
    {
        if (!Has(pap))
            return null;
        var bytes = pap;
        var count = new AnimationPap(bytes).Entries.Length;
        for (var i = 0; i < count; i++)
        {
            var file = TmbFile.Parse(new AnimationPap(bytes).TimelineBytes(i));
            foreach (var id in file.Entries.Where(e => Magics.Contains(e.Magic)).Select(e => e.Id).ToList())
                file.RemoveEntry(id);
            if (file.Edited)
                bytes = new AnimationPap(bytes).WithTimeline(i, file.ToArray());
        }
        return bytes;
    }
}
