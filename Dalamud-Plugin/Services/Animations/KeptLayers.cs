using System.Collections.Immutable;
using System.Security.Cryptography;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations;

/// <summary>
/// Which edit records stay past "Keep for" because their layers can still be edited again: a finished edit that
/// <see cref="AnimationEditService.EditAgainProblem"/> lets open, whose motion from before it is still beside the record, while a file it wrote is as
/// it wrote it, or a younger save's undo can still write it back, and no newer record is for the same file. A face's record doesn't need its file:
/// the saves of the other faces in it change it, and leave the face. What can't be told (a folder that can't be read, a missing drive) keeps the record.
/// Reads and hashes files: never on the game thread.
/// </summary>
internal static class KeptLayers
{
    private enum Found { Unchanged, Gone, Unknown }

    /// <summary>
    /// The files <paramref name="record"/> stays for as they are now, those that can't be looked at as they were last found; null when it goes.
    /// <paramref name="folder"/> is the record's own, <paramref name="covered"/> the files newer records are for (<see cref="Covers"/>), and
    /// <paramref name="comesBack"/> whether undoing a younger save can write a file back (<see cref="ComesBack"/>).
    /// </summary>
    public static List<KeptFile>? Unchanged(AnimationEditJournal record, string folder, IReadOnlySet<string> covered, Func<AnimationFileChange, bool> comesBack)
    {
        if (!Reopens(record, folder))
            return null;
        var files = new List<KeptFile>();
        var stays = false;
        foreach (var file in Clips(record).Where(file => !covered.Contains(Key(record, file))))
        {
            var (found, now) = LookOrBack(file);
            if (found == Found.Gone && (FaceKey(record, file) is not { } face || covered.Contains(face) || !Directory.Exists(file.ModRoot)))
                continue;
            stays = true;
            if (now != null)
                files.Add(now);
        }
        // An edit of a prop's layers holds only while the prop files it wrote are still there too (EditAgainFileProblem). One it found in place
        // already isn't among its files: that one can't be told here.
        foreach (var (set, hash) in Slots(record.Request.Timeline!.PropFileHashes))
        {
            var wrote = record.Files.Where(file => ModPaths.SameGamePath(file.GamePath, GearPropSlots.PapPath(set)) && file.AfterHash == hash)
                .Select(LookOrBack).ToList();
            if (wrote.Count > 0 && wrote.All(look => look.Found == Found.Gone))
                return null;
            files.AddRange(wrote.Select(look => look.Now).OfType<KeptFile>());
        }
        return stays ? files.Distinct().ToList() : null;

        // Asked before and after the look: a save or an undo may be moving the file meanwhile.
        (Found Found, KeptFile? Now) LookOrBack(AnimationFileChange file)
        {
            var back = comesBack(file);
            var look = Look(file, record.KeptFiles);
            return look.Found == Found.Gone && (back || comesBack(file)) ? (Found.Unknown, null) : look;
        }
    }

    /// <summary>
    /// Whether undoing (or recovering) one of the <paramref name="current"/> records writes <paramref name="file"/> back as its edit wrote it: an
    /// in-place save deletes the file it replaces, and a later one a prop's file it takes out.
    /// </summary>
    public static bool ComesBack(AnimationFileChange file, IEnumerable<AnimationEditJournal> current) =>
        // Copied: a save running now changes its lists.
        current.Where(record => !record.LayersOnly && record.State is not ("Undone" or "FilesUndone"))
            .SelectMany(record => record.Files.ToArray().Concat(record.DroppedFiles.ToArray()))
            .Any(change => change.BeforeHash == file.AfterHash && PathRules.SamePhysicalPath(file.Target,
                change.RenamedFromRelativePath is { Length: > 0 } before ? Path.Combine(change.ModRoot, before) : change.Target));

    /// <summary>
    /// Whether <paramref name="record"/> can be edited again as far as the record itself goes: its motion from before the edit, and each prop's, is in
    /// <paramref name="folder"/>. They are hashed until the record is marked <see cref="AnimationEditJournal.LayersOnly"/>, then only looked for.
    /// </summary>
    public static bool Reopens(AnimationEditJournal record, string folder)
    {
        if (AnimationEditService.EditAgainProblem(record) != null)
            return false;
        var edit = record.Request.Timeline!;
        return Has(AnimationEditService.MotionBaseName, edit.MotionBaseHash!) &&
               Slots(edit.PropBaseHashes).All(prop => Has(AnimationEditService.PropBaseName(prop.Key), prop.Value));

        bool Has(string name, string hash)
        {
            try
            {
                using var stream = WrittenFile.Open(Path.Combine(folder, name));
                return record.LayersOnly || Convert.ToHexString(SHA256.HashData(stream)) == hash;
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        }
    }

    /// <summary>The names of the files in a record's folder that editing it again reads; every other one is there to undo it.</summary>
    public static HashSet<string> FilesNeeded(AnimationEditJournal record) => new(
        ["journal.json", AnimationEditService.MotionBaseName, .. Slots(record.Request.Timeline?.PropBaseHashes).Keys.Select(AnimationEditService.PropBaseName)],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What <paramref name="record"/>, one that <see cref="Reopens"/> and is kept, is the newest record for: an older one for the same clip of the same
    /// file goes, and one for the same face of a file that changed since.
    /// </summary>
    public static IEnumerable<string> Covers(AnimationEditJournal record) =>
        Clips(record).SelectMany(file => new[] { Key(record, file), FaceKey(record, file) }).OfType<string>();

    /// <summary>
    /// <see cref="Covers"/> for a record that can still be undone: not a file an undo writes back as the older record's edit wrote it, nor a face, as
    /// undoing its save brings the one before it back.
    /// </summary>
    public static IEnumerable<string> CoversYoung(AnimationEditJournal record, Func<AnimationFileChange, bool> comesBack) =>
        Clips(record).Where(file => !comesBack(file)).Select(file => Key(record, file));

    // SavedLayersJournal tells records of one file apart by these: the collection, startup or loop, and the entry (a face's own, by its binding).
    private static string Key(AnimationEditJournal record, AnimationFileChange file)
    {
        var edit = record.Request.Timeline!;
        return string.Join('|', Path.GetFullPath(file.Target), file.AfterHash, record.Request.Capture.CollectionId, edit.Startup, edit.EntryIndex,
            edit.Face?.EntryIndex, edit.Face?.AfterFingerprint);
    }

    // A face in a file many share, whichever of their saves wrote the file last; null for a clip's own file.
    private static string? FaceKey(AnimationEditJournal record, AnimationFileChange file) => record.Request.Timeline!.Face is { } face
        ? string.Join('|', "face", Path.GetFullPath(file.ModRoot), record.Request.Capture.CollectionId, face.GamePath, face.EntryIndex) : null;

    /// <summary>
    /// The files of <paramref name="record"/> whose layers it holds, as <see cref="AnimationEditService.EditAgainFileProblem"/> takes them: a face's
    /// file, or the clip's. A new mod may also carry the clip's other half (its startup or loop) as it was, which says nothing about the edit.
    /// </summary>
    private static IEnumerable<AnimationFileChange> Clips(AnimationEditJournal record)
    {
        var edit = record.Request.Timeline!;
        if (edit.Face is { } face)
            return record.Files.Where(file => !file.Twin && file.GamePath == face.GamePath);
        var capture = record.Request.Capture;
        var (own, other) = edit.Startup ? (capture.Startup?.GamePath, capture.Clip.GamePath) : (capture.Clip.GamePath, capture.Startup?.GamePath);
        return record.Files.Where(file => !file.FacePack && AnimationEditService.HoldsLayers(edit, file) && (file.GamePath == own || file.GamePath != other));
    }

    /// <summary>
    /// Whether <paramref name="file"/> is still as the edit wrote it, and its length and date now. One found unchanged <paramref name="before"/> with
    /// the same length and date isn't read again; one of another length has changed.
    /// </summary>
    private static (Found Found, KeptFile? Now) Look(AnimationFileChange file, IReadOnlyList<KeptFile> before)
    {
        var last = before.FirstOrDefault(known => string.Equals(known.Target, file.Target, StringComparison.OrdinalIgnoreCase));
        KeptFile? unchanged = null;
        return WrittenFile.Read(file.Target, file.ModRoot, stream =>
        {
            var now = new KeptFile(file.Target, stream.Length, File.GetLastWriteTimeUtc(file.Target));
            if (last != null && last.Length == now.Length && last.WrittenUtc == now.WrittenUtc)
                unchanged = last;
            else if ((last == null || last.Length == now.Length) && Convert.ToHexString(SHA256.HashData(stream)) == file.AfterHash)
                unchanged = now;
        }) switch
        {
            WrittenFile.Presence.Unknown => (Found.Unknown, last),
            WrittenFile.Presence.There when unchanged != null => (Found.Unchanged, unchanged),
            _ => (Found.Gone, null),
        };
    }

    private static ImmutableDictionary<ushort, string> Slots(ImmutableDictionary<ushort, string>? hashes) => hashes ?? ImmutableDictionary<ushort, string>.Empty;
}
