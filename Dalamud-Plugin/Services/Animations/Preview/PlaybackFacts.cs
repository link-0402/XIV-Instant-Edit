using System.Globalization;
using System.Text;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>The open clip's skeleton: matched, still being searched for, or anything else.</summary>
internal enum ClipMatch : byte
{
    Other,
    Matched,
    Searching,
}

/// <summary>The decoded motion against the clip as it is now: nothing decoded, the same, the same motion only, or another.</summary>
internal enum ReadKey : byte
{
    None,
    Same,
    MotionOnly,
    Other,
}

/// <summary>
/// What holds a busy clip, as a waiting preview names it (ruling 2026-11-27): a save, which stands for the rest too (an undo, a sound
/// check, a clip read, no clip open); Blender's motion being read into the timeline.
/// </summary>
internal enum ClipHold : byte
{
    Save,
    BlenderMotion,
}

/// <summary>
/// What playback sees of the clip open in the Timeline, in frames for the playhead and the last seek; then its own timeline and
/// the bindings (null for none) Live plays (the motion's), the loader plays (the clip's own), and the motion's file and base: the
/// real fingerprints in the plugin, stand-ins in the trace (<c>-</c> for an empty one, see <see cref="PlaybackFacts.Stood"/>).
/// <see cref="Followed"/>: the playhead took this play's clip time since the play started (the shell's mirror read it from the clip's
/// control), so <see cref="Playhead"/> is the frame the clip is on; without it the playhead may be the editor's own or an older play's.
/// <see cref="Hold"/>: what holds the clip while <see cref="Busy"/>; written after <c>busy</c> only when not a save, so a recording made
/// before it reads a save.
/// </summary>
internal sealed record ClipFacts(ClipMatch Match, ReadKey Key, bool Reading, bool Decoded, bool Failed, bool NewMotion, bool Busy, bool Face, bool Standalone,
    bool FileChanged, bool PastEnd, int Playhead, int Sought, bool Scrub, ushort ClipTimeline, string? Bound, string? ClipBound, string? FileBound,
    string? BaseBound, bool Followed = false, ClipHold Hold = ClipHold.Save);

/// <summary>
/// What Timeline playback sees at one moment: the character and its control, the preview mod, Live, the jobs running (a look
/// reload, and whether it is Live's), whether the shown preview's own files and document are there (<see cref="Built"/>), the
/// playback's redraw and hold (<see cref="Released"/>, <see cref="HeldSeconds"/>) and the open clip (null when none is open).
/// <see cref="Text"/> writes it as one line of the trace and <see cref="Parse"/> reads it back.
/// <para>
/// <see cref="Released"/>: the service itself still owes a replay, that is, a redraw took the base override a body play set off the
/// actor and the service plays it again once the body is back; false for a play the Timeline owns (its rules play it again, design 5.6),
/// false outside a redraw (a session that played only a face is never released), and
/// in a redraw whose base override was the actor's own (a clip over the base played over the actor's own, or a clip that is its own base
/// override). <see cref="HeldSeconds"/>: the clip time in seconds a paused clip is held at; null when none.
/// </para>
/// <para>
/// <see cref="Shown"/> is the facts' <see cref="Actor"/>'s. <see cref="TargetShown"/>: the target's actor shows, read only where the
/// target is another actor than the facts' (the GPose target changed under the You workspace); written only when set, so a recording
/// made before it reads it false, where <see cref="Shown"/> is the target's.
/// </para>
/// <para>
/// <see cref="DisplayBuilding"/>: Live's display builds a newer set of layers, which may clear its error (cell 23); written only when set,
/// after <c>displayerror</c>, so a recording made before it reads it false.
/// </para>
/// </summary>
internal sealed record PlaybackFacts(bool Available, ushort? Actor, bool Drawn, bool Shown, bool TargetDrawn, bool Active, bool Paused, ushort Timeline,
    bool Control, bool? AtEnd, bool ModUp, bool ModBusy, bool Display, bool DisplayError, bool Building, bool Stopping, bool Looks, bool LooksLive,
    bool Links, bool Grouped, bool Redrawn, bool Built, bool Released, float? HeldSeconds, ClipFacts? Clip, bool TargetShown = false,
    bool DisplayBuilding = false)
{
    /// <summary>Facts that couldn't be read: everything false or absent.</summary>
    public static readonly PlaybackFacts Unknown = new(false, null, false, false, false, false, false, 0, false, null, false, false, false, false, false,
        false, false, false, false, false, false, false, false, null, null);

    /// <summary>
    /// A copy whose clip's bindings went through <paramref name="stand"/>, in the order <c>Bound</c>, <c>ClipBound</c>, <c>FileBound</c>,
    /// <c>BaseBound</c> (a null stays null, and isn't asked for); facts without a clip come back as they are.
    /// </summary>
    public PlaybackFacts Stood(Func<string?, string?> stand) =>
        Clip is { } clip
            ? this with
            {
                Clip = clip with
                {
                    Bound = clip.Bound is { } bound ? stand(bound) : null,
                    ClipBound = clip.ClipBound is { } clipBound ? stand(clipBound) : null,
                    FileBound = clip.FileBound is { } fileBound ? stand(fileBound) : null,
                    BaseBound = clip.BaseBound is { } baseBound ? stand(baseBound) : null,
                },
            }
            : this;

    /// <summary>
    /// Whether <paramref name="other"/> is the same but for the clip's playhead and last seek, which move every frame a clip plays, and
    /// the held clip time, which a paused clip's scrub or the play group's seek moves with the playhead (the trace stores no line for it
    /// alone). Field by field, without copies: it runs at every entry.
    /// </summary>
    public bool SameButPlayhead(PlaybackFacts? other) =>
        ReferenceEquals(this, other) ||
        other is not null && Available == other.Available && Actor == other.Actor && Drawn == other.Drawn && Shown == other.Shown &&
        TargetDrawn == other.TargetDrawn && TargetShown == other.TargetShown && Active == other.Active && Paused == other.Paused && Timeline == other.Timeline && Control == other.Control &&
        AtEnd == other.AtEnd && ModUp == other.ModUp && ModBusy == other.ModBusy && Display == other.Display && DisplayError == other.DisplayError &&
        DisplayBuilding == other.DisplayBuilding && Building == other.Building && Stopping == other.Stopping && Looks == other.Looks && LooksLive == other.LooksLive && Links == other.Links &&
        Grouped == other.Grouped && Redrawn == other.Redrawn && Built == other.Built && Released == other.Released && SameButPlayhead(Clip, other.Clip);

    private static bool SameButPlayhead(ClipFacts? clip, ClipFacts? other) =>
        ReferenceEquals(clip, other) ||
        clip is not null && other is not null && clip.Match == other.Match && clip.Key == other.Key && clip.Reading == other.Reading &&
        clip.Decoded == other.Decoded && clip.Failed == other.Failed && clip.NewMotion == other.NewMotion && clip.Busy == other.Busy &&
        clip.Hold == other.Hold && clip.Face == other.Face && clip.Standalone == other.Standalone && clip.FileChanged == other.FileChanged && clip.PastEnd == other.PastEnd &&
        clip.Scrub == other.Scrub && clip.Followed == other.Followed && clip.ClipTimeline == other.ClipTimeline && clip.Bound == other.Bound && clip.ClipBound == other.ClipBound &&
        clip.FileBound == other.FileBound && clip.BaseBound == other.BaseBound;

    /// <summary>
    /// The facts as tokens in the record's order: a true bool as its word, a false one left out, numbers as <c>name=value</c>, the held
    /// clip time to three decimals (<c>held=1.500</c>) and only when there is one.
    /// </summary>
    public string Text()
    {
        var text = new StringBuilder();
        Word(text, Available, "available");
        if (Actor is { } actor)
            Number(text, "actor", actor.ToString(CultureInfo.InvariantCulture));
        Word(text, Drawn, "drawn");
        Word(text, Shown, "shown");
        Word(text, TargetDrawn, "target");
        Word(text, TargetShown, "targetshown");
        Word(text, Active, "active");
        Word(text, Paused, "paused");
        if (Timeline != 0)
            Number(text, "timeline", Timeline.ToString(CultureInfo.InvariantCulture));
        Word(text, Control, "control");
        if (AtEnd is { } atEnd)
            Number(text, "end", atEnd ? "1" : "0");
        Word(text, ModUp, "mod");
        Word(text, ModBusy, "modbusy");
        Word(text, Display, "display");
        Word(text, DisplayError, "displayerror");
        Word(text, DisplayBuilding, "displaybuilding");
        Word(text, Building, "building");
        Word(text, Stopping, "stopping");
        Word(text, Looks, "looks");
        Word(text, LooksLive, "lookslive");
        Word(text, Links, "links");
        Word(text, Grouped, "grouped");
        Word(text, Redrawn, "redrawn");
        Word(text, Built, "built");
        Word(text, Released, "released");
        if (HeldSeconds is { } held)
            Number(text, "held", held.ToString("0.000", CultureInfo.InvariantCulture));
        if (Clip is { } clip)
        {
            var group = new StringBuilder();
            Number(group, "match", clip.Match.ToString());
            Number(group, "key", clip.Key.ToString());
            Word(group, clip.Reading, "reading");
            Word(group, clip.Decoded, "decoded");
            Word(group, clip.Failed, "failed");
            Word(group, clip.NewMotion, "newmotion");
            Word(group, clip.Busy, "busy");
            if (clip.Hold != ClipHold.Save)
                Number(group, "hold", clip.Hold.ToString());
            Word(group, clip.Face, "face");
            Word(group, clip.Standalone, "standalone");
            Word(group, clip.FileChanged, "changed");
            Word(group, clip.PastEnd, "pastend");
            Number(group, "playhead", clip.Playhead.ToString(CultureInfo.InvariantCulture));
            Number(group, "sought", clip.Sought.ToString(CultureInfo.InvariantCulture));
            Word(group, clip.Scrub, "scrub");
            Word(group, clip.Followed, "followed");
            if (clip.ClipTimeline != 0)
                Number(group, "clipline", clip.ClipTimeline.ToString(CultureInfo.InvariantCulture));
            if (clip.Bound is { } bound)
                Number(group, "bound", bound);
            if (clip.ClipBound is { } clipBound)
                Number(group, "clipbound", clipBound);
            if (clip.FileBound is { } fileBound)
                Number(group, "filebound", fileBound);
            if (clip.BaseBound is { } baseBound)
                Number(group, "basebound", baseBound);
            Token(text, $"clip({group})");
        }
        return text.ToString();
    }

    /// <summary>Reads facts back from <see cref="Text"/>; text it can't have made throws <see cref="InvalidDataException"/>.</summary>
    public static PlaybackFacts Parse(string text)
    {
        var facts = new PlaybackFacts(false, null, false, false, false, false, false, 0, false, null, false, false, false, false, false, false, false, false, false,
            false, false, false, false, null, null);
        var head = text;
        var at = text.IndexOf("clip(", StringComparison.Ordinal);
        if (at >= 0)
        {
            if (!text.EndsWith(')'))
                throw new InvalidDataException($"The clip's facts don't end: \"{text}\".");
            head = text[..at].TrimEnd(' ');
            facts = facts with { Clip = ParseClip(text[(at + 5)..^1]) };
        }
        foreach (var token in head.Length == 0 ? [] : head.Split(' '))
        {
            facts = token switch
            {
                "available" => facts with { Available = true },
                "drawn" => facts with { Drawn = true },
                "shown" => facts with { Shown = true },
                "target" => facts with { TargetDrawn = true },
                "targetshown" => facts with { TargetShown = true },
                "active" => facts with { Active = true },
                "paused" => facts with { Paused = true },
                "control" => facts with { Control = true },
                "mod" => facts with { ModUp = true },
                "modbusy" => facts with { ModBusy = true },
                "display" => facts with { Display = true },
                "displayerror" => facts with { DisplayError = true },
                "displaybuilding" => facts with { DisplayBuilding = true },
                "building" => facts with { Building = true },
                "stopping" => facts with { Stopping = true },
                "looks" => facts with { Looks = true },
                "lookslive" => facts with { LooksLive = true },
                "links" => facts with { Links = true },
                "grouped" => facts with { Grouped = true },
                "redrawn" => facts with { Redrawn = true },
                "built" => facts with { Built = true },
                "released" => facts with { Released = true },
                _ when Value(token, "held") is { } held => facts with { HeldSeconds = Seconds(held, text) },
                _ when Value(token, "actor") is { } actor => facts with { Actor = UShort(actor, text) },
                _ when Value(token, "timeline") is { } timeline => facts with { Timeline = UShort(timeline, text) },
                _ when Value(token, "end") is { } end => facts with
                {
                    AtEnd = end switch
                    {
                        "1" => true,
                        "0" => false,
                        _ => throw new InvalidDataException($"Unknown end \"{end}\" in \"{text}\"."),
                    },
                },
                _ => throw new InvalidDataException($"Unknown token \"{token}\" in \"{text}\"."),
            };
        }
        // Anything read but written otherwise (another order, a repeat, a zero written out) isn't text Text() made.
        if (facts.Text() != text)
            throw new InvalidDataException($"Facts text out of order or repeated: \"{text}\".");
        return facts;
    }

    private static ClipFacts ParseClip(string text)
    {
        var clip = new ClipFacts(ClipMatch.Other, ReadKey.None, false, false, false, false, false, false, false, false, false, 0, 0, false, 0, null, null, null, null);
        foreach (var token in text.Split(' '))
        {
            clip = token switch
            {
                "reading" => clip with { Reading = true },
                "decoded" => clip with { Decoded = true },
                "failed" => clip with { Failed = true },
                "newmotion" => clip with { NewMotion = true },
                "busy" => clip with { Busy = true },
                "face" => clip with { Face = true },
                "standalone" => clip with { Standalone = true },
                "changed" => clip with { FileChanged = true },
                "pastend" => clip with { PastEnd = true },
                "scrub" => clip with { Scrub = true },
                "followed" => clip with { Followed = true },
                _ when Value(token, "match") is { } match => clip with { Match = Named<ClipMatch>(match, text) },
                _ when Value(token, "key") is { } key => clip with { Key = Named<ReadKey>(key, text) },
                _ when Value(token, "hold") is { } hold => clip with { Hold = Named<ClipHold>(hold, text) },
                _ when Value(token, "playhead") is { } playhead => clip with { Playhead = Int(playhead, text) },
                _ when Value(token, "sought") is { } sought => clip with { Sought = Int(sought, text) },
                _ when Value(token, "clipline") is { } clipLine => clip with { ClipTimeline = UShort(clipLine, text) },
                _ when Value(token, "bound") is { } bound => clip with { Bound = StandIn(bound, text) },
                _ when Value(token, "clipbound") is { } clipBound => clip with { ClipBound = StandIn(clipBound, text) },
                _ when Value(token, "filebound") is { } fileBound => clip with { FileBound = StandIn(fileBound, text) },
                _ when Value(token, "basebound") is { } baseBound => clip with { BaseBound = StandIn(baseBound, text) },
                _ => throw new InvalidDataException($"Unknown clip token \"{token}\" in \"{text}\"."),
            };
        }
        return clip;
    }

    // The token helpers, shared with TraceState's text.
    internal static void Word(StringBuilder text, bool value, string word)
    {
        if (value)
            Token(text, word);
    }

    internal static void Number(StringBuilder text, string name, string value) => Token(text, $"{name}={value}");

    internal static void Token(StringBuilder text, string token)
    {
        if (text.Length > 0)
            text.Append(' ');
        text.Append(token);
    }

    internal static string? Value(string token, string name) =>
        token.Length > name.Length && token.StartsWith(name, StringComparison.Ordinal) && token[name.Length] == '=' ? token[(name.Length + 1)..] : null;

    internal static ushort UShort(string value, string text) =>
        ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new InvalidDataException($"Not a number \"{value}\" in \"{text}\".");

    internal static string StandIn(string value, string text) =>
        PlaybackTrace.IsStandIn(value) ? value : throw new InvalidDataException($"Not a stand-in \"{value}\" in \"{text}\".");

    internal static int Int(string value, string text) =>
        int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new InvalidDataException($"Not a number \"{value}\" in \"{text}\".");

    // A held clip time: a finite number with a decimal point; written otherwise than Text() writes it, Parse refuses the whole.
    private static float Seconds(string value, string text) =>
        float.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) &&
        float.IsFinite(seconds)
            ? seconds
            : throw new InvalidDataException($"Not a number \"{value}\" in \"{text}\".");

    private static T Named<T>(string value, string text) where T : struct, Enum =>
        Enum.TryParse<T>(value, false, out var named) && Enum.IsDefined(named) && named.ToString() == value
            ? named
            : throw new InvalidDataException($"Unknown {typeof(T).Name} \"{value}\" in \"{text}\".");
}
