using System.Buffers.Binary;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;

/// <summary>
/// The sound Volume in dB: gain and the limiter on samples, reworking a sound's audio entries, the edit that carries it into
/// the written file, and what the rows show.
/// </summary>
internal static class SoundVolumeFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Samples(check);
        Entries(check, reject);
        Edits(check);
        Trims(check);
    }

    /// <summary>The cut and fade written into the file: per codec, with the dB, in a set, with waits, and refused for loop points.</summary>
    private static void Trims(Action<bool, string> check)
    {
        static double Written(byte[] bytes, int entry = 0) => ScdFile.Read(bytes).Audio[ScdModel.Read(bytes).Sounds[0].Entries[entry].Audio].Seconds;
        static ScdModelAudio WrittenAudio(byte[] bytes, int entry = 0) => ScdModel.Read(bytes) is var m ? m.Audio[m.Sounds[0].Entries[entry].Audio] : null!;
        TimelineSoundEdit Initial(byte[] bytes) => TimelineSoundEdits.Initial(ScdModel.Read(bytes), 0);
        static double Block(int rate) => (double)MsAdpcm.SamplesPerBlock / rate + 1e-3;

        var adpcm = SineScd(.1f);
        var vorbis = SoundCutFixture.VorbisScd(AudioFixture.SilentVorbis(2, 48000, 255), 0x2003);      // 0.68 s, one page at most
        var pcm = PcmScd(44100);
        foreach (var (name, source, codec) in new[] { ("MS-ADPCM", adpcm, ScdCodec.MsAdpcm), ("Vorbis", vorbis, ScdCodec.MsAdpcm), ("PCM", pcm, ScdCodec.Pcm) })
        {
            var bytes = TimelineSoundEdits.Apply(source, 0, Initial(source) with { PlayFrom = .2f, PlayTo = .5f }, _ => null).Bytes;
            var audio = WrittenAudio(bytes);
            check(audio.Codec == codec && Math.Abs(Written(bytes) - .3) < Block(audio.SampleRate), $"a cut {name} sound is written at its cut length ({Written(bytes):0.000} s)");
        }
        check(Math.Abs(Written(TimelineSoundEdits.Apply(adpcm, 0, Initial(adpcm) with { FadeOut = .3f }, _ => null).Bytes) - Written(adpcm)) < Block(44100),
            "a fade alone keeps the length");

        var louder = TimelineSoundEdits.Apply(adpcm, 0, Initial(adpcm) with { VolumeDb = 6, PlayTo = .5f }, _ => null).Bytes;
        var louderModel = ScdModel.Read(louder);
        check(louderModel.Audio.Count(a => !a.Null) == 1 && Math.Abs(Written(louder) - .5) < Block(44100) &&
              Math.Abs(Rms(WrittenAudio(louder)) / Rms(Played(ScdModel.Read(adpcm))) - ScdGain.Factor(6)) < ScdGain.Factor(6) * .1,
            "the dB and the cut go into the audio in one rework");

        // Waits: the track's own that matched its audio, and an edit's equal to the full length, follow the cut; others stay.
        var fullMs = ScdEdits.AudioMilliseconds(ScdModel.Read(adpcm), ScdModel.Read(adpcm).Sounds[0].Entries[0].Audio);
        int WaitOf(byte[] bytes) => ScdModel.Read(bytes) is var m ? ScdEdits.Wait(m, m.Sounds[0].Entries[0].Track) : 0;
        int CutMs(byte[] bytes) => ScdModel.Read(bytes) is var m ? ScdEdits.AudioMilliseconds(m, m.Sounds[0].Entries[0].Audio) : 0;
        // The Interval between LoopStart and LoopEnd of the first entry's track; null when it has no loop.
        static int? LoopWait(byte[] bytes)
        {
            var m = ScdModel.Read(bytes);
            var track = m.Tracks[m.Sounds[0].Entries[0].Track].Commands;
            var at = track.FindIndex(c => c.Type == ScdTrack.LoopStart);
            return at >= 0 && at + 2 < track.Count && track[at + 1].Type == ScdTrack.Interval && track[at + 2].Type == ScdTrack.LoopEnd
                ? BinaryPrimitives.ReadInt32LittleEndian(track[at + 1].Payload) : null;
        }
        var initial = Initial(adpcm);
        var own = TimelineSoundEdits.Apply(adpcm, 0, initial with { PlayTo = .5f }, _ => null).Bytes;
        var matched = TimelineSoundEdits.Apply(adpcm, 0, initial with { PlayTo = .5f, Alternatives = [initial.Alternatives[0] with { WaitMs = fullMs }] }, _ => null).Bytes;
        var other = TimelineSoundEdits.Apply(adpcm, 0, initial with { PlayTo = .5f, Alternatives = [initial.Alternatives[0] with { WaitMs = 300 }] }, _ => null).Bytes;
        check(WaitOf(adpcm) == fullMs && WaitOf(own) == CutMs(own) && WaitOf(matched) == CutMs(matched) && CutMs(matched) < fullMs && WaitOf(other) == 300,
            "a wait as long as the full audio follows the cut, another stays");

        // A set of a one-second and a 0.3 s sound: an end cut past the short one leaves its audio as it was.
        const string shortPath = "sound/test/short.scd";
        var shortScd = ScdBuilder.Build(AudioFixture.Template(), new AudioClip(Sine(44100, 440, .1f, 1, 13230), 44100, 1), 1);
        byte[]? Import(string path) => path == shortPath ? shortScd : null;
        var set = initial with
        {
            Random = true,
            Alternatives = [initial.Alternatives[0] with { Share = 50 }, new TimelineSoundAlternative("a1", 0, shortPath, 50, 0, 0, null, null)],
        };
        var endCut = TimelineSoundEdits.Apply(adpcm, 0, set with { PlayTo = .6f }, Import).Bytes;
        check(Math.Abs(Written(endCut) - .6) < Block(44100) && WrittenAudio(endCut, 1).Data.SequenceEqual(Played(ScdModel.Read(shortScd)).Data),
            "an end cut shortens only the alternatives longer than it");
        var full = TimelineSoundEdits.FullSeconds(adpcm, 0, set with { PlayFrom = .1f, PlayTo = .6f, VolumeDb = 3 }, Import);
        check(full.SequenceEqual([Written(adpcm), Written(shortScd)]) && full[1] < .31, "the full lengths are each alternative's before the cut");
        var startCut = SoundTrim.Clamp(set with { PlayFrom = .5f }, full);
        var started = TimelineSoundEdits.Apply(adpcm, 0, startCut, Import).Bytes;
        check(Math.Abs(startCut.PlayFrom!.Value - (full[1] - SoundTrim.MinSeconds)) < 1e-6 && Math.Abs(Written(started, 1) - SoundTrim.MinSeconds) < Block(44100) &&
              Math.Abs(Written(started) - (Written(adpcm) - startCut.PlayFrom.Value)) < Block(44100), "a start cut in a set stops 0.1 s before the shortest ends");

        // Loop points: a loop over part of the audio can't be cut; a loop over all of it loops all of the cut audio.
        var partModel = ScdModel.Read(adpcm);
        Played(partModel).LoopStart = 1000;
        Played(partModel).LoopEnd = 2000;
        var part = partModel.Write();
        string? refused = null;
        try { TimelineSoundEdits.Apply(part, 0, Initial(part) with { PlayTo = .5f }, _ => null); }
        catch (InvalidDataException e) { refused = e.Message; }
        check(refused == ScdAudioCut.LoopProblem && SoundTrim.Problem(partModel, 0) == ScdAudioCut.LoopProblem && SoundTrim.Problem(ScdModel.Read(adpcm), 0) == null,
            "a sound with loop points can't be cut");
        check(TimelineSoundEdits.Apply(part, 0, Initial(part) with { VolumeDb = 6 }, _ => null).Bytes is var gainedPart && WrittenAudio(gainedPart).LoopEnd == 2000,
            "the dB alone still keeps those loop points");
        var wholeModel = ScdModel.Read(adpcm);
        ScdEdits.SetLoop(wholeModel, 0, true);
        var wholeLoop = wholeModel.Write();
        var cutLoop = TimelineSoundEdits.Apply(wholeLoop, 0, Initial(wholeLoop) with { PlayTo = .5f }, _ => null).Bytes;
        var looped = WrittenAudio(cutLoop);
        check(SoundTrim.Problem(wholeModel, 0) == null && looped.LoopStart == 0 && looped.LoopEnd == (int)Math.Round(looped.Seconds * looped.SampleRate) &&
              looped.LoopEnd < Played(wholeModel).LoopEnd, "a loop over the whole audio loops the whole cut audio");
        check(LoopWait(wholeLoop) == fullMs && LoopWait(cutLoop) == CutMs(cutLoop) && CutMs(cutLoop) < fullMs, "a cut looping sound's loop wait follows the cut audio");
        // Saved with Loop before tracks looped: the mark and loop points, a one-shot track. A cut gives it the loop track.
        var oldLoopModel = ScdModel.Read(wholeLoop);
        ScdEdits.UnloopTracks(oldLoopModel, 0);
        var oldLoop = oldLoopModel.Write();
        var oldCut = TimelineSoundEdits.Apply(oldLoop, 0, Initial(oldLoop) with { PlayTo = .5f }, _ => null).Bytes;
        check(LoopWait(oldLoop) == null && LoopWait(oldCut) == CutMs(oldCut), "a cut gives a looping sound with a one-shot track its loop track");
        var oldInitial = Initial(oldLoop);
        var oldQuieter = TimelineSoundEdits.Apply(oldLoop, 0, oldInitial with { Alternatives = [oldInitial.Alternatives[0] with { Volume = .5f }] }, _ => null).Bytes;
        check(LoopWait(oldQuieter) == fullMs, "a track volume change alone gives a looping sound with a one-shot track its loop track");
        var oldSetModel = ScdModel.Read(ScdModelFixture.RandomSet(2));
        ScdEdits.SetLoop(oldSetModel, 0, true);
        ScdEdits.UnloopTracks(oldSetModel, 0);
        var oldSet = oldSetModel.Write();
        var setInitial = Initial(oldSet);
        var reshared = ScdModel.Read(TimelineSoundEdits.Apply(oldSet, 0,
            setInitial with { Alternatives = [setInitial.Alternatives[0] with { Share = 60 }, setInitial.Alternatives[1] with { Share = 40 }] }, _ => null).Bytes);
        check(LoopWait(oldSet) == null && reshared.Sounds[0].Entries.All(e => reshared.Tracks[e.Track].Commands is var t &&
                  t.Exists(c => c.Type == ScdTrack.LoopStart) && !t.Exists(c => c.Type == ScdTrack.KeyOff)),
            "a chance change alone gives a looping set with one-shot tracks its loop tracks");
        // Marked to loop without loop points: it plays once, and a dB and a cut add none.
        var markedOnlyModel = ScdModel.Read(adpcm);
        markedOnlyModel.Sounds[0].Attributes |= ScdSound.LoopAttribute;
        var markedOnly = markedOnlyModel.Write();
        var markedOnlySaved = TimelineSoundEdits.Apply(markedOnly, 0, Initial(markedOnly) with { VolumeDb = 3, PlayTo = .5f }, _ => null).Bytes;
        var markedOnlyWritten = ScdModel.Read(markedOnlySaved);
        check(WrittenAudio(markedOnlySaved) is { LoopStart: 0, LoopEnd: 0 } && LoopWait(markedOnlySaved) == null &&
              markedOnlyWritten.Tracks[markedOnlyWritten.Sounds[0].Entries[0].Track].Commands.Exists(c => c.Type == ScdTrack.KeyOff),
            "a sound marked to loop without loop points gets none from a dB and a cut, and keeps its one-shot track");
        // A file already looped takes the dB, Loop on again and Loop off without a refusal.
        var louderLoop = TimelineSoundEdits.Apply(wholeLoop, 0, Initial(wholeLoop) with { VolumeDb = 3 }, _ => null).Bytes;
        var relooped = TimelineSoundEdits.Apply(wholeLoop, 0, Initial(wholeLoop) with { Loop = true }, _ => null).Bytes;
        var unlooped = ScdModel.Read(TimelineSoundEdits.Apply(wholeLoop, 0, Initial(wholeLoop) with { Loop = false }, _ => null).Bytes);
        check(LoopWait(louderLoop) == fullMs && LoopWait(relooped) == fullMs && LoopWait(unlooped.Write()) == null &&
              unlooped.Tracks[unlooped.Sounds[0].Entries[0].Track].Commands.Exists(c => c.Type == ScdTrack.KeyOff), "a looped file takes the dB, Loop on and Loop off");
        // The dB turns Vorbis into MS-ADPCM, whose length can differ: a whole loop's wait follows the new audio. This Vorbis keeps
        // its length (678 ms), so a stale loop wait stands in for the change.
        var vorbisLoopModel = ScdModel.Read(vorbis);
        ScdEdits.SetLoop(vorbisLoopModel, 0, true);
        var vorbisTrack = vorbisLoopModel.Tracks[vorbisLoopModel.Sounds[0].Entries[0].Track].Commands;
        var vorbisWait = vorbisTrack.FindIndex(c => c.Type == ScdTrack.LoopStart) + 1;
        vorbisTrack[vorbisWait] = vorbisTrack[vorbisWait] with { Payload = [1, 0, 0, 0] };
        var vorbisLoop = vorbisLoopModel.Write();
        var vorbisLouder = TimelineSoundEdits.Apply(vorbisLoop, 0, Initial(vorbisLoop) with { VolumeDb = 3 }, _ => null).Bytes;
        check(LoopWait(vorbisLoop) == 1 && WrittenAudio(vorbisLouder).Codec == ScdCodec.MsAdpcm && LoopWait(vorbisLouder) == CutMs(vorbisLouder),
            "a looping Vorbis given the dB loops its new audio's length");
        var hca = ScdModel.Read(adpcm);
        BinaryPrimitives.WriteInt32LittleEndian(Played(hca).Header.AsSpan(12), (int)ScdCodec.Hca);
        var kind = ScdModel.Read(adpcm);
        kind.Sounds[0].Type = 3;
        check(SoundTrim.Problem(hca, 0) == ScdAudioCut.FormatProblem && SoundTrim.Problem(kind, 0) == "This sound can't be cut.", "other formats and kinds can't be cut");

        var marked = AudioFixture.Template(marker: true);                                      // 256 frames behind a marker block
        var markedCut = WrittenAudio(TimelineSoundEdits.Apply(marked, 0, Initial(marked) with { PlayTo = .003f }, _ => null).Bytes);
        var markedFade = WrittenAudio(TimelineSoundEdits.Apply(marked, 0, Initial(marked) with { FadeOut = .002f }, _ => null).Bytes);
        check((Flags(Played(ScdModel.Read(marked))) & ScdAudio.MarkerFlag) != 0 && (Flags(markedCut) & ScdAudio.MarkerFlag) == 0 &&
              markedCut.SubInfo.Length == MsAdpcm.FormatSize && ScdAudioCut.Decode(markedCut).Frames > 0 &&
              (Flags(markedFade) & ScdAudio.MarkerFlag) != 0 && markedFade.SubInfo.Length == Played(ScdModel.Read(marked)).SubInfo.Length,
            "a cut drops the marker block, whose positions no longer fit; a fade keeps it");

        check(ReferenceEquals(TimelineSoundEdits.Apply(adpcm, 0, SoundTrim.Without(initial with { PlayTo = .5f })!, _ => null).Bytes, adpcm),
            "an edit without its cut writes nothing");
        var motionCut = false;
        try { motionCut = ScdAudioCut.Apply(own, 0, [new TimelineAudioSpan(.1, .1)], AudioFixture.Template()).Length > 0; }
        catch (InvalidDataException) { }
        check(motionCut, "a motion cut after a sound cut");
    }

    /// <summary>A one-shot sound file of a 440 Hz sine as 16-bit PCM, <paramref name="frames"/> long at 44,100 Hz.</summary>
    private static byte[] PcmScd(int frames)
    {
        var m = ScdModel.Read(SineScd(.1f));
        var raw = MsAdpcm.ToPcm16(Sine(44100, 440, .1f, 1, frames));
        var audio = Played(m);
        audio.Data = new byte[raw.Length * 2];
        for (var i = 0; i < raw.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(audio.Data.AsSpan(i * 2), raw[i]);
        audio.SubInfo = [];
        BinaryPrimitives.WriteInt32LittleEndian(audio.Header.AsSpan(0), audio.Data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(audio.Header.AsSpan(12), (int)ScdCodec.Pcm);
        BinaryPrimitives.WriteInt32LittleEndian(audio.Header.AsSpan(24), 0);
        return m.Write();
    }

    private static void Edits(Action<bool, string> check)
    {
        static float Track(ScdModel model, int entry = 0) => ScdEdits.TrackVolume(model, model.Sounds[0].Entries[entry].Track);
        static bool Near(float a, float b) => Math.Abs(a - b) < 1e-4f * Math.Max(1, Math.Abs(b));

        static bool Raised(ScdModelAudio after, ScdModelAudio before, float db) => Math.Abs(Rms(after) / Rms(before) - ScdGain.Factor(db)) < ScdGain.Factor(db) * .1;

        var own = SineScd(.1f);
        var ownModel = ScdModel.Read(own);
        var initial = TimelineSoundEdits.Initial(ownModel, 0);
        var (gained, _) = TimelineSoundEdits.Apply(own, 0, initial with { VolumeDb = 6 }, _ => null);
        var gainedModel = ScdModel.Read(gained);
        check(Raised(Played(gainedModel), Played(ownModel), 6) && Track(gainedModel) == Track(ownModel) && gainedModel.Sounds[0].Volume == ownModel.Sounds[0].Volume,
            "the gain reaches the written file's audio; the track and the file's own volume stay");

        var import = SineScd(.05f);
        byte[]? Import(string path) => path == "sound/test/import.scd" ? import : null;
        var adding = initial with
        {
            Random = true,
            VolumeDb = 6,
            Alternatives = [initial.Alternatives[0] with { Share = 50 }, new TimelineSoundAlternative("a1", 0, "sound/test/import.scd", 50, 0, 0, null, null)],
        };
        var (both, _) = TimelineSoundEdits.Apply(own, 0, adding, Import);
        var m = ScdModel.Read(both);
        check(m.Sounds[0].Entries.Count == 2 && Raised(m.Audio[m.Sounds[0].Entries[0].Audio], Played(ownModel), 6) &&
              Raised(m.Audio[m.Sounds[0].Entries[1].Audio], Played(ScdModel.Read(import)), 6), "imports get the gain");

        var cut = false;
        try { cut = ScdAudioCut.Apply(gained, 0, [new TimelineAudioSpan(.1, .1)], AudioFixture.Template()).Length > 0; }
        catch (InvalidDataException) { }
        check(cut, "cut after gain");

        var loopingModel = ScdModel.Read(SoundCutFixture.VorbisScd(AudioFixture.SilentVorbis(2, 48000, 20), 0x2003));
        Played(loopingModel).LoopEnd = 100;
        var looping = loopingModel.Write();
        var fileVolume = loopingModel.Sounds[0].Volume;
        var loopInitial = TimelineSoundEdits.Initial(loopingModel, 0);
        var (soft, _) = TimelineSoundEdits.Apply(looping, 0, loopInitial with { VolumeDb = 3 }, _ => null);
        var (capped, _) = TimelineSoundEdits.Apply(looping, 0, loopInitial with { VolumeDb = 18 }, _ => null);
        check(Played(ScdModel.Read(soft)).Data.SequenceEqual(Played(loopingModel).Data) &&
              Math.Abs(ScdModel.Read(soft).Sounds[0].Volume - fileVolume * ScdGain.Factor(3)) < 1e-4 &&
              ScdModel.Read(capped).Sounds[0].Volume == ScdEdits.MaxFileVolume, "a looping Vorbis falls back to the header");

        check(ReferenceEquals(TimelineSoundEdits.Apply(own, 0, initial with { VolumeDb = null }, _ => null).Bytes, own), "an edit of only 0 dB changes nothing");

        // A set as a mod ships it: file volume 0.7, both tracks at 20. The rows show 100% each, and the dB leaves the tracks alone.
        var loudModel = ScdModel.Read(TimelineSoundEdits.Apply(own, 0, adding with { VolumeDb = null, Alternatives = [.. adding.Alternatives.Select(a => a with { Volume = 20 })] },
            Import).Bytes);
        loudModel.Sounds[0].Volume = .7f;
        var loud = loudModel.Write();
        var loudInitial = TimelineSoundEdits.Initial(loudModel, 0);
        check(Track(loudModel) == 20 && Track(loudModel, 1) == 20 && loudInitial.Alternatives.All(a => Near(TimelineSoundEdits.RowVolume(loudModel, 0, a), 1)),
            "tracks at 20 are written as they are and show their rows at 100%");
        var louder = ScdModel.Read(TimelineSoundEdits.Apply(loud, 0, loudInitial with { VolumeDb = 6 }, _ => null).Bytes);
        check(Track(louder) == 20 && Track(louder, 1) == 20 && louder.Sounds[0].Volume == .7f && Raised(Played(louder), Played(loudModel), 6),
            "a dB on tracks at 20 goes into the audio and keeps the tracks and the file volume");
        var quietRow = loudInitial with { Alternatives = [loudInitial.Alternatives[0] with { Volume = 10 }, loudInitial.Alternatives[1]] };
        var quietModel = ScdModel.Read(TimelineSoundEdits.Apply(loud, 0, quietRow, _ => null).Bytes);
        check(Near(TimelineSoundEdits.RowVolume(loudModel, 0, quietRow.Alternatives[0]), .5f) && Near(TimelineSoundEdits.RowVolume(loudModel, 0, quietRow.Alternatives[1]), 1) &&
              Track(quietModel) == 10 && Track(quietModel, 1) == 20, "a row at 50% writes half the loudest track and leaves the other");

        // A save from the percent slider carries a factor on the tracks: it reads as dB, baked into the audio, and the tracks stay.
        check(TimelineSoundEdits.GainDb(initial with { Gain = 2 }) == 6 && TimelineSoundEdits.GainDb(initial with { Gain = 0 }) == ScdGain.MinDb &&
              TimelineSoundEdits.GainDb(initial with { Gain = 40 }) == ScdGain.MaxDb && TimelineSoundEdits.GainDb(initial with { Gain = .3f }) == -10.5f &&
              TimelineSoundEdits.GainDb(initial with { Gain = 2, VolumeDb = 3 }) == 9 && TimelineSoundEdits.GainDb(initial with { VolumeDb = 4.25f }) == 4.25f &&
              TimelineSoundEdits.GainDb(initial) == null, "a percent-era gain reads as dB, clamped and on the step");
        var percentEra = ScdModel.Read(TimelineSoundEdits.Apply(own, 0, initial with { Gain = 2 }, _ => null).Bytes);
        check(Raised(Played(percentEra), Played(ownModel), 6) && Track(percentEra) == Track(ownModel) && percentEra.Sounds[0].Volume == ownModel.Sounds[0].Volume,
            "a percent-era gain is written as its dB into the audio");
        check(TimelineSoundEdits.WithoutRework(initial with { Gain = 2, VolumeDb = 3, PlayTo = 1 }) is { Gain: null, VolumeDb: null, PlayTo: null },
            "without the rework, the gain and the dB go with the cut");
    }

    /// <summary>A one-shot MS-ADPCM sound file of a 440 Hz sine at <paramref name="amplitude"/>, one second at 44,100 Hz.</summary>
    internal static byte[] SineScd(float amplitude) =>
        ScdBuilder.Build(AudioFixture.Template(), new AudioClip(Sine(44100, 440, amplitude, 1, 44100), 44100, 1), 1);

    internal static double Rms(ScdModelAudio audio)
    {
        var samples = ScdAudioCut.Decode(audio).Samples;
        return Math.Sqrt(samples.Sum(s => (double)s * s) / samples.Length);
    }

    private static int Flags(ScdModelAudio audio) => BinaryPrimitives.ReadInt32LittleEndian(audio.Header.AsSpan(28));

    private static ScdModelAudio Played(ScdModel m, int sound = 0) => m.Audio[m.Sounds[sound].Entries[0].Audio];

    private static void Entries(Action<bool, string> check, Action<Action, string> reject)
    {
        var adpcm = ScdModel.Read(SineScd(.1f));
        var before = Played(adpcm);
        var (rate, frames, rms) = (before.SampleRate, ScdAudioCut.Decode(before).Frames, Rms(before));
        ScdGain.Apply(adpcm, 0, 12);
        var after = Played(adpcm);
        check(after.Codec == ScdCodec.MsAdpcm && after.SampleRate == rate && ScdAudioCut.Decode(after).Frames == frames &&
              Math.Abs(Rms(after) / rms - ScdGain.Factor(12)) < ScdGain.Factor(12) * .1, "MS-ADPCM keeps its codec, rate and length");

        var looped = ScdModel.Read(SoundCutFixture.LoopedTemplate());
        var (loopStart, loopEnd) = (Played(looped).LoopStart, Played(looped).LoopEnd);
        ScdGain.Apply(looped, 0, 6);
        check(Played(looped).LoopStart == loopStart && Played(looped).LoopEnd == loopEnd && loopEnd > 0, "MS-ADPCM loop points stay");

        var pcm = ScdModel.Read(SineScd(.1f));
        var raw = MsAdpcm.ToPcm16(Sine(44100, 440, .1f, 1, 4410));
        var pcmAudio = Played(pcm);
        pcmAudio.Data = new byte[raw.Length * 2];
        for (var i = 0; i < raw.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcmAudio.Data.AsSpan(i * 2), raw[i]);
        pcmAudio.SubInfo = [];
        BinaryPrimitives.WriteInt32LittleEndian(pcmAudio.Header.AsSpan(0), pcmAudio.Data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(pcmAudio.Header.AsSpan(12), (int)ScdCodec.Pcm);
        BinaryPrimitives.WriteInt32LittleEndian(pcmAudio.Header.AsSpan(24), 0);
        ScdGain.Apply(pcm, 0, -6);
        var pcmAfter = Played(pcm);
        check(pcmAfter.Codec == ScdCodec.Pcm && pcmAfter.Data.Length == raw.Length * 2 &&
              Enumerable.Range(0, raw.Length).All(i => Math.Abs(BinaryPrimitives.ReadInt16LittleEndian(pcmAfter.Data.AsSpan(i * 2)) - raw[i] * ScdGain.Factor(-6)) <= 1.5),
            "PCM stays PCM");

        var vorbisBytes = SoundCutFixture.VorbisScd(AudioFixture.SilentVorbis(2, 48000, 20), 0x2003);
        var vorbis = ScdModel.Read(vorbisBytes);
        ScdGain.Apply(vorbis, 0, 3);
        var converted = Played(vorbis);
        var templateFlags = Flags(ScdModel.Read(AudioFixture.Template()).Audio[0]) & ~ScdAudio.MarkerFlag;
        check(converted.Codec == ScdCodec.MsAdpcm && converted.Channels == 2 && converted.SampleRate == 48000 && Flags(converted) == templateFlags &&
              ScdAudioCut.Decode(converted).Seconds > 0, "Vorbis becomes MS-ADPCM");

        var loopingVorbis = ScdModel.Read(vorbisBytes);
        Played(loopingVorbis).LoopEnd = 100;
        check(ScdGain.Problem(loopingVorbis, 0) == ScdGain.GainBlock.Loops, "a looping Vorbis is refused");
        reject(() => ScdGain.Apply(loopingVorbis, 0, 3), "a looping Vorbis can't be reworked");
        var wholeLoop = ScdModel.Read(vorbisBytes);
        ScdEdits.SetLoop(wholeLoop, 0, true);
        var wholeProblem = ScdGain.Problem(wholeLoop, 0);
        ScdGain.Apply(wholeLoop, 0, 3);
        var looping = Played(wholeLoop);
        check(wholeProblem == null && looping.Codec == ScdCodec.MsAdpcm && looping.LoopStart == 0 &&
              looping.LoopEnd == (int)Math.Round(looping.Seconds * looping.SampleRate), "a Vorbis looping whole loops its whole new audio");
        var hca = ScdModel.Read(SineScd(.1f));
        BinaryPrimitives.WriteInt32LittleEndian(Played(hca).Header.AsSpan(12), (int)ScdCodec.Hca);
        check(ScdGain.Problem(hca, 0) == ScdGain.GainBlock.Format, "other codecs are refused");
        var stereo = ScdModel.Read(SineScd(.1f));
        stereo.Sounds[0].Type = 3;
        check(ScdGain.Problem(stereo, 0) == ScdGain.GainBlock.Kind, "other kinds are refused");
        check(ScdGain.Problem(ScdModel.Read(SineScd(.1f)), 0) == null && ScdGain.Problem(ScdModel.Read(SoundCutFixture.LoopedTemplate()), 0) == null,
            "one-shots in PCM, MS-ADPCM or Vorbis can be reworked");
        check(ScdGain.HeaderMaxDb(1) == 6 && ScdGain.HeaderMaxDb(.5f) == 12 && ScdGain.HeaderMaxDb(.01f) == 24 &&
              ScdGain.BlockTip(ScdGain.GainBlock.Loops, 6) == "This sound loops, so it can only go up to +6.0 dB.", "the header's cap in dB");

        var shared = ScdModel.Read(SineScd(.1f));
        var original = Played(shared).Data.ToArray();
        shared.Sounds.Add(shared.Sounds[0].Clone());
        shared.Layouts.Add(shared.Layouts[0]?.ToArray());
        ScdGain.Apply(shared, 0, 6);
        var written = ScdModel.Read(shared.Write());
        check(Played(written, 1).Data.SequenceEqual(original) && !Played(written, 0).Data.SequenceEqual(original), "shared audio: the other sound keeps its audio");

        var untouched = SineScd(.1f);
        var zero = ScdModel.Read(untouched);
        ScdGain.Apply(zero, 0, 0);
        check(zero.Write().SequenceEqual(ScdModel.Read(untouched).Write()), "0 dB writes nothing");
    }

    private static void Samples(Action<bool, string> check)
    {
        const int rate = 48000;
        var quiet = Sine(rate, 1000, .01f, 1, rate);
        var raised = ScdGain.Gain(quiet, 1, rate, 12);
        check(raised.Length == quiet.Length && raised.Zip(quiet, (o, i) => Math.Abs(o - i * ScdGain.Factor(12))).Max() < 1e-5f,
            "quiet parts rise by the full gain");

        var loud = Sine(rate, 100, .9f, 2, rate);
        var ceiling = ScdGain.Factor(ScdGain.CeilingDb);
        check(ScdGain.Gain(loud, 2, rate, 24).Max(Math.Abs) <= ceiling + 1e-6f, "no peak over the ceiling");

        float[] mixed = [.. Sine(rate, 1000, .01f, 1, rate / 2), .. Sine(rate, 1000, .9f, 1, rate / 2)];
        var held = ScdGain.Gain(mixed, 1, rate, 12);
        check(Enumerable.Range(0, (int)(rate * .4)).All(f => Math.Abs(held[f] - mixed[f] * ScdGain.Factor(12)) < 1e-5f),
            "the limiter holds only the peaks");

        // A sound loud from its first sample: the limiter holds it, so the guard clamp never flattens the attack.
        var attack = Enumerable.Range(0, rate / 10).Select(f => .9f * (float)Math.Cos(2 * Math.PI * 100 * f / rate)).ToArray();
        var limited = ScdGain.Gain(attack, 1, rate, 24);
        check(limited.Take((int)Math.Round(rate * .005)).Count(s => Math.Abs(s) >= ceiling - 1e-6f) <= 2, "a loud start isn't clipped");
        check(ScdGain.Gain([], 1, rate, 12).Length == 0, "no samples give no samples");

        var cut = ScdGain.Gain(loud, 2, rate, -6);
        check(cut.Zip(loud, (o, i) => Math.Abs(o - i * ScdGain.Factor(-6))).Max() < 1e-6f, "cutting is plain gain");

        // DC steps from quiet to loud: the gain the limiter applies is out / (in * factor), and it never jumps in one sample.
        float[] step = [.. Enumerable.Repeat(.01f, rate / 2), .. Enumerable.Repeat(.9f, rate / 2)];
        var stepped = ScdGain.Gain(step, 1, rate, 24);
        var env = stepped.Select((o, f) => o / (step[f] * ScdGain.Factor(24))).ToArray();
        var look = (int)Math.Round(rate * .005);
        var most = (1 - env.Min()) / look + 1e-6f;
        check(env.Zip(env.Skip(1), (a, b) => Math.Abs(b - a)).Max() <= most, "the gain changes gradually");

        check(ScdGain.ShownDb(3, .5f, 1) == 3 && ScdGain.ShownDb(null, .5f, 1) == -6 && ScdGain.ShownDb(null, 2f, .05f) == 24 &&
              ScdGain.ShownDb(null, null, 1) == 0 && ScdGain.ShownDb(null, 0, 1) == ScdGain.MinDb, "an old % volume shows as dB from the file's own");
    }

    internal static float[] Sine(int rate, double frequency, float amplitude, int channels, int frames)
    {
        var samples = new float[frames * channels];
        for (var f = 0; f < frames; f++)
            for (var c = 0; c < channels; c++)
                samples[f * channels + c] = amplitude * (float)Math.Sin(2 * Math.PI * frequency * f / rate);
        return samples;
    }
}
