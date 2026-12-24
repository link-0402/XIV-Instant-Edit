using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The sound inspector: a sound event's options in plain words, and under them the Sound file
/// section with the file's alternatives and listen buttons. Changes to the file stay on the document
/// (<see cref="TimelineDocument.SoundEdits"/>, pins on the events) until a save, preview or listen
/// writes them into a file (see <see cref="SoundFiles"/>).
/// </summary>
internal sealed class SoundInspector(TimelineSession session, SoundFiles soundFiles, TimelinePickers pickers, GameSoundPlayer? soundPlayer)
{
    private const string LoopField = "Loop", PositionField = "PositionFlags", BindField = "BindId";
    private const long FadesBit = 1, StopsBit = 2, BindBit = 4;

    // A Sound file control's changes until no control is active make one undo step.
    private bool soundEditing;
    // The Sound file section's controls and listens, shared with the Sound library window; its listens belong to an event.
    private readonly SoundFilePanel filePanel = new(soundPlayer);
    private TimelineHost? fileHost;

    /// <summary> Drops a listen's error and the play still running, which belong to the clip before. </summary>
    public void Forget() => filePanel.Forget();

    /// <summary>
    /// A sound event's options, as rows of the properties table: how it plays, which alternative,
    /// whether it fades with distance, stops with the animation and where it comes from, and the
    /// sound entry for a file with several, and its lips (<see cref="LipSyncLinks"/>), which <paramref name="addLips"/> lets it get.
    /// </summary>
    public void DrawEvent(TimelineEditor current, TimelineEvent ev, bool editable, bool addLips)
    {
        var values = ev.Values ?? ImmutableDictionary<string, double>.Empty;
        var key = TimelineSoundKey.Of(ev);
        var shown = key is { } k && session.Source is { } loaded ? soundFiles.ShownSound(current.Document, k, loaded) : null;
        var sound = key?.Sound ?? 0;

        TimelineUi.Fact("Plays");
        var loop = values.GetValueOrDefault(LoopField, 1);
        using (ImRaii.Disabled(!editable))
        {
            var width = Math.Min(Theme.Scaled(170), ImGui.GetContentRegionAvail().X);
            Tours.TourTargets.MarkNext(Tours.TourTargetIds.EventSoundPlays, width);
            ImGui.SetNextItemWidth(width);
            using var combo = ImRaii.Combo("##sound-plays", TimelineWindowViews.PlaysText(loop));
            if (combo.Success)
            {
                foreach (var option in new[] { 1.0, -1.0 })
                    if (ImGui.Selectable(TimelineWindowViews.PlaysText(option), option == loop) && option != loop)
                        current.Replace(TimelineUi.With(ev, LoopField, option));
            }
            else if (LinkUi.ComboWheel.Scroll([1.0, -1.0], loop, out var picked))
                current.Replace(TimelineUi.With(ev, LoopField, picked));
        }
        TimelineUi.Tip("Once plays the sound once. Keep looping repeats it while the animation loops.");
        DrawSoundCutChoice(current, ev, editable);
        if (loop == -1 && shown is { Model: not null } && !TimelineWindowViews.FileLoops(shown.Bytes, sound))
        {
            Lu.HintWrapped("The file has no loop points, so it plays once.");
            using (ImRaii.Disabled(!editable || SoundFiles.EditOf(shown) == null))
            {
                if (ImGui.SmallButton("Add loop points") && SoundFiles.EditOf(shown) is { } edit)
                    current.SetSound(key!.Value, edit with { Loop = true });
            }
            TimelineUi.Tip("Sets the sound and each of its audio files to loop from start to end.");
        }

        // A pin is always shown, so one left on a single sound (or a gone one) can be cleared.
        if (shown is { Model: { } model } && sound < model.Sounds.Count &&
            (ev.Pin != null || shown.Ids.Length > 1 && model.Sounds[sound].Type == ScdSound.GroupRandom))
        {
            TimelineUi.Fact("Which sound");
            using (ImRaii.Disabled(!editable))
            {
                ImGui.SetNextItemWidth(Math.Min(Theme.Scaled(170), ImGui.GetContentRegionAvail().X));
                using var combo = ImRaii.Combo("##sound-which", TimelineWindowViews.WhichText(ev.Pin, shown.Ids));
                if (combo.Success)
                {
                    if (ImGui.Selectable(TimelineWindowViews.WhichText(null, shown.Ids), ev.Pin == null) && ev.Pin != null)
                        current.Replace(ev with { Pin = null });
                    for (var i = 0; i < shown.Ids.Length; i++)
                        if (ImGui.Selectable(TimelineWindowViews.WhichText(shown.Ids[i], shown.Ids), ev.Pin == shown.Ids[i]) && ev.Pin != shown.Ids[i])
                            current.Replace(ev with { Pin = shown.Ids[i] });
                }
                else if (LinkUi.ComboWheel.Scroll([null, .. shown.Ids], ev.Pin, out var pin))
                    current.Replace(ev with { Pin = pin });
            }
            TimelineUi.Tip("Random picks one of the sounds by its chance. Only pins one sound and plays a copy of it.");
            if (LipSyncLinks.LipsFor(current.Document, ev.Key) != null && LipSyncRows.MatchesFirstOnly(model, sound, ev.Pin != null))
                Lu.HintWrapped("Lip sync matches the first sound. Pin a sound to match it instead.");
        }

        var flags = (long)values.GetValueOrDefault(PositionField);
        TimelineUi.Fact("Distance");
        Flag(current, ev, editable, "Fades with distance", flags, FadesBit, "When off, the sound plays at the same volume everywhere.");
        Lu.HintWrapped(TimelineWindowViews.RangeHint(shown?.Model?.MaxRange(sound), shown?.Model?.MinRange(sound)));

        TimelineUi.Fact("Ends");
        Flag(current, ev, editable, "Stops with the animation", flags, StopsBit, "When off, the sound plays to the end.");

        TimelineUi.Fact("Comes from");
        Flag(current, ev, editable, "Bind point", flags, BindBit, "Plays from a numbered point on the character, such as a hand.");
        if ((flags & BindBit) != 0)
        {
            ImGui.SameLine(0, Theme.Gap);
            var bind = (int)values.GetValueOrDefault(BindField);
            using (ImRaii.Disabled(!editable))
            {
                ImGui.SetNextItemWidth(Theme.Scaled(70));
                var changed = ImGui.InputInt("##sound-bind", ref bind, 0, 0);
                TimelineUi.TrackField(current, changed, changed ? TimelineUi.With(ev, BindField, Math.Clamp(bind, 0, byte.MaxValue)) : null);
            }
        }

        if (shown?.Model is { Sounds.Count: > 1 } several)
        {
            TimelineUi.Fact("Sound entry");
            var index = (int)values.GetValueOrDefault(TimelineSoundKey.SoundIndexField);
            using (ImRaii.Disabled(!editable))
            {
                ImGui.SetNextItemWidth(Theme.Scaled(70));
                var changed = ImGui.InputInt("##sound-index", ref index, 0, 0);
                var picked = Math.Clamp(index, 0, several.Sounds.Count - 1);
                // A pin names an alternative of the sound it was set on, never of another.
                TimelineUi.TrackField(current, changed, changed
                    ? TimelineUi.With(picked != sound ? ev with { Pin = null } : ev, TimelineSoundKey.SoundIndexField, picked)
                    : null);
            }
            TimelineUi.Tip($"This file has {several.Sounds.Count} sounds. Choose which one to play (starting from 0).");
        }

        TimelineUi.Fact("Lip sync");
        var lips = LipSyncLinks.LipsFor(current.Document, ev.Key);
        var state = LipSyncRows.State(lips != null, shown != null, shown?.Model, sound, LipSyncSource.Alternative(shown?.Ids ?? [], ev.Pin));
        if (lips != null)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Follows this sound.");
            ImGui.SameLine(0, Theme.Gap);
            if (ImGui.SmallButton("Go to lip sync"))
            {
                current.Select(lips.Key);
                current.Reveal(lips.Start);
            }
            return;
        }
        using (ImRaii.Disabled(!addLips || state == LipSyncRowState.Unreadable))
        {
            if (ImGui.SmallButton("Add lip sync"))
                current.AddLipSync(ev.Key);
        }
        TimelineUi.Tip(state == LipSyncRowState.Unreadable ? "This sound's format can't be read." : "Moves the mouth with this sound.");
    }

    /// <summary> End at playhead: cuts the sound off where the playhead is, when it can be cut and the playhead is inside what it plays. </summary>
    public void DrawEndAtPlayhead(TimelineEditor current, TimelineEvent ev, bool editable)
    {
        var cut = editable ? soundFiles.SoundCutOf(ev) : null;
        var edit = cut != null ? SoundCutEdits.EndAtPlayhead(cut, ev, current.Playhead) : null;
        using (ImRaii.Disabled(edit == null))
        {
            if (ImGui.Button("End at playhead") && cut != null && edit != null)
                current.SetSound(cut.Key, edit);
        }
        TimelineUi.Tip(edit != null ? "Cuts the sound off at the playhead."
            : cut == null ? "This sound can't be cut." : "Move the playhead inside the sound first.");
    }

    /// <summary> One bit of the position flags as a checkbox. </summary>
    private static void Flag(TimelineEditor current, TimelineEvent ev, bool editable, string label, long flags, long bit, string tooltip)
    {
        var set = (flags & bit) != 0;
        using (ImRaii.Disabled(!editable))
        {
            var changed = Lu.Checkbox(label, ref set);
            TimelineUi.TrackField(current, changed, changed ? TimelineUi.With(ev, PositionField, set ? flags | bit : flags & ~bit) : null);
        }
        TimelineUi.Tip(tooltip);
    }

    /// <summary> Ends the running sound edit once no control is active any more. </summary>
    public void EndEdit(TimelineEditor current)
    {
        if (!soundEditing || ImGui.IsAnyItemActive())
            return;
        soundEditing = false;
        current.EndFieldEdit();
    }

    /// <summary> Drops the running sound edit when the editor starts over with another document. </summary>
    public void ForgetEdit() => soundEditing = false;

    private void SetSoundEdit(TimelineEditor current, TimelineSoundKey key, TimelineSoundEdit edit)
    {
        if (!soundEditing)
        {
            current.BeginFieldEdit();
            soundEditing = true;
        }
        current.SetSound(key, edit);
    }

    /// <summary>
    /// The Sound file section under a sound event: what the file is, its volume, its alternatives
    /// with their chance, volume and length, listen buttons, adding, replacing and removing sounds, and
    /// More with the hearing range, channel and loop. A file whose sound isn't a one-shot or a random
    /// set, a locked event and a read-only timeline show it without controls.
    /// </summary>
    public void DrawFile(TimelineEditor current, TimelineEvent ev, bool editable)
    {
        filePanel.Track(ev.Key);
        if (session.Source is not { } loaded || TimelineSoundKey.Of(ev) is not { } key || !key.Path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) ||
            !AnimationDependencies.SafeGamePath(key.Path))
            return;
        ImGui.Spacing();
        if (!ImGui.CollapsingHeader("Sound file##sound-file", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        var read = soundFiles.SoundFor(key.Path, loaded);
        fileHost ??= new TimelineHost(soundFiles, pickers, SetSoundEdit);
        fileHost.Set(current, key, read, soundFiles.ShownSound(current.Document, key, loaded), editable);
        filePanel.Draw(fileHost, key, ev.Key);
    }

    /// <summary>
    /// The Sound file section's host: the sound as the document's edit leaves it, its changes through the editor's undo (one step
    /// while a control is held), and sounds added through the pickers.
    /// </summary>
    private sealed class TimelineHost(SoundFiles soundFiles, TimelinePickers pickers, Action<TimelineEditor, TimelineSoundKey, TimelineSoundEdit> setEdit)
        : ISoundFileHost
    {
        private TimelineEditor current = null!;
        private TimelineSoundKey key;
        private SoundFiles.SoundRead read = null!;

        public void Set(TimelineEditor editor, TimelineSoundKey sound, SoundFiles.SoundRead file, SoundFiles.SoundShown? shown, bool editable)
        {
            current = editor;
            key = sound;
            read = file;
            Shown = shown;
            Editable = editable;
        }

        public SoundFiles.SoundShown? Shown { get; private set; }
        public string? ReadError => read.Error;
        public ScdModel OriginalModel => soundFiles.OriginalModel(key.Path, Shown!.Original);
        public bool Editable { get; private set; }
        public string Origin => read.Imported ? "imported" : read.Resource?.ModDirectory != null ? "the mod's own" : "vanilla";
        public string? Hint => Origin == "the mod's own" ? "Saving in place changes the mod's file. A new mod gets a copy." : "Changes go into a copy of the file.";
        public bool LinksAvailable => pickers.LinksAvailable;
        public void SetEdit(TimelineSoundEdit edit) => setEdit(current, key, edit);
        public void AddSound(string? replaceId) => pickers.OpenSoundImport(new TimelineSoundTarget(key, replaceId));
        public void AddFromLink(string? replaceId) => pickers.OpenSoundLink(new TimelineSoundTarget(key, replaceId));
    }

    /// <summary>
    /// In a sound's panel, when it plays across a cut: cut its audio with the motion, or leave it whole. Across a repeat: play
    /// its audio again there, or let it play on. The same choice covers both.
    /// </summary>
    private void DrawSoundCutChoice(TimelineEditor current, TimelineEvent ev, bool editable)
    {
        var doc = current.Document;
        if (!soundFiles.CrossesCut(doc, ev, true))
            return;
        var repeat = soundFiles.CrossesRepeat(doc, ev, true);
        TimelineUi.Fact(repeat ? TimelineWindowViews.AcrossRepeat : "Across a cut");
        bool? choice = doc.SoundCuts.TryGetValue(ev.Key, out var cut) ? cut : null;
        var choices = repeat ? TimelineWindowViews.SoundRepeatChoices : TimelineWindowViews.SoundCutChoices;
        using (ImRaii.Disabled(!editable))
        {
            if (ImGui.RadioButton(choices[0], choice == true))
                current.SetSoundCut(ev.Key, true);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(repeat ? "Repeats the same section of audio on save so it stays in sync with the motion."
                    : "Cuts the same section of audio on save so it stays in sync with the motion.");
            ImGui.SameLine(0, Theme.Gap);
            if (ImGui.RadioButton(choices[1], choice == false))
                current.SetSoundCut(ev.Key, false);
        }
        if (choice == false)
            Lu.HintWrapped(repeat ? TimelineWindowViews.PlayOnNote : TimelineWindowViews.LeaveWholeNote);
        else if (choice == null)
            ImGui.TextColored(Theme.Warning, repeat ? TimelineWindowViews.CrossesRepeatTip : TimelineWindowViews.CrossesCutTip);
    }
}
