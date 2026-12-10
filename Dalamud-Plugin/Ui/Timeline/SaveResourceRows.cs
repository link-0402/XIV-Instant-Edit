using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>A save popup row for what the save copies: its label, where it goes, the muted count, and the tooltip (null for none).</summary>
internal sealed record SaveResourceRow(string Label, string Value, string Count, string? Tooltip);

/// <summary>
/// A sound or effect the save writes, by file name, and the library it goes into by display name (null: this mod). <paramref name="From"/>
/// is the library's mod folder the file plays from now: a library file the save copies, or a new file going into that library; null for this mod's own.
/// </summary>
internal sealed record PendingFile(string FileName, string? Library, string? From = null);

/// <summary>
/// The save popup's rows for what a save copies besides the clip, without ImGui: Expressions to (faces and lip sync), Sounds to and
/// Effects to (new imports and library files copied). None for a library save, nor for a kind with nothing to write.
/// </summary>
internal static class SaveResourceRows
{
    private const string IntoMod = "This mod";

    /// <summary>
    /// Expressions to: <paramref name="intoMod"/> into the saved mod, else into <paramref name="libraryName"/>; null for a library
    /// save, or when the save copies no face (<paramref name="faces"/>) and makes no lips (<paramref name="lips"/>).
    /// </summary>
    internal static SaveResourceRow? Expressions(AnimationDestination d, bool intoMod, string libraryName, int faces, int lips)
    {
        if (d == AnimationDestination.Library || faces + lips == 0)
            return null;
        var count = string.Join(", ", new[] { Count(faces, "face", "faces"), Count(lips, "lip sync", "lip syncs") }.OfType<string>());
        return new("Expressions to", intoMod ? IntoMod : libraryName, count, "Where copied expressions and lip sync are saved.");
    }

    /// <summary>
    /// Sounds to or Effects to (<paramref name="kind"/>) for the <paramref name="files"/> of that kind the save writes: a pick held by the popup
    /// (<paramref name="hasPick"/>, <paramref name="picked"/> null for this mod), else where they go now, "Several places" with a line
    /// per file when they differ. Null for a library save, or without files while no pick is held: a pick that leaves nothing to write
    /// (library files it keeps in their library) keeps its line, without a count, so it can be changed back.
    /// </summary>
    internal static SaveResourceRow? Files(TimelineAddKind kind, AnimationDestination d, IReadOnlyList<PendingFile> files, string? picked, bool hasPick)
    {
        if (d == AnimationDestination.Library || files.Count == 0 && !hasPick)
            return null;
        var sound = kind == TimelineAddKind.Sound;
        var count = Count(files.Count, sound ? "sound" : "effect", sound ? "sounds" : "effects") ?? "";
        var label = sound ? "Sounds to" : "Effects to";
        if (hasPick)
            return new(label, picked ?? IntoMod, count, null);
        var places = files.Select(file => file.Library).Distinct(StringComparer.Ordinal).ToList();
        if (places.Count == 1)
            return new(label, places[0] ?? IntoMod, count, null);
        var tooltip = string.Join("\n", files.Select(file => file.Library is { } library ? $"{file.FileName} into {library}" : $"{file.FileName} into this mod"));
        return new(label, "Several places", count, tooltip);
    }

    /// <summary>
    /// Sounds to or Effects to without a pick: the library every one of <paramref name="files"/> (as the save writes them without a pick)
    /// plays from (<see cref="PendingFile.From"/>), when it is one of the <paramref name="choices"/> the line offers (mod folders); else
    /// null, this mod.
    /// </summary>
    internal static string? DefaultPick(IReadOnlyList<PendingFile> files, IEnumerable<string> choices)
    {
        if (files.Count == 0 || files[0].From is not { } from ||
            files.Any(file => !string.Equals(file.From, from, StringComparison.OrdinalIgnoreCase)))
            return null;
        return choices.FirstOrDefault(choice => string.Equals(choice, from, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether <paramref name="doc"/>'s faces play from the expression library (<paramref name="libraryPack"/>, null while it isn't
    /// installed): every face from a set is from its pack, or without such faces the timeline loads it. False while
    /// <paramref name="resident"/> isn't read.
    /// </summary>
    internal static bool PlaysFromLibrary(TimelineDocument doc, IReadOnlySet<string>? resident, string? libraryPack)
    {
        if (libraryPack == null || MixedFaces.Needs(doc, resident) is not { Known: true } needs)
            return false;
        IEnumerable<string> sets = needs.Faces.IsEmpty ? string.IsNullOrEmpty(doc.FacePack) ? [] : [doc.FacePack] : needs.Faces.Select(face => face.Set);
        var any = false;
        foreach (var set in sets)
        {
            if (!string.Equals(set, libraryPack, StringComparison.OrdinalIgnoreCase))
                return false;
            any = true;
        }
        return any;
    }

    /// <summary>
    /// The faces and lips a save of <paramref name="doc"/> copies: lips made from sounds, and the faces from a set
    /// (<see cref="MixedFaces.Needs"/>) when they come from several sets or lips go with them, or into the saved mod
    /// (<paramref name="intoMod"/>) from one set of <paramref name="ownPacks"/>, the sets the clip's collection gives from your Instant Edit
    /// libraries (<see cref="MixedFaces.Copies"/>); no face while <paramref name="resident"/> isn't read.
    /// </summary>
    internal static (int Faces, int Lips) ExpressionCounts(TimelineDocument doc, IReadOnlySet<string>? resident, bool intoMod = false,
        IReadOnlySet<string>? ownPacks = null)
    {
        var lips = doc.Events.IsDefault ? 0 : doc.Events.Count(ev => ev.LipsOf != null);
        var needs = MixedFaces.Needs(doc, resident);
        var own = MixedFaces.OnlySet(needs) is { } set && ownPacks?.Contains(set) == true;
        return (MixedFaces.Copies(needs, intoMod, own) || lips > 0 ? needs.Faces.Length : 0, lips);
    }

    /// <summary>
    /// Why a save of <paramref name="doc"/> to <paramref name="d"/> builds its faces and lip sync again instead of keeping them as last
    /// saved (<paramref name="saved"/>), or null when it may keep them: a new mod or option they go into (<paramref name="intoMod"/>) needs
    /// its own copy, and a face, lip or a sound lips follow changed since (<see cref="ExpressionsUnchanged"/>). An All races save
    /// (<paramref name="allRaces"/>) keeps them only after this clip's last save built them for every race with the same races left out
    /// (<paramref name="racesBuilt"/>), and only when it copies no face (<paramref name="faces"/>), which each race's file names its own way.
    /// A save anywhere but in place keeps them only when they play from the expression library (<paramref name="keptInLibrary"/>): a pack
    /// of the mod's own, which an earlier save into this mod made, would leave the copy playing them from that mod.
    /// </summary>
    internal static string? KeepExpressionsProblem(AnimationDestination d, bool intoMod, TimelineDocument saved, TimelineDocument doc,
        bool allRaces = false, bool racesBuilt = false, int faces = 0, bool keptInLibrary = false)
    {
        if (intoMod && d is AnimationDestination.NewMod or AnimationDestination.NewOption)
            return "A new mod needs its own copy.";
        if (d != AnimationDestination.InPlace && !keptInLibrary)
            return "They're kept in this mod.";
        if (allRaces && !racesBuilt)
            return "Not saved for every race yet.";
        if (allRaces && faces > 0)
            return "Faces are copied for each race.";
        return ExpressionsUnchanged(saved, doc) ? null : "Changed since the last save.";
    }

    /// <summary>
    /// Whether <paramref name="doc"/>'s faces and lips are as <paramref name="saved"/> has them, and so are the sounds lips follow, with
    /// no sound edit or motion cut waiting on those sounds. Where an event starts doesn't count: it doesn't change its clip.
    /// Never while lips wait to be made, nor for a face session.
    /// </summary>
    internal static bool ExpressionsUnchanged(TimelineDocument saved, TimelineDocument doc)
    {
        if (doc.Face != null || saved.Face != null || !string.Equals(saved.FacePack, doc.FacePack, StringComparison.Ordinal))
            return false;
        ImmutableArray<TimelineEvent> before = saved.Events.IsDefault ? [] : saved.Events, now = doc.Events.IsDefault ? [] : doc.Events;
        if (now.Any(ev => ev.Path == LipSyncLinks.PendingMotion))
            return false;
        var followed = before.Concat(now).Select(ev => ev.LipsOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
        bool Counts(TimelineEvent ev) => ev.Lane is TimelineLane.Expression or TimelineLane.LipSync || followed.Contains(ev.Key);
        static TimelineEvent Unplaced(TimelineEvent ev) => ev with { Start = 0 };
        // Drawn every frame the popup shows: untouched events aren't compared one by one.
        if (before != now && !before.Where(Counts).Select(Unplaced).SequenceEqual(now.Where(Counts).Select(Unplaced)))
            return false;
        return !now.Where(ev => followed.Contains(ev.Key)).Any(sound =>
            TimelineSoundKey.Of(sound) is { } key && doc.SoundEdits.ContainsKey(key) || doc.Cut && doc.SoundCuts.GetValueOrDefault(sound.Key));
    }

    private static string? Count(int count, string one, string many) => count switch
    {
        0 => null,
        1 => "1 " + one,
        _ => $"{count} {many}",
    };
}
