using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// Lips made from sounds going into an expression library. A lip clip's name comes from its audio and Mouth open only, so the
/// library holding that name holds the same clip only when its binding fingerprints the same; another face's bake replaces it.
/// </summary>
internal static class LipLibraryMerge
{
    /// <summary>
    /// The library's PAP in entry order with <paramref name="lips"/> in it: <paramref name="planned"/> (the faces' copy plan),
    /// else the library's <paramref name="held"/> entries. A lip whose name isn't there is added last; one there with another
    /// print replaces that entry in place, and one with the same print is kept. A name only a planned copy has counts as another
    /// print. A held entry named in <paramref name="drop"/> (old lips the save no longer plays) is left out unless it is one of
    /// <paramref name="lips"/>. Null when nothing changes and nothing was planned: the library holds them all.
    /// </summary>
    public static List<(byte[] Pap, int EntryIndex, string Name)>? Build(IReadOnlyList<(byte[] Pap, int EntryIndex, string Name)>? planned,
        IReadOnlyList<FaceCopyEntry> held, IReadOnlyList<(byte[] Pap, int EntryIndex, string Name, string Print)> lips, IReadOnlySet<string>? drop = null)
    {
        var build = planned?.ToList() ?? held.Select(h => (h.Pap, h.EntryIndex, h.Name)).ToList();
        var changed = drop is { Count: > 0 } && build.RemoveAll(b => drop.Contains(b.Name) &&
            !lips.Any(lip => string.Equals(lip.Name, b.Name, StringComparison.Ordinal)) &&
            held.Any(h => string.Equals(h.Name, b.Name, StringComparison.Ordinal))) > 0;
        foreach (var lip in lips)
        {
            var at = build.FindIndex(b => string.Equals(b.Name, lip.Name, StringComparison.Ordinal));
            if (at < 0)
                build.Add((lip.Pap, lip.EntryIndex, lip.Name));
            else if (lip.Print.Length > 0 && held.FirstOrDefault(h => string.Equals(h.Name, lip.Name, StringComparison.Ordinal))?.Fingerprint == lip.Print)
                continue;
            else
                build[at] = (lip.Pap, lip.EntryIndex, lip.Name);
            changed = true;
        }
        return changed || planned != null ? build : null;
    }
}

/// <summary>
/// Lips an earlier save baked that a save can keep without baking them again: a face folder's key hashes the files its bake reads
/// (<see cref="FaceKey"/>), and a lip is kept when its bake from that key printed what the library holds under its name. Dalamud-free.
/// </summary>
internal static class LipBakeReuse
{
    /// <summary>
    /// What a face folder's bakes are made from: the lip code's version and recipes, the folder, and <paramref name="inputs"/>
    /// (each file read for the bake, by path and content hash, "" for one that can't be read), in order.
    /// </summary>
    public static string FaceKey(string race, string face, IEnumerable<string> inputs)
    {
        var text = string.Join('\u001f', [LipSyncClip.Version.ToString(System.Globalization.CultureInfo.InvariantCulture), MouthRecipes.Signature, race, face, .. inputs]);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>A lip's bake key: its face folder's <paramref name="faceKey"/> and its sound's whole audio hash (<see cref="LipSyncNames.AudioHash"/>).</summary>
    public static string Key(string faceKey, ReadOnlySpan<byte> audioHash) => faceKey + ":" + Convert.ToHexString(audioHash);

    /// <summary>
    /// The library's entry for lip <paramref name="name"/> when the bake <paramref name="key"/> names printed what it holds
    /// (<paramref name="baked"/>): the save keeps it as it is. Null when it has to be baked.
    /// </summary>
    public static FaceCopyEntry? Held(IReadOnlyDictionary<string, string> baked, string key, IReadOnlyList<FaceCopyEntry> held, string name) =>
        baked.TryGetValue(key, out var print) && print.Length > 0 &&
        held.FirstOrDefault(entry => string.Equals(entry.Name, name, StringComparison.Ordinal)) is { } found && found.Fingerprint == print ? found : null;
}
