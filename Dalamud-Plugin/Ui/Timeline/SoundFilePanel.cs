using System.Globalization;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// What <see cref="SoundFilePanel"/> draws and where its changes go: the Timeline's sound inspector (the document and its undo) or
/// the Sound library window (its pending changes).
/// </summary>
internal interface ISoundFileHost
{
    /// <summary>The sound as its edit leaves it; null while its file is read.</summary>
    SoundFiles.SoundShown? Shown { get; }
    /// <summary>Why the file couldn't be read, while <see cref="Shown"/> is null.</summary>
    string? ReadError { get; }
    /// <summary>The model of the file as read; asked only once <see cref="Shown"/> has a model.</summary>
    ScdModel OriginalModel { get; }
    bool Editable { get; }
    /// <summary>Where the file comes from, for the summary line: "vanilla", "the mod's own".</summary>
    string Origin { get; }
    /// <summary>A line under the summary about where changes go; null for none.</summary>
    string? Hint { get; }
    bool LinksAvailable { get; }
    void SetEdit(TimelineSoundEdit edit);
    /// <summary>Audio files to add to the set, or one to put in place of the alternative <paramref name="replaceId"/>.</summary>
    void AddSound(string? replaceId);
    /// <summary>The audio from a link, added to the set or put in place of the alternative <paramref name="replaceId"/>.</summary>
    void AddFromLink(string? replaceId);
}

/// <summary>
/// A sound file's controls: what the file is, its volume, its alternatives with their chance, volume and length, listen buttons,
/// adding, replacing and removing sounds, and More with the hearing range, channel and loop. The Timeline's Sound file section and the
/// Sound library window draw it. A sound that isn't a one-shot or a random set, and a host that isn't editable, show it without controls.
/// </summary>
internal sealed class SoundFilePanel(GameSoundPlayer? soundPlayer)
{
    // The sound playing in game for a listen button, why the last one couldn't, and what they are for.
    private Task? listening;
    private string? listenError;
    private string? listenScope;
    // The Volume slider's dB while it is dragged: the edit (and the audio rework) waits for its release.
    private (TimelineSoundKey Key, float Db)? heldDb;
    // The cut's fields while one is dragged or typed in: the edit (and the audio rework) waits for its release.
    private (TimelineSoundKey Key, float From, float To, float Fade)? heldCut;

    /// <summary> Drops a listen's error and the play still running. </summary>
    public void Forget() => ForgetListen(null);

    /// <summary> Drops the last listen's error and the play still running when they belong to another <paramref name="scope"/>, and takes in a play that ended. </summary>
    public void Track(string scope)
    {
        if (listenScope != scope)
            ForgetListen(scope);
        PollListen();
    }

    private void ForgetListen(string? scope)
    {
        listenScope = scope;
        listenError = null;
        listening = null;
    }

    /// <summary> Sound <paramref name="key"/>'s controls; listens belong to <paramref name="idScope"/> (an event, a library file). </summary>
    public void Draw(ISoundFileHost host, TimelineSoundKey key, string idScope)
    {
        Track(idScope);
        var shown = host.Shown;
        if (shown == null)
        {
            if (host.ReadError != null)
                Lu.HintWrapped("Could not read the sound file. " + host.ReadError);
            else
            {
                Lu.Spinner();
                ImGui.SameLine(0, Theme.Gap);
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Theme.Muted, "Reading the sound");
            }
            return;
        }
        if (shown.Model is not { } model || SoundFiles.EditOf(shown) is not { } edit)
        {
            Lu.HintWrapped("Could not read the sound file. " + shown.Error);
            return;
        }
        // While the volume is changed or the sound cut, the shown file is the one before: its controls wait for the new one.
        var editable = host.Editable && !shown.Working;
        var target = model.Sounds[key.Sound];
        var random = target.Type == ScdSound.GroupRandom;
        var oneShot = target.Type == ScdSound.Normal && target.Entries.Count == 1;
        var changes = editable && (random || target.Type == ScdSound.Normal);
        var problem = soundPlayer == null ? "Sound playback isn't available." : soundPlayer.Problem;

        // The shown lengths: already the cut ones while a cut is dragged or written.
        var seconds = shown.Seconds.IsDefaultOrEmpty
            ? target.Entries.Select(e => e.Audio >= 0 && e.Audio < model.Audio.Count ? model.Audio[e.Audio].Seconds : 0).DefaultIfEmpty(0).ToArray()
            : [.. shown.Seconds];
        double? uncut = SoundTrim.IsSet(edit) && !shown.FullSeconds.IsDefaultOrEmpty ? shown.FullSeconds.Max() : null;
        ListenButton("##sound-listen-all", shown.Error == null ? "Play the whole sound in game with your changes." : shown.Error, problem,
            shown.Error == null && !shown.Working, () => TimelineListen.Whole(shown.Bytes, key.Sound));
        ImGui.SameLine(0, Theme.Gap);
        if (shown.Working)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, shown.Cutting ? "Cutting the sound" : "Changing the volume");
        }
        else
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, TimelineWindowViews.SoundSummary(target.Type, target.Entries.Count, seconds.Min(), seconds.Max(), host.Origin, uncut));
        }
        if (host.Hint is { } hint)
            Lu.HintWrapped(hint);
        if (shown.Error != null)
            Wrapped(Theme.Error, shown.Error);
        if (listenError != null)
            Wrapped(Theme.Error, listenError);

        using (var settings = ImRaii.Table("##sound-file-volume", 2, ImGuiTableFlags.SizingFixedFit))
        {
            if (settings.Success)
            {
                ImGui.TableSetupColumn("##sound-name", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##sound-value", ImGuiTableColumnFlags.WidthStretch);
                TimelineUi.Fact("Volume");
                // Where the audio can't be reworked, the dB goes into the file's own volume field, which stops at 2.0. The file as read
                // decides, as in the write: a loop ticked here doesn't stop the rework.
                var block = ScdGain.Problem(host.OriginalModel, key.Sound);
                var max = block != null ? ScdGain.HeaderMaxDb(shown.OriginalVolume) : ScdGain.MaxDb;
                var db = Math.Min(max, heldDb is { } held && held.Key == key ? held.Db
                    : ScdGain.ShownDb(TimelineSoundEdits.GainDb(edit), edit.Volume, shown.OriginalVolume));
                using (ImRaii.Disabled(!editable))
                {
                    ImGui.SetNextItemWidth(-1);
                    if (ImGui.SliderFloat("##sound-volume", ref db, ScdGain.MinDb, max, db == 0 ? "%.1f dB" : "%+.1f dB", ImGuiSliderFlags.AlwaysClamp))
                        heldDb = (key, Math.Clamp(MathF.Round(db / ScdGain.StepDb) * ScdGain.StepDb, ScdGain.MinDb, max));
                    if (ImGui.IsItemDeactivatedAfterEdit() && heldDb is { } done && done.Key == key)
                    {
                        heldDb = null;
                        host.SetEdit(edit with { Volume = null, VolumeDb = done.Db == 0 ? null : done.Db, Gain = null });
                    }
                    else if (!ImGui.IsItemActive() && heldDb is { } stale && stale.Key == key)
                        heldDb = null;
                }
                TimelineUi.Tip(block is { } blocked ? ScdGain.BlockTip(blocked, max) : "Overall volume for the sound. Ctrl+click to type.");
                DrawCut(host, key, shown, edit, changes);
            }
        }

        DrawAlternatives(host, key, shown, model, edit, changes, random, problem);

        if (random && !edit.Custom)
        {
            // The game plays only the first 16; the rest's chances play nothing.
            var shares = shown.Ids.Select(id => edit.Alternatives.FirstOrDefault(a => a.Id == id)?.Share ?? 0).ToArray();
            var sum = shares.Take(ScdEdits.MaxPlayedSounds).Sum();
            var pastShare = shares.Skip(ScdEdits.MaxPlayedSounds).Sum();
            Wrapped(sum + pastShare > 100 ? Theme.Error : TimelineWindowViews.ChanceFooterWarns(sum, pastShare) ? Theme.Warning : Theme.Muted,
                TimelineWindowViews.ChanceFooter(sum, pastShare));
        }
        else if (random)
            Lu.HintWrapped("These chances follow the file's own rules. Even chances replaces them.");
        if (changes)
        {
            var full = target.Entries.Count >= ScdEdits.MaxPlayedSounds || !TimelineWindowViews.SoundsFit(edit, 1);
            using (ImRaii.Disabled(!random && !oneShot || full))
            {
                if (ImGui.Button("Add sound"))
                    host.AddSound(null);
            }
            TimelineUi.Tip(full ? TimelineWindowViews.SetFullTip : oneShot ? "Turns this into a random set." : "Adds audio or video files to the set.");
            if (host.LinksAvailable)
            {
                ImGui.SameLine();
                using (ImRaii.Disabled(!random && !oneShot || full))
                {
                    if (ImGui.Button("Add from link"))
                        host.AddFromLink(null);
                }
                TimelineUi.Tip(full ? TimelineWindowViews.SetFullTip : oneShot ? "Turns this into a random set." : "Adds the audio from a YouTube link as another sound.");
            }
            if (random)
            {
                ImGui.SameLine();
                if (ImGui.Button("Even chances"))
                {
                    var even = TimelineWindowViews.EvenShares(shown.Ids.Length);
                    host.SetEdit(edit with
                    {
                        Custom = false,
                        Alternatives = [.. edit.Alternatives.Select(a => a with { Share = shown.Ids.IndexOf(a.Id) is >= 0 and var at ? even[at] : 0 })],
                    });
                }
                TimelineUi.Tip("Gives every sound the same chance.");
            }
            ImGui.SameLine();
            if (ImGui.Button("Match lengths"))
                host.SetEdit(edit with
                {
                    Alternatives = [.. edit.Alternatives.Select(a => shown.Ids.IndexOf(a.Id) is >= 0 and var at
                        ? a with { WaitMs = MatchMs(shown, model, target.Entries[at].Audio, at) } : a)],
                });
            TimelineUi.Tip("Matches each sound's track length to its audio.");
        }
        DrawSoundMore(host, key, model, target, edit, editable);
    }

    /// <summary>
    /// The cut's rows in the volume table: the part of the file that plays, from and to, and its fade out, with Full length to undo them.
    /// Each field waits for its release before changing the edit. A sound that can't be cut shows them greyed out with the reason.
    /// </summary>
    private void DrawCut(ISoundFileHost host, TimelineSoundKey key, SoundFiles.SoundShown shown, TimelineSoundEdit edit, bool changes)
    {
        var longest = shown.FullSeconds.IsDefaultOrEmpty ? 0 : shown.FullSeconds.Max();
        if (longest <= 0)
            return;
        var problem = SoundTrim.Problem(host.OriginalModel, key.Sound);
        var tip = problem ?? "The part of the file that plays. Ctrl+click to type.";
        var held = heldCut is { } kept && kept.Key == key
            ? kept
            : (Key: key, From: edit.PlayFrom ?? 0, To: edit.PlayTo ?? (float)longest, Fade: edit.FadeOut ?? 0);
        var max = (float)longest;
        var done = false;
        var active = false;
        TimelineUi.Fact("Plays");
        using (ImRaii.Disabled(!changes || problem != null))
        {
            var from = held.From;
            ImGui.SetNextItemWidth(Theme.Scaled(60));
            if (ImGui.DragFloat("##play-from", ref from, .01f, 0, max, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                heldCut = held = held with { From = from };
            done |= ImGui.IsItemDeactivatedAfterEdit();
            active |= ImGui.IsItemActive();
            TimelineUi.Tip(tip);
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "to");
            ImGui.SameLine(0, Theme.Gap);
            var to = held.To;
            ImGui.SetNextItemWidth(Theme.Scaled(60));
            if (ImGui.DragFloat("##play-to", ref to, .01f, 0, max, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                heldCut = held = held with { To = to };
            done |= ImGui.IsItemDeactivatedAfterEdit();
            active |= ImGui.IsItemActive();
            TimelineUi.Tip(tip);
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Muted, "s");
        }
        TimelineUi.Fact("Fade out");
        using (ImRaii.Disabled(!changes || problem != null))
        {
            var fade = held.Fade;
            ImGui.SetNextItemWidth(Theme.Scaled(60));
            if (ImGui.DragFloat("##fade-out", ref fade, .01f, 0, max, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                heldCut = held = held with { Fade = fade };
            done |= ImGui.IsItemDeactivatedAfterEdit();
            active |= ImGui.IsItemActive();
            TimelineUi.Tip(problem ?? "Fades the sound out before it ends.");
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Muted, "s");
            if (SoundTrim.IsSet(edit))
            {
                ImGui.SameLine(0, Theme.Gap);
                if (ImGui.SmallButton("Full length"))
                {
                    heldCut = null;
                    host.SetEdit(SoundTrim.Without(edit)!);
                    return;
                }
                TimelineUi.Tip("Plays the full file without a fade.");
            }
        }
        if (done && heldCut is { } changed && changed.Key == key)
        {
            heldCut = null;
            host.SetEdit(SoundTrim.Clamp(edit with { PlayFrom = changed.From, PlayTo = changed.To, FadeOut = changed.Fade }, shown.FullSeconds));
        }
        else if (!active && heldCut is { } stale && stale.Key == key)
            heldCut = null;
    }

    /// <summary>
    /// The wait that matches alternative <paramref name="at"/>'s audio: with a cut, its length before the cut (which the write takes as
    /// "match the audio", so it follows later cuts), else the audio's own.
    /// </summary>
    internal static int MatchMs(SoundFiles.SoundShown shown, ScdModel model, int audio, int at) =>
        SoundTrim.IsSet(shown.Edit) && at >= 0 && at < shown.FullSeconds.Length && shown.FullSeconds[at] > 0
            ? (int)Math.Ceiling(shown.FullSeconds[at] * 1000)
            : ScdEdits.AudioMilliseconds(model, audio);

    /// <summary> The alternatives table: listen, number, length, chance (or raw limits), volume, an ends-early mark and a row menu. </summary>
    private void DrawAlternatives(ISoundFileHost host, TimelineSoundKey key, SoundFiles.SoundShown shown, ScdModel model, TimelineSoundEdit edit,
        bool changes, bool random, string? problem)
    {
        var target = model.Sounds[key.Sound];
        var columns = edit.Custom && random ? 8 : 7;
        using var table = ImRaii.Table("##sound-alternatives", columns, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg);
        if (!table.Success)
            return;
        ImGui.TableSetupColumn("##listen", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Length", ImGuiTableColumnFlags.WidthFixed);
        if (edit.Custom && random)
        {
            ImGui.TableSetupColumn("Limit", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("Order", ImGuiTableColumnFlags.WidthFixed);
        }
        else
            ImGui.TableSetupColumn("Chance", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Volume", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("##ends", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("##menu", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableHeadersRow();
        for (var i = 0; i < shown.Ids.Length && i < target.Entries.Count; i++)
        {
            using var id = ImRaii.PushId(i);
            var entry = target.Entries[i];
            var alternative = edit.Alternatives.FirstOrDefault(a => a.Id == shown.Ids[i]);
            var row = i;
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ListenButton("##listen", "Play only this sound in game.", problem, !shown.Working, () => TimelineListen.Row(shown.Bytes, key.Sound, row));
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted((i + 1).ToString(CultureInfo.InvariantCulture));
            ImGui.TableNextColumn();
            var audioMs = ScdEdits.AudioMilliseconds(model, entry.Audio);
            // The shown length, already the cut one while a cut is dragged, and the length before the cut beside it.
            var length = i < shown.Seconds.Length ? shown.Seconds[i] : audioMs / 1000.0;
            ImGui.TextUnformatted(TimelineWindowViews.SoundLengthText(length, i < shown.FullSeconds.Length ? shown.FullSeconds[i] : length));
            if (random && i >= ScdEdits.MaxPlayedSounds)
            {
                // The game never plays it, so it has no chance to set (Even chances gives it 0).
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Theme.Warning, TimelineWindowViews.NeverPlaysText);
                TimelineUi.Tip(TimelineWindowViews.NeverPlaysTip);
                if (edit.Custom)
                    ImGui.TableNextColumn();
            }
            else if (edit.Custom && random)
            {
                ImGui.TableNextColumn();
                var limit = (int)(alternative?.Limit ?? entry.Limit);
                using (ImRaii.Disabled(!changes || alternative == null))
                {
                    ImGui.SetNextItemWidth(Theme.Scaled(55));
                    if (ImGui.InputInt("##limit", ref limit, 0, 0) && alternative != null)
                        host.SetEdit(Changed(edit, alternative with { Limit = (short)Math.Clamp(limit, short.MinValue, short.MaxValue) }));
                }
                ImGui.TableNextColumn();
                var order = (int)(alternative?.Order ?? entry.Order);
                using (ImRaii.Disabled(!changes || alternative == null))
                {
                    ImGui.SetNextItemWidth(Theme.Scaled(45));
                    if (ImGui.InputInt("##order", ref order, 0, 0) && alternative != null)
                        host.SetEdit(Changed(edit, alternative with { Order = (short)Math.Clamp(order, short.MinValue, short.MaxValue) }));
                }
            }
            else
            {
                ImGui.TableNextColumn();
                if (random)
                {
                    var share = alternative?.Share ?? 0;
                    using (ImRaii.Disabled(!changes || alternative == null))
                    {
                        ImGui.SetNextItemWidth(Theme.Scaled(70));
                        if (ImGui.InputInt("##chance", ref share, 0, 0, default, ImGuiInputTextFlags.CharsDecimal) && alternative != null)
                            host.SetEdit(Changed(edit, alternative with { Share = Math.Clamp(share, 0, 100) }));
                    }
                    TimelineUi.Tip("Chance for this sound to play, as a percentage.");
                }
                else
                    ImGui.TextColored(Theme.Muted, "Always");
            }
            ImGui.TableNextColumn();
            // Against the loudest sound of the file as read: a set whose tracks are all at 20 shows 100% each.
            var top = ScdEdits.TopTrackVolume(host.OriginalModel, key.Sound);
            var volume = (int)MathF.Round(Math.Min(1, alternative != null ? TimelineSoundEdits.RowVolume(host.OriginalModel, key.Sound, alternative)
                : ScdEdits.TrackVolume(model, entry.Track) / top) * 100);
            using (ImRaii.Disabled(!changes || alternative == null || entry.Track < 0))
            {
                ImGui.SetNextItemWidth(-1);
                if (ImGui.SliderInt("##volume", ref volume, 0, 100, "%d%%", ImGuiSliderFlags.AlwaysClamp) && alternative != null)
                    host.SetEdit(Changed(edit, alternative with { Volume = volume / 100f * top }));
            }
            TimelineUi.Tip("Volume for this individual sound. Ctrl+click to type.");
            ImGui.TableNextColumn();
            var wait = ScdEdits.Wait(model, entry.Track);
            if (wait > 0 && wait < audioMs)
            {
                ImGui.AlignTextToFramePadding();
                Lu.Icon(FontAwesomeIcon.ExclamationTriangle, Theme.Warning);
                TimelineUi.Tip(TimelineWindowViews.EndsEarlyTip(wait, audioMs));
            }
            ImGui.TableNextColumn();
            if (!changes || alternative == null)
                continue;
            if (Lu.GhostIconButton("##row-menu", FontAwesomeIcon.EllipsisV, "More options for this sound"))
                ImGui.OpenPopup("##sound-row");
            using var popup = ImRaii.Popup("##sound-row");
            if (!popup.Success)
                continue;
            if (ImGui.MenuItem("Replace with audio file"))
                host.AddSound(alternative.Id);
            if (host.LinksAvailable && ImGui.MenuItem("Replace with link"))
                host.AddFromLink(alternative.Id);
            if (ImGui.MenuItem("Match length", "", false, entry.Track >= 0))
                host.SetEdit(Changed(edit, alternative with { WaitMs = MatchMs(shown, model, entry.Audio, i) }));
            // SetSound unpins the events that always played it, in the same undo step.
            if (ImGui.MenuItem("Remove", "", false, random && shown.Ids.Length > 1))
                host.SetEdit(edit with { Alternatives = [.. edit.Alternatives.Where(a => a.Id != alternative.Id)] });
        }
    }

    /// <summary> More: the hearing range of a Point layout, the channel and the loop switch, for any sound. </summary>
    private static void DrawSoundMore(ISoundFileHost host, TimelineSoundKey key, ScdModel model, ScdModelSound target, TimelineSoundEdit edit, bool editable)
    {
        if (!ImGui.CollapsingHeader("More##sound-more"))
            return;
        using var table = ImRaii.Table("##sound-more", 2, ImGuiTableFlags.SizingFixedFit);
        if (!table.Success)
            return;
        ImGui.TableSetupColumn("##more-name", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("##more-value", ImGuiTableColumnFlags.WidthStretch);
        using var disabled = ImRaii.Disabled(!editable);
        if (model.MaxRange(key.Sound) is { } near && model.MinRange(key.Sound) is { } far)
        {
            TimelineUi.Fact("Full volume within");
            ImGui.SetNextItemWidth(Theme.Scaled(110));
            if (ImGui.InputFloat("##sound-near", ref near, 0, 0, "%.1f") && float.IsFinite(near))
                host.SetEdit(edit with { FullWithin = Math.Clamp(near, .1f, Math.Max(.1f, far)), SilentPast = far });
            TimelineUi.Tip("Distance from the camera where the sound stays at full volume.");
            TimelineUi.Fact("Silent past");
            ImGui.SetNextItemWidth(Theme.Scaled(110));
            if (ImGui.InputFloat("##sound-far", ref far, 0, 0, "%.1f") && float.IsFinite(far))
                host.SetEdit(edit with { FullWithin = near, SilentPast = Math.Max(far, near) });
            TimelineUi.Tip("Distance from the camera where the sound fades out completely.");
        }
        TimelineUi.Fact("Channel");
        var bus = edit.Bus ?? target.Bus;
        ImGui.SetNextItemWidth(Math.Min(Theme.Scaled(170), ImGui.GetContentRegionAvail().X));
        using (var combo = ImRaii.Combo("##sound-channel", TimelineWindowViews.ChannelName(bus)))
        {
            var options = TimelineWindowViews.KnownChannels.Contains(bus) ? TimelineWindowViews.KnownChannels : [bus, .. TimelineWindowViews.KnownChannels];
            if (combo.Success)
            {
                foreach (var option in options)
                    if (ImGui.Selectable(TimelineWindowViews.ChannelName(option), option == bus) && option != bus)
                        host.SetEdit(edit with { Bus = option });
            }
            else if (LinkUi.ComboWheel.Scroll(options, bus, out var picked))
                host.SetEdit(edit with { Bus = picked });
        }
        TimelineUi.Tip("Which game volume slider controls this sound.");
        TimelineUi.Fact("Loop");
        var loops = edit.Loop ?? (target.Attributes & ScdSound.LoopAttribute) != 0;
        using (ImRaii.Disabled(target.Type == ScdSound.Empty))
        {
            if (ImGui.Checkbox("##sound-loop", ref loops))
                host.SetEdit(edit with { Loop = loops });
        }
        TimelineUi.Tip("Loops the sound, and sets each audio file to loop from start to end.");
    }

    /// <summary> <paramref name="edit"/> with <paramref name="alternative"/> in place of the one with its id. </summary>
    private static TimelineSoundEdit Changed(TimelineSoundEdit edit, TimelineSoundAlternative alternative) =>
        edit with { Alternatives = [.. edit.Alternatives.Select(a => a.Id == alternative.Id ? alternative : a)] };

    /// <summary> A listen button: plays <paramref name="bytes"/>' sound 0 in game; disabled with the reason when it can't. </summary>
    private void ListenButton(string id, string tooltip, string? problem, bool allowed, Func<byte[]> bytes)
    {
        var busy = listening is { IsCompleted: false };
        if (Lu.IconButton(id, FontAwesomeIcon.VolumeUp, problem ?? tooltip, problem == null && allowed && !busy) && soundPlayer is { } player)
        {
            listenError = null;
            try { listening = player.PlayAsync(bytes(), CancellationToken.None); }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException or ArgumentException)
            {
                listenError = e.Message;
            }
        }
    }

    private void PollListen()
    {
        if (listening is not { IsCompleted: true } task)
            return;
        listening = null;
        if (task.IsFaulted)
            listenError = "Could not play the sound. " + TimelineSession.ErrorText(task.Exception);
    }

    private static void Wrapped(System.Numerics.Vector4 colour, string text)
    {
        using var wrap = ImRaii.TextWrapPos(0);
        ImGui.TextColored(colour, text);
    }
}
