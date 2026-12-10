using Dalamud.Plugin.Services;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations;

/// <summary>
/// Builds a face library's PAP from faces taken out of other PAPs: each face's entry and timeline as its source has
/// them, under the name given, over one Havok container merged from the sources' bindings.
/// </summary>
internal static class FacePapBuilder
{
    /// <summary>
    /// The library PAP for <paramref name="modelId"/>/<paramref name="modelType"/> holding <paramref name="sources"/> in order.
    /// The Havok merge runs in one framework-thread hop.
    /// </summary>
    public static async Task<byte[]> BuildAsync(IFramework framework, ushort modelId, byte modelType,
        IReadOnlyList<(byte[] Pap, int EntryIndex, string Name)> sources, string workDirectory, CancellationToken token)
    {
        var (entries, merge) = Plan(sources);
        token.ThrowIfCancellationRequested();
        var havok = await framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            return AnimationNative.MergeBindings(merge, workDirectory);
        });
        return FacePapLayout.Build(modelId, modelType, entries, havok);
    }

    /// <summary>
    /// The library's entries (each source entry's type, face flag and timeline under its new name, <see cref="Renamed"/>) and
    /// what to merge (the source PAP's Havok and the entry's binding). Each PAP is read once and its faces share one Havok buffer.
    /// Duplicate names are refused here, before any Havok work.
    /// </summary>
    internal static (IReadOnlyList<FacePapLayout.Entry> Entries, IReadOnlyList<(byte[] Havok, int Binding)> Merge) Plan(
        IReadOnlyList<(byte[] Pap, int EntryIndex, string Name)> sources)
    {
        if (sources.Count == 0) throw new InvalidDataException("A face library needs at least one face.");
        if (sources.Count > 4096) throw new InvalidDataException("A face library can hold at most 4096 faces.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
            if (!names.Add(source.Name)) throw new InvalidDataException($"The face name '{source.Name}' is used twice.");
        var read = new Dictionary<byte[], (AnimationPap Pap, byte[] Havok)>(ReferenceEqualityComparer.Instance);
        var entries = new List<FacePapLayout.Entry>(sources.Count);
        var merge = new List<(byte[] Havok, int Binding)>(sources.Count);
        foreach (var (bytes, index, name) in sources)
        {
            if (!read.TryGetValue(bytes, out var file))
            {
                var pap = new AnimationPap(bytes);
                read[bytes] = file = (pap, pap.Havok);
            }
            if (index < 0 || index >= file.Pap.Entries.Length)
                throw new InvalidDataException($"The file does not contain the entry for face '{name}'.");
            var entry = file.Pap.Entries[index];
            var timeline = file.Pap.TimelineBytes(index);
            entries.Add(new FacePapLayout.Entry(name, entry.Type, entry.Face, name == entry.Name ? timeline : Renamed(timeline, entry.Name, name)));
            merge.Add((file.Havok, entry.Binding));
        }
        return (entries, merge);
    }

    /// <summary>
    /// An entry's own timeline for its copy named <paramref name="name"/>. The game plays the motion the timeline's C009
    /// names, so a C009 naming the source entry (<paramref name="source"/>) names the copy instead. Without it the copy
    /// plays the library's face of the source's name: a face saved to a library under a new name played the still face
    /// it was made from (2026-12-09), as renamed lips did (2026-11-21).
    /// </summary>
    internal static byte[] Renamed(byte[] timeline, string source, string name)
    {
        TmbFile file;
        try { file = TmbFile.Parse(timeline); }
        catch (InvalidDataException) { throw new InvalidDataException($"The timeline of face '{name}' could not be read."); }
        foreach (var motion in file.Entries.Where(e => e.Magic == "C009" && e.Text == source).ToArray())
            file.SetString(motion.Id, name);
        if (!file.Edited) return timeline;
        var output = file.ToArray(out _);
        _ = TmbFile.Parse(output);
        return output;
    }

    /// <summary>
    /// Whether entry <paramref name="index"/> of <paramref name="pap"/> plays another motion than its own: its timeline
    /// names motions in C009s and none of them is the entry's name, as library saves before <see cref="Renamed"/> wrote a
    /// face under a new name. A timeline that can't be read counts as playing its own.
    /// </summary>
    internal static bool PlaysOther(AnimationPap pap, int index)
    {
        try
        {
            var motions = TmbFile.Parse(pap.TimelineBytes(index)).Entries.Where(e => e.Magic == "C009").Select(e => e.Text).ToList();
            return motions.Count > 0 && !motions.Contains(pap.Entries[index].Name);
        }
        catch (InvalidDataException) { return false; }
    }
}
