using System.Buffers.Binary;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Sounds across cuts: which spans of a sound's audio a cut takes out so it stays in step with the
/// motion, and the per-sound choice to cut it or leave it whole.
/// </summary>
internal static class SoundCutFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Spans(check);
        Audio(check, reject);
        Trims(check);
        Bake(check);
        Repeats(check);
    }

    private static void Trims(Action<bool, string> check)
    {
        const int rate = 8000;
        var level = new AudioClip(Enumerable.Repeat(.5f, rate * 2).ToArray(), rate, 1);       // two seconds at 0.5
        var fade = (int)Math.Round(rate * ScdAudioCut.FadeSeconds);
        check(ReferenceEquals(ScdAudioCut.Trim(level, 0, null, 0), level) && ReferenceEquals(ScdAudioCut.Trim(level, 0, 5, 0), level) &&
              ReferenceEquals(ScdAudioCut.Trim(level, -1, null, 0), level), "a cut at or past the clip's edges leaves it as it is");
        var cut = ScdAudioCut.Trim(level, .5, 1.5, 0);
        check(cut.Frames == rate && level.Samples.All(s => s == .5f), "a cut keeps the frames between its ends, and the clip stays whole");
        check(cut.Samples[0] == 0 && cut.Samples[fade / 2] > 0 && cut.Samples[fade / 2] < .5f && cut.Samples[fade] == .5f, "a cut start fades in over 10 ms");
        check(cut.Samples[^1] < 1e-6f && cut.Samples[rate - fade - 1] == .5f && cut.Samples[rate - fade] < .5f, "a cut end fades out over 10 ms to silence");
        var start = ScdAudioCut.Trim(level, .5, null, 0);
        check(start.Frames == rate * 3 / 2 && start.Samples[^1] == .5f, "a start cut alone doesn't fade the end");

        // A one-second fade of the natural end: the length stays, the energy over it drops to the raised cosine's 3/8.
        var faded = ScdAudioCut.Trim(level, 0, null, 1);
        double Energy(float[] s, int from, int count) => s.Skip(from).Take(count).Sum(v => (double)v * v) / count;
        var ratio = Energy(faded.Samples, rate, rate) / Energy(faded.Samples, 0, rate);
        check(faded.Frames == level.Frames && faded.Samples[0] == .5f && faded.Samples[rate - 1] == .5f && Math.Abs(ratio - .375) < .01,
            "a fade out keeps the length and its energy drops");
        check(faded.Samples[^1] < 1e-6f && Math.Abs(faded.Samples[rate + rate / 2 - 1] - .25f) < 1e-3f &&
              Enumerable.Range(rate, rate - 1).All(i => faded.Samples[i + 1] <= faded.Samples[i]), "the fade is a raised cosine, falling to silence");
        check(ScdAudioCut.Trim(level, 0, 1, .5).Frames == rate && ScdAudioCut.Trim(level, 0, null, 9) is { Frames: rate * 2 } all &&
              Math.Abs(all.Samples[rate - 1] - .25f) < 1e-3f, "a fade is at most what plays");

        var stereo = new AudioClip([.. Enumerable.Range(0, rate * 4).Select(i => (float)(i % 2))], rate, 2);
        var both = ScdAudioCut.Trim(stereo, .5, 1, 0);
        check(both.Channels == 2 && both.Frames == rate / 2 && both.Samples[fade * 2] == 0 && both.Samples[fade * 2 + 1] == 1, "stereo keeps its channels");

        string? Refusal(Action action)
        {
            try { action(); }
            catch (InvalidDataException e) { return e.Message; }
            return null;
        }
        check(Refusal(() => ScdAudioCut.Trim(level, 2, null, 0)) is not null && Refusal(() => ScdAudioCut.Trim(level, 1, .5, 0)) is not null, "a cut that leaves nothing is refused");
    }

    private static void Repeats(Action<bool, string> check)
    {
        var doc = new TimelineDocument(130, 100, null, [], 1) { Cuts = new MotionCuts(100, [new(0, 60), new(30, 60), new(60, 100)], [MotionJoin.ForCut, new MotionJoin(0, JoinPlacement.Centered)]) };
        var spans = TimelineSoundCuts.Spans(doc, 30, 3);
        check(spans is [{ At: 1, Seconds: -1, From: 0 }], "a sound across a repeat plays the repeated second again");
        check(TimelineSoundCuts.Spans(doc, 45, 3).SequenceEqual([new TimelineAudioSpan(.5, -1, -.5)]), "a sound starting inside the repeated frames plays again from before its start");
        check(TimelineSoundCuts.Spans(doc with { Cuts = new MotionCuts(100, [new(0, 100), new(0, 40)], [MotionJoin.ForCut]), Length = 140 }, 0, 4).All(s => s.Seconds < 0), "an appended copy is a repeat, not a trimmed end");
        check(!TimelineSoundCuts.EndTrimmed(new MotionCuts(100, [new(0, 100), new(0, 40)], [MotionJoin.ForCut])), "an appended copy doesn't trim the end");
        // Clips play at 8000 Hz or more.
        const int rate = 8000;
        var clip = new AudioClip([.. Enumerable.Range(0, rate * 3).Select(i => (float)i)], rate, 1);
        var grown = ScdAudioCut.Cut(clip, [new TimelineAudioSpan(2, -1, 1)]);
        check(grown.Samples.Length == rate * 4 && grown.Samples[rate * 4 - 1] == rate * 3 - 1, "playing a second again grows the audio by a second");

        // The end: the source's end must play somewhere, and a blend part's frames are only a count.
        var trimmed = new MotionCuts(100, [new(0, 60), new(30, 60)], [MotionJoin.ForCut]);
        check(TimelineSoundCuts.EndTrimmed(trimmed) && TimelineSoundCuts.EndTrimmed(new MotionCuts(100, [new(0, 50), new(0, 40)], [MotionJoin.ForCut])) &&
              TimelineSoundCuts.EndTrimmed(new MotionCuts(100, [new(0, 40), new(40, 100, Blend: true), new(50, 60)], [MotionJoin.ForCut, MotionJoin.ForCut])) &&
              !TimelineSoundCuts.EndTrimmed(MotionCuts.WholeOf(100)), "the end is trimmed when no motion part reaches the source's end");
        check(TimelineSoundCuts.Spans(doc with { Length = 90, Cuts = trimmed }, 0, 10).SequenceEqual([new TimelineAudioSpan(2, -1, 1), new TimelineAudioSpan(3, double.PositiveInfinity)]),
            "a repeat with the end trimmed plays its second again, then cuts the tail");

        // An even stretch: the repeated frames play for their output time.
        check(TimelineSoundCuts.Spans(doc with { Length = 260 }, 0, 10).SequenceEqual([new TimelineAudioSpan(4, -2, 2)]), "a repeat on a stretched clip plays again what the output played");

        // In order with the removals, each counted in the audio the ones before it left.
        var mixed = new MotionCuts(100, [new(0, 40), new(50, 60), new(50, 60), new(60, 100)], [MotionJoin.ForCut, MotionJoin.ForCut, new MotionJoin(0, JoinPlacement.Centered)]);
        check(TimelineSoundCuts.Spans(doc with { Length = 100, Cuts = mixed }, 0, 10).SequenceEqual([new TimelineAudioSpan(40 / 30.0, 10 / 30.0), new TimelineAudioSpan(50 / 30.0, -10 / 30.0, 50 / 30.0)]),
            "removals and repeats come in order");
        // The audio each repeat adds lets a sound reach the next one.
        var twice = new MotionCuts(100, [new(0, 30), new(0, 30), new(0, 30)], [MotionJoin.ForCut, MotionJoin.ForCut]);
        check(TimelineSoundCuts.Spans(doc with { Length = 90, Cuts = twice }, 0, 1.5).SequenceEqual([new TimelineAudioSpan(1, -1), new TimelineAudioSpan(2, -1), new TimelineAudioSpan(3, double.PositiveInfinity)]),
            "a sound reaches the next repeat on the audio the last one added");
        check(TimelineSoundCuts.Spans(doc, 30, .5).IsEmpty && TimelineSoundCuts.Spans(doc, 60, 10).IsEmpty, "sounds ending before a repeat or starting after it don't cross it");

        // A blend part between a part and its repeat: the audio is back at the repeat's first frame as the blend ends.
        var acrossBlend = new MotionCuts(100, [new(0, 60), new(60, 72, Blend: true), new(30, 100)], [MotionJoin.ForCut, MotionJoin.ForCut]);
        check(TimelineSoundCuts.Spans(doc with { Length = 142, Cuts = acrossBlend }, 0, 10).SequenceEqual([new TimelineAudioSpan(2, -42 / 30.0, 18 / 30.0)]),
            "a sound across a blend into a repeat plays again what the blend's frames don't cover");
        // In order, a blend longer than its gap repeats nothing: the sound plays on, as it does today.
        var longBlend = new MotionCuts(100, [new(0, 40), new(40, 70, Blend: true), new(60, 100)], [MotionJoin.ForCut, MotionJoin.ForCut]);
        var longDoc = doc with { Length = 110, Cuts = longBlend };
        check(TimelineSoundCuts.Spans(longDoc, 0, 10).IsEmpty, "a long blend between parts in order plays nothing again");

        var song = CutEditsFixture.Find(CutEditsFixture.Doc(100), "t2")! with { Start = 0 };
        check(TimelineSoundCuts.CrossesRepeat(doc, song, 10) && !TimelineSoundCuts.CrossesRepeat(doc, song, 1) && !TimelineSoundCuts.CrossesRepeat(longDoc, song, 10) &&
              !TimelineSoundCuts.CrossesRepeat(CutEdits.RemoveRange(CutEditsFixture.Doc(100), 40, 60, out _), song, 10) && TimelineSoundCuts.Crosses(doc, song, 10),
            "only a span that plays audio again crosses a repeat, and that crosses a cut too");

        // The audio: the insert fades in over what would have played on, and what follows carries on from there.
        var ramp = clip;
        var fade = (int)(rate * ScdAudioCut.FadeSeconds);
        var again = ScdAudioCut.Cut(ramp, [new TimelineAudioSpan(2, -1, 1)]).Samples;
        check(again[rate * 2 - 1] == rate * 2 - 1 && again[rate * 2 + fade] == rate + fade && again[rate * 3 - 1] == rate * 2 - 1 && again[rate * 3] == rate * 2,
            "the repeated second plays whole after its fade, and the audio goes on from where it left");
        var mix = again[rate * 2 + fade / 2];
        check(mix > rate + fade / 2 && mix < rate * 2 + fade / 2, "the repeat's start crossfades with what would have played on");
        // A repeat reaching before the sound's start: silence where the sound hadn't started, then what there is, so what follows stays in step.
        var early = ScdAudioCut.Cut(ramp, [new TimelineAudioSpan(.5, -1, -.5)]).Samples;
        var half = rate / 2;
        check(early.Length == rate * 4 && early[half + fade] == 0 && early[rate - 1] == 0 && early[rate + 1] == 1 && early[rate * 3 / 2 - 1] == half - 1 &&
              early[rate * 3 / 2] == half, "a repeat reaching before the sound's start opens with silence and keeps its length");
        var fadingOut = early[half + fade / 2];
        check(fadingOut > 0 && fadingOut < half + fade / 2, "the audio that would have played on fades out into the silence");
        var start = ScdAudioCut.Cut(ramp, [new TimelineAudioSpan(0, -1, -1)]).Samples;
        check(start.Length == rate * 4 && start[fade] == 0 && start[rate - 1] == 0 && start[rate + 1] == 1, "a repeat at the sound's very start plays a silent second");
        var atEnd = ScdAudioCut.Cut(ramp, [new TimelineAudioSpan(3, -1, 2)]).Samples;
        check(atEnd.Length == rate * 4 && atEnd[rate * 3] == rate * 2, "a repeat at the audio's end has nothing to fade from");
        var stereo = new AudioClip([.. Enumerable.Range(0, rate * 6).Select(i => (float)i)], rate, 2);
        var both = ScdAudioCut.Cut(stereo, [new TimelineAudioSpan(2, -1, 1)]);
        check(both.Frames == rate * 4 && both.Samples[(rate * 3 - 1) * 2] == (rate * 2 - 1) * 2 && both.Samples[(rate * 3 - 1) * 2 + 1] == (rate * 2 - 1) * 2 + 1, "stereo keeps its channels");
        var shorter = ScdAudioCut.Cut(ramp, [new TimelineAudioSpan(1, -.5, .5), new TimelineAudioSpan(2, 1)]);
        check(shorter.Frames == rate * 5 / 2, "a removal counts in the audio a repeat before it grew");

        // Play it again after a cut: [0,30) [50,100) on to 160 plays the sound's first second again at 80, then from 50 on.
        var cutFirst = CutEdits.PlayOn(CutEdits.RemoveRange(CutEditsFixture.Doc(100), 30, 50, out _), 160, out _);
        var longRamp = new AudioClip([.. Enumerable.Range(0, rate * 10).Select(i => (float)i)], rate, 1);
        var playedOn = ScdAudioCut.Cut(longRamp, TimelineSoundCuts.Spans(cutFirst, 0, 10)).Samples;
        float At(double frame) => playedOn[(int)Math.Round(frame / TimelineDocument.Fps * rate)];
        // Each span's place rounds to a whole sample, so the length may be a sample off.
        check(CutEdits.CutsOf(cutFirst).Parts.Length == 4 && Math.Abs(playedOn.Length - rate * 12) <= 2 && Math.Abs(At(95) - 15 * rate / 30.0) < 2 && Math.Abs(At(85) - 5 * rate / 30.0) < 2 &&
              Math.Abs(At(115) - 55 * rate / 30.0) < 2, "a repeat after a cut plays again the sound's own audio for the frames it plays again");

        // Saving: the copy holds the repeat's audio, and Edit again repeats it from the whole file once.
        var template = AudioFixture.Template();
        var file = ScdBuilder.Build(template, new AudioClip(new float[22050 * 2], 22050, 1), 1);    // two seconds
        var plain = CutEditsFixture.Doc(100);
        plain = plain with { Events = plain.Events.SetItem(1, plain.Events[1] with { Path = "sound/test/song.scd" }) };   // t2 at 10
        var repeated = CutEdits.Repeat(plain, 40, 60, 60, false, out _);                            // 20 frames again at output 60
        var chosen = repeated with { SoundCuts = repeated.SoundCuts.SetItem("t2", true) };
        byte[]? Sound(string path) => path == "sound/test/song.scd" ? file : null;
        TimelineSoundBake Save(TimelineDocument d) => TimelineSoundEdits.BakeCuts(TimelineSoundEdits.Bake(d, Sound, _ => null, _ => TimelineSoundRoute.Copy), Sound, template, _ => 2);
        double Saved(TimelineSoundBake b) => ScdFile.TrySeconds(b.Copies.Single(c => c.GamePath == CutEditsFixture.Find(b.Document, "t2")!.Path).Files[CutEditsFixture.Find(b.Document, "t2")!.Path])!.Value;
        var baked = Save(chosen);
        check(Math.Abs(Saved(baked) - (2 + 20 / 30.0)) < .01, "a sound chosen across a repeat is saved with the repeated audio");
        var restored = TimelineSoundEdits.Uncut(baked.Document, baked.CutFrom);
        check(CutEditsFixture.Find(restored, "t2")!.Path == "sound/test/song.scd" && restored.SoundCuts["t2"] && Math.Abs(Saved(Save(restored)) - (2 + 20 / 30.0)) < .01,
            "Edit again repeats the audio once, from the whole file");
        var left = repeated with { SoundCuts = repeated.SoundCuts.SetItem("t2", false) };
        check(CutEditsFixture.Find(Save(left).Document, "t2")!.Path == "sound/test/song.scd", "a sound let play on across a repeat keeps its file");
    }

    private static void Bake(Action<bool, string> check)
    {
        var template = AudioFixture.Template();
        var song = ScdBuilder.Build(template, new AudioClip(new float[22050 * 2], 22050, 1), 1);   // two seconds
        var doc = CutEditsFixture.Doc(100);
        doc = doc with { Events = doc.Events.SetItem(1, doc.Events[1] with { Path = "sound/test/song.scd" }) };      // t2 at 10
        var cut = CutEdits.RemoveRange(doc, 40, 60, out _);                                          // 20 frames go at output 40
        byte[]? Sound(string path) => path == "sound/test/song.scd" ? song : null;
        var chosen = cut with { SoundCuts = cut.SoundCuts.SetItem("t2", true) };
        var baked = TimelineSoundEdits.BakeCuts(TimelineSoundEdits.Bake(chosen, Sound, _ => null, _ => TimelineSoundRoute.Copy), Sound, template, _ => 2);
        var copyPath = CutEditsFixture.Find(baked.Document, "t2")!.Path;
        check(copyPath.StartsWith("sound/instant_edit/song_cut_", StringComparison.Ordinal) && baked.Document.SoundCuts.IsEmpty &&
              baked.Copies.Single(c => c.GamePath == copyPath).Files[copyPath] is var bytes && Math.Abs(ScdFile.TrySeconds(bytes)!.Value - (2 - 20 / 30.0)) < .01,
            "a sound cut with the motion is saved as a copy without the removed frames");
        var whole = cut with { SoundCuts = cut.SoundCuts.SetItem("t2", false) };
        var kept = TimelineSoundEdits.BakeCuts(TimelineSoundEdits.Bake(whole, Sound, _ => null, _ => TimelineSoundRoute.Copy), Sound, template, _ => 2);
        check(CutEditsFixture.Find(kept.Document, "t2")!.Path == "sound/test/song.scd" && kept.Copies.IsEmpty, "a sound left whole keeps its file");
        // Edit again: the copy plays its whole file again, chosen to be cut, so the next save cuts it from the whole file once.
        check(baked.CutFrom.Count == 1 && baked.CutFrom[copyPath] == "sound/test/song.scd" && kept.CutFrom.IsEmpty,
            "a sound cut with the motion records the file it was cut from");
        var uncut = TimelineSoundEdits.Uncut(baked.Document, baked.CutFrom);
        check(CutEditsFixture.Find(uncut, "t2")!.Path == "sound/test/song.scd" && uncut.SoundCuts.TryGetValue("t2", out var again) && again &&
              ReferenceEquals(TimelineSoundEdits.Uncut(kept.Document, kept.CutFrom), kept.Document),
            "a cut copy goes back to its whole file with the choice to cut it");
    }

    private static void Audio(Action<bool, string> check, Action<Action, string> reject)
    {
        var pcm = AudioFixture.Template();                          // an MS-ADPCM one-shot
        var clip = ScdAudioCut.Decode(ScdModel.Read(pcm).Audio[0]);
        var cutClip = ScdAudioCut.Cut(clip, [new TimelineAudioSpan(clip.Seconds / 4, clip.Seconds / 4)]);
        check(clip.Seconds > 0 && Math.Abs(cutClip.Seconds - clip.Seconds * 3 / 4) < 0.002, "a span leaves its length out");
        check(Math.Abs(ScdAudioCut.Cut(clip, [new TimelineAudioSpan(clip.Seconds / 2, double.PositiveInfinity)]).Seconds - clip.Seconds / 2) < 0.002, "a tail cut");
        var written = ScdAudioCut.Apply(pcm, 0, [new TimelineAudioSpan(clip.Seconds / 4, clip.Seconds / 4)], pcm);
        check(ScdModel.Read(written).Sounds[0].Volume == ScdModel.Read(pcm).Sounds[0].Volume &&
              Math.Abs(ScdModel.Read(written).Audio[^1].Seconds - clip.Seconds * 3 / 4) < 0.01, "the cut copy keeps the sound's settings");
        // A random set with an alternative on an empty audio slot (silence as one of the choices).
        var silent = ScdModel.Read(ScdModelFixture.RandomSet(3));
        silent.Sounds[0].Entries[1] = silent.Sounds[0].Entries[1] with { Audio = 1 };
        var length = silent.Sounds[0].PlayLength;
        ScdModel? shorter = null;
        try { shorter = ScdModel.Read(ScdAudioCut.Apply(silent.Write(), 0, [new TimelineAudioSpan(0.01, 0.01)], pcm)); }
        catch (InvalidDataException) { }
        check(shorter?.Sounds[0] is { Entries.Count: 3 }, "a set with a silent alternative is cut, that one left as it is");
        check(shorter?.Sounds[0] is { } set && set.PlayLength < length && set.PlayLength == set.Entries.Max(e => ScdEdits.AudioMilliseconds(shorter, e.Audio)),
            "the cut copy's play length is its longest alternative's");
        var ogg = AudioFixture.SilentVorbis(2, 48000, 20);
        check(ScdAudioCut.Decode(ScdModel.Read(VorbisScd(ogg, 0x2003)).Audio[0]).Seconds > 0 &&
              ScdAudioCut.Decode(ScdModel.Read(VorbisScd(ogg, 0x2002)).Audio[0]).Seconds > 0, "XOR-table and XOR-byte Vorbis decode");
        check(ScdAudioCut.Decode(ScdModel.Read(LegacyVorbisScd(ogg)).Audio[0]).Seconds > 0, "an old VFXEditor import (the whole Ogg stream as data) decodes");
        reject(() => ScdAudioCut.Apply(LoopedTemplate(), 0, [new TimelineAudioSpan(0.001, 0.001)], pcm), "a sound that loops in its file is refused");
        var hca = ScdModel.Read(pcm);
        BinaryPrimitives.WriteInt32LittleEndian(hca.Audio[0].Header.AsSpan(12), (int)ScdCodec.Hca);
        reject(() => ScdAudioCut.Decode(hca.Audio[0]), "a format that can't be cut is refused");

        // Over ten minutes, and channel counts no sound has: refused from the entry's own numbers, before any of it is decoded.
        ScdModelAudio Entry(ScdCodec codec, int channels, int rate, int bytes)
        {
            var entry = ScdModel.Read(pcm).Audio[0];
            entry.Data = new byte[bytes];
            BinaryPrimitives.WriteInt32LittleEndian(entry.Header.AsSpan(4), channels);
            BinaryPrimitives.WriteInt32LittleEndian(entry.Header.AsSpan(8), rate);
            BinaryPrimitives.WriteInt32LittleEndian(entry.Header.AsSpan(12), (int)codec);
            return entry;
        }
        void Refused(ScdModelAudio entry, string what)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            reject(() => ScdAudioCut.Decode(entry), what + " is refused");
            check(GC.GetAllocatedBytesForCurrentThread() - before < 1 << 20, what + " isn't decoded first");
        }
        Refused(Entry(ScdCodec.Pcm, 1, 8000, 8000 * 2 * 601), "a PCM entry over ten minutes");
        Refused(Entry(ScdCodec.MsAdpcm, 1, 8000, 8000 * 601), "an ADPCM entry over ten minutes");
        Refused(Entry(ScdCodec.Pcm, 0, 44100, 64), "an entry without channels");
        Refused(Entry(ScdCodec.MsAdpcm, 7, 44100, 64), "an ADPCM entry of seven channels");
        var align = MsAdpcm.BlockAlign(2);
        check(new[] { align * 3, align * 3 + 1, align * 3 + 14, align * 3 + 15, align * 4 - 1 }.All(bytes =>
              MsAdpcm.FramesIn(bytes, 2, align) * 2 == MsAdpcm.Decode(new byte[bytes], 2, align).Length), "an ADPCM entry's length is known without decoding it");
    }

    /// <summary>The MS-ADPCM template with its audio looping from start to end, as a file with loop points has it.</summary>
    internal static byte[] LoopedTemplate()
    {
        var model = ScdModel.Read(AudioFixture.Template());
        model.Audio[0].LoopEnd = 256;
        return model.Write();
    }

    /// <summary>
    /// The template with its audio swapped for <paramref name="ogg"/> as the game stores Vorbis: the Ogg
    /// header pages in the sub-info, the audio pages as data, XORed by <paramref name="mode"/> (0x2002:
    /// the headers with one byte; 0x2003: headers and data with the table).
    /// </summary>
    internal static byte[] VorbisScd(byte[] ogg, short mode)
    {
        // The third page holds the audio: SilentVorbis writes identification, comment and setup, then audio.
        var pages = Enumerable.Range(0, ogg.Length - 3).Where(i => ogg[i] == 'O' && ogg[i + 1] == 'g' && ogg[i + 2] == 'g' && ogg[i + 3] == 'S').ToArray();
        var header = ogg[..pages[2]];
        var data = ogg[pages[2]..];
        const byte encodeByte = 0x5A;
        if (mode == 0x2002)
            for (var i = 0; i < header.Length; i++)
                header[i] ^= encodeByte;
        else
        {
            byte[] both = [.. header, .. data];
            var key = data.Length & 0x7F;
            for (var i = 0; i < both.Length; i++)
                both[i] ^= (byte)(ScdFile.VorbisXor[((key & 0x3F) + i) & 0xFF] ^ key);
            (header, data) = (both[..header.Length], both[header.Length..]);
        }
        var info = new byte[0x20];
        BinaryPrimitives.WriteInt16LittleEndian(info, mode);
        BinaryPrimitives.WriteInt16LittleEndian(info.AsSpan(2), encodeByte);
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(20), header.Length);
        var model = ScdModel.Read(AudioFixture.Template());
        var audio = model.Audio[0];
        BinaryPrimitives.WriteInt32LittleEndian(audio.Header.AsSpan(0), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(audio.Header.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(audio.Header.AsSpan(8), 48000);
        BinaryPrimitives.WriteInt32LittleEndian(audio.Header.AsSpan(12), (int)ScdCodec.Vorbis);
        BinaryPrimitives.WriteInt32LittleEndian(audio.Header.AsSpan(24), info.Length + header.Length);
        audio.SubInfo = [.. info, .. header];
        audio.Data = data;
        return model.Write();
    }

    /// <summary>
    /// <paramref name="ogg"/> as old VFXEditor imports store it (the Mega Music Mod songs, 2026-10-24): the whole stream as
    /// data, behind a sub-info whose seek table field holds the start of a raw Vorbis header ("\x01vorbis").
    /// </summary>
    private static byte[] LegacyVorbisScd(byte[] ogg)
    {
        var info = new byte[0x40];
        info[8] = 0x78;
        "\u0001vorbis"u8.CopyTo(info.AsSpan(16));
        var model = ScdModel.Read(VorbisScd(ogg, 0x2002));
        var audio = model.Audio[0];
        BinaryPrimitives.WriteInt32LittleEndian(audio.Header.AsSpan(0), ogg.Length);
        BinaryPrimitives.WriteInt32LittleEndian(audio.Header.AsSpan(24), info.Length);
        audio.SubInfo = info;
        audio.Data = ogg;
        return model.Write();
    }

    private static void Spans(Action<bool, string> check)
    {
        var d = CutEdits.RemoveRange(CutEditsFixture.Doc(100), 40, 60, out _);                    // join at 40, 20 frames removed
        check(TimelineSoundCuts.Spans(d, 0, 10).SequenceEqual([new TimelineAudioSpan(40 / 30.0, 20 / 30.0)]), "a song from frame 0 loses the removed 20 frames at 1.33 s");
        check(TimelineSoundCuts.Spans(d, 50, 10).IsEmpty && TimelineSoundCuts.Spans(d, 0, 1).IsEmpty, "sounds after the cut or ending before it don't cross");
        var trimmed = CutEdits.RemoveRange(CutEditsFixture.Doc(100), 88, 100, out _);
        check(TimelineSoundCuts.Spans(trimmed, 0, 3.4).SequenceEqual([new TimelineAudioSpan(88 / 30.0, double.PositiveInfinity)]), "a trimmed end cuts the tail");
        check(TimelineSoundCuts.Spans(trimmed, 0, 2.9).IsEmpty, "a sound ending before the new end is whole");
        // Two cuts: the second span starts where the audio is once the first is gone, which is the output's time.
        var twice = CutEdits.RemoveRange(d, 60, 70, out _);                                         // output 60-70 = source 80-90
        check(TimelineSoundCuts.Spans(twice, 0, 10).SequenceEqual([new TimelineAudioSpan(40 / 30.0, 20 / 30.0), new TimelineAudioSpan(60 / 30.0, 10 / 30.0)]),
            "each span starts in the audio as the spans before it left it");
        var song = CutEditsFixture.Find(d, "t2")!;                                                 // a sound at 10
        check(TimelineSoundCuts.Crosses(d, song, 2) && !TimelineSoundCuts.Crosses(d, song, .5), "a sound crosses a cut when it plays past it");

        var editor = new TimelineEditor(d);
        check(editor.SetSoundCut("t2", true) && editor.Document.SoundCuts["t2"] && editor.SetSoundCut("t2", false) && !editor.Document.SoundCuts["t2"] &&
              editor.SetSoundCut("t2", null) && !editor.Document.SoundCuts.ContainsKey("t2") && !editor.SetSoundCut("t2", null) &&
              editor.Undo() && !editor.Document.SoundCuts["t2"], "the choice per sound is one undo step each, and clearing it asks again");
        check(CutEditsFixture.Doc(100).SoundCuts.IsEmpty && (CutEditsFixture.Doc(100) with { SoundCuts = null! }).SoundCuts.IsEmpty,
            "a document starts with no choices");
    }
}
