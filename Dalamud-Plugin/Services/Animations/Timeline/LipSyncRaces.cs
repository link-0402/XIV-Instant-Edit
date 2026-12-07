using System.Collections.Immutable;
using InstantEdit.Services.GameFiles;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// One file an All races save writes and the face folders its lips go into: every race that plays it, by every face of that race.
/// <paramref name="Edited"/> marks the edited file; the others are its copies.
/// </summary>
internal sealed record LipFileGroup(string GamePath, bool Edited, ImmutableArray<(ushort Race, string Face)> Folders);

/// <summary>
/// One face folder of a written file, for the copy every folder of that file shares (<see cref="LipSyncRaces.PlanShared"/>): the entries its
/// library file holds, and each copied face's source there by motion and set (absent where the folder lacks it).
/// </summary>
internal sealed record LipFolderFaces(IReadOnlyList<FaceCopyEntry> Held, IReadOnlyDictionary<(string Motion, string Set), FaceCopyEntry> Sources);

/// <summary>
/// Lip sync on an All races save: a TMB names one face set, which each race loads from its own face folders, so the lips
/// go into every face of every race that plays a file the save writes. No Dalamud dependencies.
/// </summary>
internal static class LipSyncRaces
{
    /// <summary>The game lip every face.pap has, which lips made from a sound are baked into.</summary>
    public const string TemplateLip = "cfxl_lip_nor1";
    public const short TemplateLipType = 19;

    /// <summary>
    /// The names <paramref name="faces"/> (motion and set, in order) take in every one of <paramref name="folders"/>, and each folder's copy.
    /// A face takes one name in all of them: its own when that fits, else a name of its kind every folder holding the face holds with the
    /// same motion, else name_2, name_3 and so on. A name fits when no folder holds it for another motion (a folder without the face holds
    /// it not at all) and no other face took it. A folder holding the name with the same motion has it already; the others copy it in.
    /// </summary>
    /// <exception cref="InvalidDataException">A face's name is not one a library can hold.</exception>
    public static (IReadOnlyDictionary<(string Motion, string Set), string> Names, ImmutableArray<FaceCopyPlan> Plans) PlanShared(
        IReadOnlyList<(string Motion, string Set)> faces, IReadOnlyList<LipFolderFaces> folders)
    {
        var names = new Dictionary<(string Motion, string Set), string>();
        var given = new HashSet<string>(StringComparer.Ordinal);
        foreach (var face in faces)
        {
            if (FaceLibraryCopy.NameProblem(face.Motion, face.Motion) is { } problem)
                throw new InvalidDataException(problem);
            if (!folders.Any(folder => folder.Sources.ContainsKey(face)))
                continue;
            bool Same(LipFolderFaces folder, string name) =>
                Held(folder, name) is { } held && held.Fingerprint == folder.Sources[face].Fingerprint;
            bool Fits(string name) => !given.Contains(name) && folders.All(folder => Held(folder, name) == null || folder.Sources.ContainsKey(face) && Same(folder, name));
            bool Everywhere(string name) => folders.Where(folder => folder.Sources.ContainsKey(face)).All(folder => Same(folder, name));
            var kind = Kind(face.Motion);
            var name = Fits(face.Motion) && Everywhere(face.Motion) ? face.Motion
                : folders.SelectMany(folder => folder.Held).Select(held => held.Name).Distinct()
                    .FirstOrDefault(held => Kind(held) == kind && Fits(held) && Everywhere(held));
            if (name == null)
            {
                var rejected = new HashSet<string>(StringComparer.Ordinal);
                while (!Fits(name = FaceLibraryMod.FreeName(face.Motion, rejected)))
                    rejected.Add(name);
            }
            names[face] = name;
            given.Add(name);
        }
        var plans = ImmutableArray.CreateBuilder<FaceCopyPlan>(folders.Count);
        foreach (var folder in folders)
        {
            var added = ImmutableArray.CreateBuilder<string>();
            var already = ImmutableArray.CreateBuilder<string>();
            var copied = new List<(byte[] Pap, int EntryIndex, string Name)>();
            var folderNames = ImmutableArray.CreateBuilder<string>();
            foreach (var face in faces)
            {
                if (!folder.Sources.TryGetValue(face, out var source))
                    continue;
                var name = names[face];
                folderNames.Add(name);
                if (Held(folder, name) != null)
                    already.Add(name);
                else
                {
                    added.Add(name);
                    copied.Add((source.Pap, source.EntryIndex, name));
                }
            }
            var build = copied.Count == 0 ? null : folder.Held.Select(held => (held.Pap, held.EntryIndex, held.Name)).Concat(copied).ToList();
            plans.Add(new FaceCopyPlan(build, added.ToImmutable(), already.ToImmutable(), [], [], folderNames.ToImmutable()));
        }
        return (names, plans.MoveToImmutable());

        static FaceCopyEntry? Held(LipFolderFaces folder, string name) => folder.Held.FirstOrDefault(held => held.Name == name);
        static string Kind(string name) => name.Length >= 5 ? name[..5] : name;
    }

    /// <summary>
    /// The lips a face folder plays when its own can't be baked: its resident nor1 lip (<paramref name="residentPap"/>, with its bindings'
    /// fingerprints <paramref name="prints"/>) under each lip's name in <paramref name="names"/>, so the folder still has its library file and
    /// its mouth moves as the game's own lip does. None when the folder doesn't hold that lip once.
    /// </summary>
    public static List<(byte[] Pap, int EntryIndex, string Name, string Print)> ResidentLips(byte[] residentPap, IReadOnlyDictionary<int, string> prints,
        IEnumerable<string> names)
    {
        var entries = new AnimationPap(residentPap).Entries;
        var found = Enumerable.Range(0, entries.Length).Where(i => entries[i].Name == TemplateLip && entries[i].Type == TemplateLipType).ToArray();
        if (found.Length != 1)
            return [];
        var print = prints.GetValueOrDefault(entries[found[0]].Binding, "");
        return [.. names.Select(name => (residentPap, found[0], name, print))];
    }
    /// <summary>
    /// The edited file of <paramref name="plan"/> and each copy it rebuilds, with their face folders: every race in the file's
    /// <see cref="RaceFile.PlayedBy"/> by every one of <paramref name="faceFolders"/> that <paramref name="faceExists"/> says has its
    /// resident face. Kept and skipped files get no group: the save doesn't write them.
    /// </summary>
    public static ImmutableArray<LipFileGroup> Groups(RaceCopyPlan plan, Func<ushort, string, bool> faceExists, IReadOnlyList<string> faceFolders) =>
        [.. plan.Files.Where((file, i) => i == 0 || file.Action == RaceFileAction.Rebuild).Select((file, i) => new LipFileGroup(file.GamePath, i == 0,
            [.. (file.PlayedBy.IsDefault ? [] : file.PlayedBy).SelectMany(race => faceFolders.Where(face => faceExists(race, face)).Select(face => (race, face)))]))];

    /// <summary>
    /// The face animation folders a race's player <paramref name="faces"/> (<see cref="GameFileNames.PlayerFaces"/>) use: each face model's
    /// face skeleton (<paramref name="skeleton"/>, the EST table; a face without one counts as its own number). Viera women's eight faces
    /// all use f0002. Null while the faces are unknown, or when the EST table can't be read (<paramref name="skeleton"/> gives null):
    /// a face number is no folder.
    /// </summary>
    public static IReadOnlySet<ushort>? PlayerFolders(IReadOnlySet<ushort>? faces, Func<ushort, ushort?> skeleton)
    {
        if (faces == null)
            return null;
        var folders = new HashSet<ushort>();
        foreach (var face in faces)
        {
            if (skeleton(face) is not { } folder)
                return null;
            folders.Add(folder > 0 ? folder : face);
        }
        return folders;
    }

    /// <summary>
    /// Whether the face folder <paramref name="face"/> (f0002) is one a player face uses (<paramref name="playerFolders"/>, see
    /// <see cref="PlayerFolders"/>). While those are unknown none is, so no NPC face gets lips; the saving character's own folder gets them anyway.
    /// </summary>
    public static bool PlayerFace(IReadOnlySet<ushort>? playerFolders, string face) =>
        face.Length == 5 && face[0] == 'f' && ushort.TryParse(face.AsSpan(1), out var id) && playerFolders?.Contains(id) == true;

    /// <summary>The <paramref name="placed"/> faces some folder of the group doesn't have resident: they are copied into the library.</summary>
    public static ImmutableHashSet<string> NonResident(IEnumerable<IReadOnlySet<string>> residents, IEnumerable<string> placed)
    {
        var sets = residents.ToList();
        return [.. placed.Where(face => sets.Any(resident => !resident.Contains(face)))];
    }

    /// <summary>
    /// The one name map every folder's library shares (<see cref="MixedFaces.Into"/>): the timeline names each face once, so
    /// every folder must give a face the same name. A face only some folders copy keeps the name those give it.
    /// </summary>
    public static IReadOnlyDictionary<(string Motion, string Set), string> SameNames(IReadOnlyList<IReadOnlyDictionary<(string Motion, string Set), string>> perFolder)
    {
        var names = new Dictionary<(string Motion, string Set), string>();
        foreach (var folder in perFolder)
            foreach (var (key, name) in folder)
            {
                if (names.TryGetValue(key, out var held) && !string.Equals(held, name, StringComparison.Ordinal))
                    throw new InvalidDataException("The expression library uses different names for the same face across face folders. Choose another expression library in Settings.");
                names[key] = name;
            }
        return names;
    }

    /// <summary>What the save message adds: the face folders left without lips, and the faces not every race got. Empty when none.</summary>
    public static string Note(int foldersWithoutLips, int facesLeftOut) =>
        (foldersWithoutLips switch { 0 => "", 1 => " 1 face has no lip sync.", _ => $" {foldersWithoutLips} faces have no lip sync." }) +
        (facesLeftOut switch { 0 => "", 1 => " 1 face isn't available on every race.", _ => $" {facesLeftOut} faces aren't available on every race." });
}
