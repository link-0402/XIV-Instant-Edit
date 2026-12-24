using System.Collections.Immutable;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// Lips made from a sound (<see cref="TimelineEvent.LipsOf"/>): a lip sync event that starts a little before its sound, lasts as
/// long as it, moves with it and goes with it. Its clip is made from the sound's audio when the timeline is saved or previewed;
/// until then it plays <see cref="PendingMotion"/>, which is no face from any set and is never written. No ImGui or Dalamud dependencies.
/// </summary>
internal static class LipSyncLinks
{
    /// <summary>The motion lips play until a save or preview makes their clip.</summary>
    public const string PendingMotion = "cfxl_ie_lips";

    /// <summary>
    /// How many frames the mouth starts before its sound: a lip moves one frame after a sound on the same frame is queued
    /// (measured 2026-11-21, 34 ms over 5 runs).
    /// </summary>
    public const int LeadFrames = 1;

    public const float MinMouthOpen = 0f, MaxMouthOpen = 2f;

    public static float ClampMouthOpen(float open) => Math.Clamp(open, MinMouthOpen, MaxMouthOpen);

    /// <summary>The lips made from the sound <paramref name="soundKey"/>; null when it has none.</summary>
    public static TimelineEvent? LipsFor(TimelineDocument doc, string soundKey) =>
        doc.Events.IsDefault ? null : doc.Events.FirstOrDefault(ev => ev.LipsOf == soundKey);

    /// <summary>The sound <paramref name="lips"/> were made from; null for other events or when it is gone.</summary>
    public static TimelineEvent? SoundOf(TimelineDocument doc, TimelineEvent lips) =>
        lips.LipsOf is { } key ? TimelineEdits.Find(doc, key) is { Magic: "C063" } sound ? sound : null : null;

    /// <summary>Whether <paramref name="sound"/> can get lips: an editable sound with a file and no lips yet, not a penetration layer's stroke hit.</summary>
    public static bool CanAdd(TimelineDocument doc, TimelineEvent sound) =>
        sound.Magic == "C063" && sound.Access == TimelineAccess.Editable && sound.Path.Length > 0 && sound.HitsOf == null && LipsFor(doc, sound.Key) == null;

    /// <summary>
    /// Faces that silence every lip, the game's own too, from where they play on, also on the clip's next passes (measured in game
    /// 2026-11-21 and 2026-11-25). Which faces do is known only by playing them.
    /// </summary>
    public static readonly IReadOnlySet<string> LipBlockers = new HashSet<string>(StringComparer.Ordinal)
        { "cfxf_angry", "cfxf_happysmile", "cfxf_laugh", "cfxf_laugh_st", "cfxf_shock", "cfxf_surprised" };

    /// <summary>The first expression on <paramref name="doc"/> that silences lips (<see cref="LipBlockers"/>); null when there is none.</summary>
    public static TimelineEvent? Blocker(TimelineDocument doc) =>
        doc.Events.IsDefault ? null
        : doc.Events.Where(ev => ev.Magic == "C010" && ev.Lane == TimelineLane.Expression && LipBlockers.Contains(ev.Path)).MinBy(ev => ev.Start);

    /// <summary>The name lips show: "Lips from" and their sound's file name.</summary>
    public static string Label(TimelineEvent sound) => "Lips from " + Path.GetFileNameWithoutExtension(sound.Path);

    /// <summary>
    /// <paramref name="doc"/> with lips for <paramref name="sound"/>, <paramref name="soundFrames"/> long (a lip's own 40 when unknown), as
    /// <paramref name="key"/>; the same instance, and no key, when it can't get them (<see cref="CanAdd"/>).
    /// </summary>
    public static TimelineDocument Add(TimelineDocument doc, TimelineEvent sound, int soundFrames, out string? key)
    {
        key = null;
        if (!CanAdd(doc, sound))
            return doc;
        var lips = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.LipSync, Start(sound), PendingMotion,
            Math.Clamp(soundFrames, 0, LipSyncAudio.MaxFrames)))[0] with { LipsOf = sound.Key };
        var next = TimelineEdits.Add(doc, [lips], null, out var created, out var error);
        if (error != null || created.IsEmpty)
            return doc;
        key = created[0];
        return next;
    }

    /// <summary>
    /// <paramref name="doc"/> with lips for the sound <paramref name="copy"/> as <paramref name="sound"/>, which it was copied from, has them:
    /// their length, Mouth open and weight; the same instance when it has none.
    /// </summary>
    public static TimelineDocument CopyLips(TimelineDocument doc, string sound, string copy)
    {
        if (LipsFor(doc, sound) is not { } lips || TimelineEdits.Find(doc, copy) is not { } to)
            return doc;
        var next = Add(doc, to, lips.Duration, out var key);
        return TimelineEdits.Find(next, key) is { } made ? TimelineEdits.Replace(next, made with { MouthOpen = lips.MouthOpen, Weights = lips.Weights }) : doc;
    }

    /// <summary>
    /// <paramref name="next"/>, an edit of <paramref name="from"/>, with its lips on their sounds: lips moved on their own take their
    /// sound (and the sound's group) with them, lips whose sound is gone go, and the rest start <see cref="LeadFrames"/> before their sound and last as long as it
    /// (<paramref name="soundFrames"/>; 0 while unknown keeps their length). The same instance when nothing changes.
    /// </summary>
    public static TimelineDocument Settle(TimelineDocument from, TimelineDocument next, Func<TimelineEvent, int>? soundFrames)
    {
        if (next.Events.IsDefault || next.Events.All(ev => ev.LipsOf == null))
            return next;
        var events = next.Events.ToBuilder();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < events.Count; i++)
            index.TryAdd(events[i].Key, i);
        TimelineEvent? Before(string key) => from.Events.IsDefault ? null : from.Events.FirstOrDefault(ev => ev.Key == key);

        // Lips moved while their sound stayed: the sound moves by as much, and so does the rest of its group, which selects as one with it.
        for (var i = 0; i < events.Count; i++)
            if (events[i].LipsOf is { } soundKey && index.TryGetValue(soundKey, out var at) &&
                Before(events[i].Key) is { } lipsWere && lipsWere.Start != events[i].Start &&
                Before(soundKey) is { } soundWas && soundWas.Start == events[at].Start)
            {
                var group = events[at].Group;
                var moved = Enumerable.Range(0, events.Count)
                    .Where(j => j == at || group != null && events[j].Group == group && events[j].LipsOf == null && TimelineEdits.CanMove(events[j])).ToList();
                // The group keeps its spacing: it stops where its first or last event would leave the timeline.
                var delta = Math.Min(Math.Max(events[i].Start - lipsWere.Start, -moved.Min(j => events[j].Start)),
                    TimelineDocument.MaxFrames - moved.Max(j => events[j].Start));
                foreach (var j in moved)
                    events[j] = events[j] with { Start = Math.Clamp(events[j].Start + delta, 0, TimelineDocument.MaxFrames) };
            }

        // Removed only after the loop: it reads events by the places in index.
        var changed = false;
        var orphaned = new List<int>();
        for (var i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].LipsOf is not { } soundKey)
                continue;
            if (!index.TryGetValue(soundKey, out var at) || events[at].Magic != "C063")
            {
                orphaned.Add(i);
                continue;
            }
            var frames = soundFrames?.Invoke(events[at]) ?? 0;
            var settled = events[i] with
            {
                Start = Start(events[at]),
                Duration = frames > 0 ? Math.Min(frames, LipSyncAudio.MaxFrames) : events[i].Duration,
                Follows = null,
                Pack = null,
            };
            if (!Equals(settled, events[i]))
            {
                events[i] = settled;
                changed = true;
            }
        }
        // Found from the last event back, so each removal leaves the places still to remove as they were.
        foreach (var i in orphaned)
            events.RemoveAt(i);
        changed |= orphaned.Count > 0 || !next.Events.Select(ev => ev.Start).SequenceEqual(events.Select(ev => ev.Start));
        return changed ? next with { Events = events.ToImmutable() } : next;
    }

    /// <summary>
    /// Refuses a timeline that still plays <see cref="PendingMotion"/>: its lips weren't made, and the game has no such clip.
    /// </summary>
    /// <exception cref="InvalidDataException">An event plays <see cref="PendingMotion"/>.</exception>
    public static void RequireMade(TimelineDocument doc)
    {
        if (!doc.Events.IsDefault && doc.Events.Any(ev => ev.Path == PendingMotion))
            throw new InvalidDataException("Lip sync wasn't generated.");
    }

    /// <summary>The most frames lips may start before their sound and still link again when a clip opens.</summary>
    public const int MaxLeadFrames = 6;

    /// <summary>
    /// Links the lips of the clip <paramref name="editor"/> just opened again once <paramref name="records"/> are read (<see cref="Relink"/>).
    /// Untouched, it stays untouched: it reads as opened, with its view and playhead kept. One already edited takes the link within its last step.
    /// </summary>
    public static void ApplyRelink(TimelineEditor editor, IReadOnlyList<GeneratedLip> records)
    {
        var linked = Relink(editor.Document, records);
        if (ReferenceEquals(linked, editor.Document))
            return;
        if (editor.Dirty || editor.History.UndoCount > 0 || editor.History.RedoCount > 0)
        {
            editor.Amend(linked);
            return;
        }
        var (view, playhead, playing) = (editor.View, editor.Playhead, editor.Playing);
        // As read: the next edit settles the lips onto their sound, in its own step.
        editor.Reset(linked);
        editor.View = view.Clamp(TimelineEdits.Extent(editor.Document));
        editor.Playhead = playhead;
        editor.Playing = playing;
    }

    /// <summary>
    /// A clip as read, with its lips made from sounds linked again (<paramref name="records"/>, from the library they play from): a lip
    /// event playing a recorded clip, starting at most <see cref="MaxLeadFrames"/> before a sound with the recorded file, sound entry and pin
    /// that has no lips, follows it with the recorded Mouth open. The rest stay as they are; the same instance when none link.
    /// </summary>
    public static TimelineDocument Relink(TimelineDocument doc, IReadOnlyList<GeneratedLip> records)
    {
        if (doc.Events.IsDefault || records.Count == 0)
            return doc;
        // One clip can come from the same audio in several files: every record of its name is a sound it may follow, the newest first.
        var byName = records.Reverse().GroupBy(r => r.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var events = doc.Events.ToBuilder();
        var taken = new HashSet<string>(doc.Events.Where(ev => ev.LipsOf != null).Select(ev => ev.LipsOf!), StringComparer.Ordinal);
        var changed = false;
        for (var i = 0; i < events.Count; i++)
        {
            var lips = events[i];
            if (lips.Magic != "C010" || lips.Lane != TimelineLane.LipSync || lips.LipsOf != null || !byName.TryGetValue(lips.Path, out var named))
                continue;
            GeneratedLip? record = null;
            TimelineEvent? sound = null;
            foreach (var candidate in named)
            {
                sound = events.FirstOrDefault(ev => ev.Magic == "C063" && !taken.Contains(ev.Key) &&
                    string.Equals(ev.Path, candidate.SoundPath, StringComparison.OrdinalIgnoreCase) && TimelineSoundKey.Of(ev)?.Sound == candidate.SoundEntry &&
                    ev.Pin == candidate.Pin && ev.Start - lips.Start is >= 0 and <= MaxLeadFrames);
                if (sound != null) { record = candidate; break; }
            }
            if (sound == null || record == null)
                continue;
            taken.Add(sound.Key);
            events[i] = lips with
            {
                LipsOf = sound.Key, MouthOpen = record.MouthOpen == 1 ? null : ClampMouthOpen(record.MouthOpen), Weights = LipWeights.Decode(record.Weights), Pack = null,
            };
            changed = true;
        }
        return changed ? doc with { Events = events.ToImmutable() } : doc;
    }

    /// <summary>
    /// The bytes of each sound <paramref name="saved"/>'s lips follow, by the path the saved event plays, as the save writes them: an
    /// edited or pinned copy (<paramref name="copies"/>), a file written over in place (<paramref name="inPlace"/>), else what
    /// <paramref name="read"/> has. A sound none has is left out; the save reads it through the collection. Taken on the framework thread.
    /// </summary>
    public static ImmutableDictionary<string, byte[]> LipSounds(TimelineDocument saved, IEnumerable<TimelineImport> copies,
        IReadOnlyDictionary<string, TimelineSoundReplacement>? inPlace, Func<string, byte[]?> read)
    {
        var result = ImmutableDictionary.CreateBuilder<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (saved.Events.IsDefault)
            return result.ToImmutable();
        var copied = copies.ToList();
        foreach (var lips in saved.Events.Where(ev => ev.LipsOf != null))
        {
            if (SoundOf(saved, lips) is not { Path.Length: > 0 } sound || result.ContainsKey(sound.Path))
                continue;
            var bytes = copied.Select(c => c.Files.FirstOrDefault(f => string.Equals(f.Key, sound.Path, StringComparison.OrdinalIgnoreCase)).Value)
                            .FirstOrDefault(b => b != null)
                        ?? (inPlace != null && inPlace.TryGetValue(sound.Path, out var replaced) ? replaced.Bytes : null)
                        ?? read(sound.Path);
            if (bytes != null)
                result[sound.Path] = bytes;
        }
        return result.ToImmutable();
    }

    private static int Start(TimelineEvent sound) => Math.Max(0, sound.Start - LeadFrames);
}
