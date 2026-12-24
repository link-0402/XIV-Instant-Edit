using InstantEdit.Services.Animations.Preview;

/// <summary>
/// The one playhead over every actor's clip that plays through the Timeline: the longest leads, a shorter one holds its
/// last frame, all restart together at the leader's end, and a lone clip plays as it always did. The game's side (seeks,
/// plays on one framework frame) is checked in game.
/// </summary>
internal static class PlayGroupFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Rules(check);
        Group(check);
        Rounds(check);
        Restarts(check);
        Faces(check);
        Rejoins(check);
        Away(check);
        Leaves(check);
        Sounds(check);
        Sections(check);
    }

    /// <summary>
    /// Loop section: one clip and two of different lengths go round the section, never past its end and never back to frame 0, also when it
    /// ends with the clip; the shorter clip plays its own part of it. Off, nothing jumps.
    /// </summary>
    private static void Sections(Action<bool, string> report)
    {
        foreach (var (from, to, fps, speed) in new[] { (30, 60, 60f, 1f), (30, 60, 43f, 2f), (90, 120, 60f, 1f), (90, 120, 24f, 1f), (0, 45, 60f, .5f) })
            foreach (var two in new[] { false, true })
            {
                var calls = new List<string>();
                var now = 0.0;
                var group = new TimelinePlayGroup(() => now) { SpeedPercent = speed * 100 };
                var you = new Sim("you", 4, calls);
                var her = new Sim("partnerOne", 1.5f, calls);
                group.Add(you);
                if (two)
                    group.Add(her);
                void Run(float seconds)
                {
                    for (var i = 0; i < seconds * fps; i++)
                    {
                        you.Tick(speed / fps);
                        her.Tick(speed / fps);
                        now += 1 / fps;
                        group.Update();
                    }
                }
                group.Section.Set(from, to, 120);
                Run(6 / speed);
                calls.Clear();
                var (least, most, rounds, last) = (float.MaxValue, 0f, 0, you.Time);
                for (var i = 0; i < 6 / speed * fps; i++)
                {
                    Run(1 / fps);
                    least = Math.Min(least, you.Time);
                    most = Math.Max(most, you.Time);
                    if (you.Time < last - .1f)
                        rounds++;
                    last = you.Time;
                }
                var expected = 6f / ((to - from) / 30f);
                var ok = least >= from / 30f - .001f && most <= to / 30f + .001f && Math.Abs(rounds - expected) <= expected * .12f + 1 &&
                         !calls.Contains("you again");
                report(ok, $"loop section: frames {from} to {to} go round at {fps} fps, {(two ? "a shorter clip playing with it" : "alone")}, at {speed * 100}%" +
                           (ok ? "" : FormattableString.Invariant($" (time {least} to {most}, {rounds} rounds for {expected}; {string.Join(", ", calls.Take(10))})")));
                if (from >= 45 || !two)
                    continue;
                calls.Clear();
                group.Section.Toggle(120, 0, null);
                Run(5 / speed);
                report(!group.Section.On && you.Time >= 0 && !calls.Any(call => call == $"you seek {from / 30f:0.##}"),
                    $"loop section: off, frames {from} to {to} play on to the clip's end");
            }

        // Back to the start goes to the section's start: paused clips stay paused there, a shorter one on its end.
        var log = new List<string>();
        var paused = new TimelinePlayGroup();
        var one = new Fake("you", log) { PlayedSeconds = 4, TimeSeconds = 1 };
        var other = new Fake("partnerOne", log) { PlayedSeconds = 1.5f, TimeSeconds = 1 };
        paused.Add(one);
        paused.Add(other);
        paused.Update();
        paused.Pause();
        log.Clear();
        paused.ToSection(3);
        report(!paused.Playing && log.SequenceEqual(["you pause", "you seek 3", "partnerOne pause", "partnerOne hold 1.5"]),
            "loop section: back to the start puts paused clips on its start " + (paused.Playing ? "(playing)" : ""));
    }

    /// <summary>
    /// A clip that started over by itself (its own play from frame 0, which the member tells the group) isn't played again: its frame-0
    /// events already fired from that play. The group hears of it on its update after the workspace's own, the same framework frame.
    /// </summary>
    private static void Restarts(Action<bool, string> report)
    {
        void check(bool ok, string message, List<string> calls) => report(ok, ok ? message : $"{message} ({string.Join(", ", calls)})");

        var calls = new List<string>();
        var group = new TimelinePlayGroup();
        var you = new Fake("you", calls) { PlayedSeconds = 7.33f, TimeSeconds = 1 };
        var partnerOne = new Fake("partnerOne", calls) { PlayedSeconds = 2.33f, TimeSeconds = 1 };
        group.Add(you);
        group.Add(partnerOne);
        group.Update();
        you.TimeSeconds = 2.4f;
        partnerOne.TimeSeconds = 2.33f;
        group.Update();
        // The shorter clip holds its end; a look reload plays it from frame 0 in this frame's workspace update.
        calls.Clear();
        you.TimeSeconds = 2.45f;
        partnerOne.Restarted = true;
        group.Update();
        check(calls.SequenceEqual(["you again"]),
            "play group: a clip its own play started from frame 0 plays nothing again on that update, the others play again with it [double sound; cell 9; RF3]", calls);
        calls.Clear();
        group.TogglePlay();
        group.TogglePlay();
        check(calls.SequenceEqual(["you pause", "partnerOne pause", "you resume", "partnerOne resume"]),
            "play group: a held clip that started over by itself holds its end no more: Play resumes it [double sound]", calls);

        calls.Clear();
        group.Replay();
        you.TimeSeconds = 0.02f;
        partnerOne.TimeSeconds = 0.02f;
        group.Update();
        check(calls.SequenceEqual(["you again", "partnerOne again"]), "play group: Replay plays every clip from frame 0 once [guard]", calls);

        // Paused with the shorter clip held on its end, a look reload starts it again: paused first, then put back on its end, and it still
        // holds there, so Play leaves it paused.
        calls.Clear();
        group.SetFrame(5);
        partnerOne.Restarted = true;
        group.Update();
        var rejoined = calls.ToList();
        calls.Clear();
        group.TogglePlay();
        check(rejoined.SequenceEqual(["you pause", "you seek 5", "partnerOne pause", "partnerOne hold 2.33", "partnerOne pause", "partnerOne seek 2.33"]) &&
              calls.SequenceEqual(["you resume"]),
            "play group: a held clip started again while paused is paused, then put back on its end, and holds there [F2; double sound]", rejoined.Concat(calls).ToList());
    }

    /// <summary>
    /// A face over a body's build is a member on the body's time. The body loops by itself; the game drops the face at its end, and only a
    /// play starts it again. Read on its end frame, the leader restarted every clip and the face played again; when the loop came first (off
    /// the frame grid: another Speed, a frame rate that isn't 30) nothing played again and the face stayed off, round after round (in game
    /// 2026-12-02). The face plays every round, as leader and as follower, as long as its body, shorter or longer (a longer one starts over
    /// with its body's round), and the other clip plays again only when the whole group does [double sound].
    /// </summary>
    private static void Faces(Action<bool, string> report)
    {
        foreach (var (leads, faceFrames, bodyFrames, fps) in new[]
                 {
                     (true, 168, 168, 43f), (false, 168, 168, 43f), (true, 90, 168, 43f), (false, 90, 168, 57f), (true, 168, 168, 30f), (false, 168, 168, 60f),
                     (true, 90, 70, 43f), (false, 90, 70, 57f),
                 })
        {
            var calls = new List<string>();
            var now = 0.0;
            var group = new TimelinePlayGroup(() => now);
            var body = bodyFrames / 30f;
            var you = new Sim("you", body, calls) { FaceLength = faceFrames / 30f };
            var her = new Sim("partnerOne", body, calls);
            group.Add(leads ? you : her);
            group.Add(leads ? her : you);
            var (rounds, missing, before) = (0, 0, 0f);
            for (var i = 0; i < (int)(5.5f * body * fps); i++)
            {
                you.Tick(1 / fps);
                her.Tick(1 / fps);
                now += 1 / fps;
                group.Update();
                // The first update starts both from frame 0; the rounds after it are the ones checked.
                if (i == 0)
                    calls.Clear();
                if (you.Time < before - 1)
                    rounds++;
                before = you.Time;
                // A tenth of a second into the round until a tenth before the face's end (or its body's, when that comes first), the face is on.
                if (you.Time > .1f && you.Time < Math.Min(faceFrames, bodyFrames) / 30f - .1f && !you.FaceOn)
                    missing++;
            }
            var facePlays = calls.Count(call => call is "you over" or "you again");
            var together = calls.Count(call => call == "you again") == calls.Count(call => call == "partnerOne again");
            var ok = rounds == 5 && missing == 0 && facePlays == rounds && together && !calls.Any(call => call.Contains("hold", StringComparison.Ordinal));
            report(ok,
                $"play group: a {faceFrames}-frame face over a {bodyFrames}-frame body that loops by itself plays every round at {fps} fps, {(leads ? "leading" : "following")}; the other clip plays again only with the whole group [double sound]" +
                (ok ? "" : $" (rounds {rounds}, updates without the face {missing}, {string.Join(", ", calls.Take(14))})"));
        }
    }

    /// <summary>
    /// A pause holds the sounds the clip started (the music kept playing under a paused dance, 2026-11-19): positional ones near
    /// the actor begun since the play, never the zone's (housing, environment, the Orchestrion) or ones older than the play.
    /// </summary>
    private static void Sounds(Action<bool, string> check)
    {
        // The dance's music on the actor's root and its song on a bone 1 m up, 4 s into a play 4 s ago.
        check(AnimationPreviewRules.ClipSound(positional: true, bypassesVolume: false, distance: 0, elapsed: 4.01f, sincePlay: 4) &&
              AnimationPreviewRules.ClipSound(true, false, 1.1f, 4.01f, 4),
            "pause sounds: the clip's music and song are held");
        check(AnimationPreviewRules.ClipSound(true, false, 0.7f, 0.27f, 6), "pause sounds: a footstep the clip just played is held");
        check(!AnimationPreviewRules.ClipSound(true, true, 0, 1, 4), "pause sounds: a housing or Orchestrion sound plays on");
        check(!AnimationPreviewRules.ClipSound(true, false, 0, 5118, 4), "pause sounds: a sound older than the play plays on");
        check(!AnimationPreviewRules.ClipSound(true, false, 8, 1, 4), "pause sounds: a sound far from the actor plays on");
        check(!AnimationPreviewRules.ClipSound(false, false, 0, 1, 4), "pause sounds: a sound without a place plays on");
        check(!AnimationPreviewRules.ClipSound(true, false, float.NaN, float.NaN, 4), "pause sounds: an unreadable sound plays on");
        // A redraw plays the clip again and pauses it at once; its music starts 67 ms later (in game, 2026-11-19).
        check(AnimationPreviewRules.HoldsLateSounds(paused: true, sincePause: 0.067) && AnimationPreviewRules.HoldsLateSounds(true, 0),
            "pause sounds: a sound the clip starts just after the pause is held too");
        check(!AnimationPreviewRules.HoldsLateSounds(true, 5) && !AnimationPreviewRules.HoldsLateSounds(false, 0.067) &&
              !AnimationPreviewRules.HoldsLateSounds(true, double.NaN),
            "pause sounds: long after the pause, or playing, new sounds play on");
    }

    /// <summary>
    /// After a play again the game blends the new round in from the old one, which keeps the most weight for about 0.17 s
    /// (seen in game, 2026-11-02). Read from that control, the leader still stood on its end: the shorter clip was held
    /// again, and when the new round took over, every clip played again a second time. A member reads its newest round.
    /// </summary>
    private static void Rounds(Action<bool, string> report)
    {
        void check(bool ok, string message, List<string> calls) => report(ok, ok ? message : $"{message} ({string.Join(", ", calls)})");

        // The old round on its end, then the new one a frame in, as the game held them the update after a play again.
        ReadOnlySpan<float> blending = [0.99f, 0.01f];
        report(AnimationPreviewRules.PickControl(blending, newest: true) == 1 && AnimationPreviewRules.PickControl(blending, newest: false) == 0 &&
               AnimationPreviewRules.PickControl([0.5f, 0.5f], newest: false) == 0 && AnimationPreviewRules.PickControl([], newest: true) == -1,
            "play group: a member's time is its newest round's; the most weight picks the old round");
        // A play binds the clip's control a frame before the game starts it at 0 (in game 2026-11-26), which undoes a seek written
        // then: the seek waits for the newest round to run.
        report(AnimationPreviewRules.Unstarted(paused: false, [0f]) && AnimationPreviewRules.Unstarted(false, [1f, 0f]) &&
               !AnimationPreviewRules.Unstarted(false, [1f]) && !AnimationPreviewRules.Unstarted(false, [0f, 1f]) &&
               !AnimationPreviewRules.Unstarted(paused: true, [0f]) && !AnimationPreviewRules.Unstarted(false, []),
            "seek: a playing clip's newest control at speed 0 isn't started yet; running, paused or without controls it is");
        // Right after a redraw the game gives a play's control the clip's time from before it, 50 frames in (in game 2026-12-23).
        report(AnimationPreviewRules.CarriedOver(50 / 30f, played: .05f) && !AnimationPreviewRules.CarriedOver(0, .05f) &&
               !AnimationPreviewRules.CarriedOver(.05f, .05f) && !AnimationPreviewRules.CarriedOver(float.NaN, .05f),
            "play from 0: a control that took its time from before a redraw goes back to the start, one that started at 0 is left alone");

        var calls = new List<string>();
        var group = new TimelinePlayGroup();
        var you = new Fake("you", calls) { PlayedSeconds = 9.33f, TimeSeconds = 1 };
        var partnerOne = new Fake("partnerOne", calls) { PlayedSeconds = 2.33f, TimeSeconds = 1 };
        group.Add(you);
        group.Add(partnerOne);
        group.Update();
        you.TimeSeconds = 2.33f;
        partnerOne.TimeSeconds = 2.33f;
        group.Update();
        you.TimeSeconds = 9.33f;
        you.AtEnd = true;
        group.Update();
        calls.Clear();
        you.TimeSeconds = 0.017f;
        you.AtEnd = false;
        partnerOne.TimeSeconds = 0.017f;
        partnerOne.AtEnd = false;
        group.Update();
        you.TimeSeconds = 0.2f;
        partnerOne.TimeSeconds = 0.2f;
        group.Update();
        check(calls.Count == 0 && group.SharedSeconds == 0.2f,
            "play group: the updates after both play again find both on their new round: the shorter isn't held again, nothing plays a second time", calls);
    }

    /// <summary>
    /// A clip played again after a redraw (cell 9, Q2) goes back onto the shared frame and the others play on untouched: no play again,
    /// the shared time not reset. Its control binds a frame or more after the play (its time null until then), and the game starts it at
    /// 0 a frame after that, which can undo the seek for a frame (about 0.02 s, the seek probe of 2026-11-26): while it comes back its time
    /// leads nothing, so that frame restarts nobody. A clip told started with no play of its own restarts with the others, as before.
    /// </summary>
    private static void Rejoins(Action<bool, string> report)
    {
        void check(bool ok, string message, List<string> calls) => report(ok, ok ? message : $"{message} ({string.Join(", ", calls)})");
        (TimelinePlayGroup Group, Fake You, Fake Her, List<string> Calls) Two()
        {
            var calls = new List<string>();
            var group = new TimelinePlayGroup();
            var you = new Fake("you", calls) { PlayedSeconds = 7.33f, TimeSeconds = 3 };
            var her = new Fake("partnerOne", calls) { PlayedSeconds = 7.33f, TimeSeconds = 3 };
            group.Add(you);
            group.Add(her);
            // Joined (both play again), then both on 3 s.
            group.Update();
            group.Update();
            calls.Clear();
            return (group, you, her, calls);
        }

        // (a) The partner played again after a redraw while the group plays (its control not bound yet, then bound at 0, then on the frame).
        {
            var (group, you, her, calls) = Two();
            her.Restarted = true;
            her.How = GroupStart.ToFrame;
            her.TimeSeconds = null;
            you.TimeSeconds = 3.5f;
            group.Update();
            var shared = group.SharedSeconds;
            you.TimeSeconds = 3.52f;
            her.TimeSeconds = 0;
            group.Update();
            you.TimeSeconds = 3.54f;
            her.TimeSeconds = 3.54f;
            group.Update();
            you.TimeSeconds = 3.56f;
            her.TimeSeconds = 3.56f;
            group.Update();
            check(calls.SequenceEqual(["partnerOne seek 3.52"]) && shared == 3.5f && group.SharedSeconds == 3.56f,
                "play group: a clip played again after a redraw goes onto the shared frame once it binds; the others play on, the shared time goes on [cell 9; Q2; a]", calls);
        }
        // (b) The same with the leader: while it comes back the other clip's time leads, and its start at 0.02 s restarts nobody.
        {
            var (group, you, her, calls) = Two();
            you.Restarted = true;
            you.How = GroupStart.ToFrame;
            you.TimeSeconds = null;
            her.TimeSeconds = 3.5f;
            group.Update();
            var shared = group.SharedSeconds;
            you.TimeSeconds = 0;
            her.TimeSeconds = 3.52f;
            group.Update();
            you.TimeSeconds = 0.02f;
            her.TimeSeconds = 3.54f;
            group.Update();
            you.TimeSeconds = 3.56f;
            her.TimeSeconds = 3.56f;
            group.Update();
            you.TimeSeconds = 3.58f;
            her.TimeSeconds = 3.58f;
            group.Update();
            check(calls.SequenceEqual(["you seek 3.52", "you seek 3.54"]) && shared == 3.5f && group.SharedSeconds == 3.58f,
                "play group: the leader played again after a redraw goes onto the shared frame; the frame the game starts it at 0.02 s restarts nobody [cell 9; Q2; b]", calls);
        }
        // Paused: the clip played again is paused, then put on the shared frame; the others aren't told anything.
        {
            var (group, you, her, calls) = Two();
            group.Pause();
            calls.Clear();
            her.Restarted = true;
            her.How = GroupStart.ToFrame;
            her.TimeSeconds = null;
            group.Update();
            check(calls.SequenceEqual(["partnerOne pause", "partnerOne seek 3"]),
                "play group: paused, a clip played again after a redraw is paused, then put on the shared frame [cell 9; F2]", calls);
        }
        // (c) Told started with no play of its own (Live over a preview that plays on): every clip restarts together, as before.
        {
            var (group, you, her, calls) = Two();
            her.Restarted = true;
            her.How = GroupStart.NoPlay;
            group.Update();
            check(calls.SequenceEqual(["you again", "partnerOne again"]) && group.SharedSeconds == 0,
                "play group: a clip told started with no play of its own restarts with every other clip, as before [cell 9; c]", calls);
        }
    }

    /// <summary>
    /// A redraw takes a member's body away for a while (a look reload, a redraw from outside): its control is gone, so it reads no time and no
    /// end, and once the body shows its rules play it again, which it tells the group as a replay onto the shared frame. Until it is back it leads
    /// nothing and restarts nobody: the others play on, the shared time runs from them, or by the time passed when none stands in, so the clip
    /// coming back lands on it at any frame rate (the review's sim, 2026-11-26: frozen, a leader was set back every two updates forever below
    /// 60 fps). The clips here run by themselves on a clock of their own, one update a frame.
    /// </summary>
    private static void Away(Action<bool, string> report)
    {
        // The calls a failing check got and what it read go with its message.
        void check(bool ok, string message, List<string> calls, FormattableString? read = null) =>
            report(ok, ok ? message : $"{message} ({(read == null ? "" : FormattableString.Invariant(read) + "; ")}{string.Join(", ", calls.Take(12))}{(calls.Count > 12 ? $", {calls.Count} in all" : "")})");
        int Seeks(List<string> calls, string name) => calls.Count(call => call.StartsWith($"{name} seek", StringComparison.Ordinal));
        // At the play bar's Speed (1 for 100%): the clips run that much faster than the clock.
        (TimelinePlayGroup Group, Sim You, Sim Her, List<string> Calls, Action<int> Run) Two(float yours, float hers, float fps, float speed = 1)
        {
            var calls = new List<string>();
            var now = 0.0;
            var group = new TimelinePlayGroup(() => now) { SpeedPercent = speed * 100 };
            var you = new Sim("you", yours, calls);
            var her = new Sim("partnerOne", hers, calls);
            group.Add(you);
            group.Add(her);
            void Run(int updates)
            {
                for (var i = 0; i < updates; i++)
                {
                    you.Tick(speed / fps);
                    her.Tick(speed / fps);
                    now += 1 / fps;
                    group.Update();
                }
            }
            return (group, you, her, calls, Run);
        }

        // The leader's body away for 30 updates while the other clip plays: nobody plays again (its frame-0 sound), nobody is set back to 0.
        foreach (var fps in new[] { 60f, 43f })
        {
            var (group, you, her, calls, run) = Two(7.33f, 6f, fps);
            run((int)(3 * fps));
            calls.Clear();
            you.Redraw(30);
            var forward = true;
            var last = group.SharedSeconds;
            for (var i = 0; i < 90; i++)
            {
                run(1);
                forward &= group.SharedSeconds >= last - PlayGroupRules.Drift;
                last = group.SharedSeconds;
            }
            check(!calls.Any(call => call.StartsWith("partnerOne", StringComparison.Ordinal)) && !calls.Contains("you again") && forward &&
                  Math.Abs(you.Time - her.Time) <= PlayGroupRules.Drift && Seeks(calls, "you") <= 3,
                $"play group: the leader's body away 30 updates at {fps} fps: the other clip plays on untouched, the shared time goes on, the leader comes back onto it [R-F1]",
                calls);
        }
        // Both bodies away: nobody plays again, the shared time runs by the time passed, and each comes back onto it.
        {
            var (group, you, her, calls, run) = Two(7.33f, 6f, 50);
            run(150);
            calls.Clear();
            var start = group.SharedSeconds;
            you.Redraw(30);
            her.Redraw(40);
            run(100);
            check(!calls.Any(call => call.EndsWith(" again", StringComparison.Ordinal)) && Math.Abs(group.SharedSeconds - (start + 2)) <= PlayGroupRules.Drift &&
                  Math.Abs(you.Time - group.SharedSeconds) <= PlayGroupRules.Drift && Math.Abs(her.Time - group.SharedSeconds) <= PlayGroupRules.Drift &&
                  Seeks(calls, "you") <= 3 && Seeks(calls, "partnerOne") <= 3,
                "play group: both bodies away: nobody plays again, the shared time runs on by the time passed, both come back onto it [R-F1]",
                calls, $"shared {start} -> {group.SharedSeconds}");
        }
        // A shorter clip held at its end while the leader's body is away: with no clip to stand in, the shared time runs by the time passed, so the
        // leader comes back onto it and the held clip restarts when the leader's round ends (frozen, the leader was set back forever and it never did).
        {
            var (group, you, her, calls, run) = Two(7.33f, 2.33f, 50);
            run(200);
            calls.Clear();
            you.Redraw(30);
            var restarted = -1;
            for (var i = 0; i < 250 && restarted < 0; i++)
            {
                run(1);
                if (calls.Contains("partnerOne again"))
                    restarted = i + 1;
            }
            // From 3.98 s the round ends at 7.33 s: about 168 updates on.
            check(restarted is >= 160 and <= 175 && !calls.Contains("you again") && Seeks(calls, "you") <= 3,
                "play group: a shorter clip held at its end restarts when the leader's round ends, its body away a while before [R-F1]", calls, $"update {restarted}");
        }
        // The leader's body away past its round's end: the round ends on time, the held clip plays again, and the leader comes back onto it.
        {
            var (group, you, her, calls, run) = Two(7.33f, 2.33f, 50);
            run(200);
            calls.Clear();
            you.Redraw(200);
            var restarted = -1;
            for (var i = 0; i < 250; i++)
            {
                run(1);
                if (restarted < 0 && calls.Contains("partnerOne again"))
                    restarted = i + 1;
            }
            check(restarted is >= 160 and <= 175 && calls.Count(call => call == "partnerOne again") == 1 && Math.Abs(you.Time - her.Time) <= PlayGroupRules.Drift &&
                  Seeks(calls, "partnerOne") == 0,
                "play group: the leader's body away past its end: the round ends on time, the held clip plays again, the leader comes back onto it [R-F1]",
                calls, $"update {restarted}");
        }
        // The rejoin with no clip to stand in (the other held at its end), at 50 fps and below 30: the leader played again after a redraw is
        // back in a few updates.
        foreach (var fps in new[] { 50f, 25f })
        {
            var (group, you, her, calls, run) = Two(7.33f, 2.33f, fps);
            run((int)(4 * fps));
            calls.Clear();
            var start = group.SharedSeconds;
            you.Redraw(1);
            run((int)fps);
            check(Seeks(calls, "you") <= 3 && Math.Abs(you.Time - group.SharedSeconds) <= PlayGroupRules.Drift && Math.Abs(group.SharedSeconds - (start + 1)) <= PlayGroupRules.Drift &&
                  !calls.Contains("partnerOne again"),
                $"play group: at {fps} fps the leader played again after a redraw, nothing standing in, is back on the shared frame in a few updates [R-F1]",
                calls, $"shared {start} -> {group.SharedSeconds}");
        }
        // GPose's motion paused: the clips stand still while the group plays on (nothing tells it). The leader played again after a redraw,
        // nothing standing in, lands on the shared frame and carries it from there: the clock doesn't run ahead of it and set it back, also
        // below 30 fps, where a frame of the clock is more than the frame it may be off.
        foreach (var fps in new[] { 50f, 29f, 20f })
        {
            var (group, you, her, calls, run) = Two(7.33f, 2.33f, fps);
            run((int)(4 * fps));
            calls.Clear();
            you.Frozen = her.Frozen = true;
            var start = group.SharedSeconds;
            you.Redraw(1);
            run((int)(2 * fps));
            check(Seeks(calls, "you") <= 3 && Math.Abs(you.Time - group.SharedSeconds) <= PlayGroupRules.Drift && group.SharedSeconds - start <= 3 / fps &&
                  !calls.Any(call => call.EndsWith(" again", StringComparison.Ordinal)),
                $"play group: at {fps} fps with GPose's motion paused the leader coming back, nothing standing in, stays on its frame and the shared time with it [R-F1]",
                calls, $"shared {start} -> {group.SharedSeconds}, you {you.Time}");
        }
        // A shorter clip that loops standing in for the leader whose body is away: above 100% Speed or below 30 fps its own loop steps over its
        // one-frame hold window. That loop isn't the leader's round ending: it is held on its end, and the round goes on by the clock.
        foreach (var (fps, speed) in new[] { (43f, 2f), (28f, 2f), (30f, 1.5f), (20f, 1f) })
        {
            var (group, you, her, calls, run) = Two(7.33f, 6f, fps, speed);
            run((int)(4.5f * fps / speed));
            calls.Clear();
            var start = group.SharedSeconds;
            // Away until a little before the leader's end, its body still away.
            var updates = (int)((7.1f - start) * fps / speed);
            you.Redraw(updates + 5);
            run(updates);
            check(!calls.Any(call => call.EndsWith(" again", StringComparison.Ordinal)) && calls.Contains("partnerOne hold 6") &&
                  group.SharedSeconds is > 6.8f and < 7.33f,
                $"play group: at {fps} fps and {speed * 100}% a shorter clip that loops, standing in for the leader away, holds its end; the round goes on [R-F1]",
                calls, $"shared {start} -> {group.SharedSeconds}");
        }
        // The group paused: the shared time stands while the leader's body is away, and it comes back paused on that frame.
        {
            var (group, you, her, calls, run) = Two(7.33f, 2.33f, 50);
            run(200);
            group.TogglePlay();
            calls.Clear();
            var start = group.SharedSeconds;
            you.Redraw(30);
            run(50);
            check(group.SharedSeconds == start && !calls.Any(call => call.EndsWith(" again", StringComparison.Ordinal)) && calls.Contains("you pause") &&
                  Math.Abs(you.Time - start) <= PlayGroupRules.Drift,
                "play group: paused, the shared time stands while the leader's body is away, and it comes back paused on that frame [R-F1]",
                calls, $"shared {start} -> {group.SharedSeconds}, you {you.Time}");
        }

        // A clip the loader played comes back after a redraw by its playback's own replay, which tells the group nothing (review LM2). The leader
        // read 0 with nothing on its way back, so its time went back past the seam and every other clip played again from frame 0.
        foreach (var fps in new[] { 60f, 43f })
        {
            var (group, you, her, calls, run) = Two(7.33f, 6f, fps);
            you.Own = true;
            run((int)(3 * fps));
            calls.Clear();
            you.Redraw(30);
            run(90);
            check(!calls.Any(call => call.EndsWith(" again", StringComparison.Ordinal)) && !calls.Any(call => call.StartsWith("partnerOne", StringComparison.Ordinal)) &&
                  Math.Abs(you.Time - her.Time) <= PlayGroupRules.Drift && Math.Abs(her.Time - group.SharedSeconds) <= PlayGroupRules.Drift && Seeks(calls, "you") <= 3,
                $"play group: at {fps} fps the leader its playback played again after a redraw, unmarked, restarts nobody and comes back onto the shared time [LM2]",
                calls, $"shared {group.SharedSeconds}, you {you.Time}, her {her.Time}");
        }
        // Away past the round's end: the group's play again finds no body (held, or refused), so the playback's own replay still brings the
        // leader back later, at 0 and unmarked: it comes back onto the shared time, the held clip played again once, on time.
        {
            var (group, you, her, calls, run) = Two(7.33f, 2.33f, 50);
            you.Own = true;
            run(200);
            calls.Clear();
            you.Redraw(200);
            var restarted = -1;
            for (var i = 0; i < 250; i++)
            {
                run(1);
                if (restarted < 0 && calls.Contains("partnerOne again"))
                    restarted = i + 1;
            }
            check(restarted is >= 160 and <= 175 && calls.Count(call => call == "partnerOne again") == 1 && Math.Abs(you.Time - her.Time) <= PlayGroupRules.Drift &&
                  Math.Abs(you.Time - group.SharedSeconds) <= PlayGroupRules.Drift,
                "play group: the leader away past its end, the group's play again held: its playback's own replay later comes back onto the shared time, restarting nobody [LM2]",
                calls, $"update {restarted}, shared {group.SharedSeconds}, you {you.Time}");
        }
        // The same for a clip that doesn't lead.
        {
            var (group, you, her, calls, run) = Two(7.33f, 6f, 50);
            her.Own = true;
            run(150);
            calls.Clear();
            her.Redraw(30);
            run(90);
            check(!calls.Any(call => call.EndsWith(" again", StringComparison.Ordinal)) && !calls.Any(call => call.StartsWith("you", StringComparison.Ordinal)) &&
                  Math.Abs(you.Time - her.Time) <= PlayGroupRules.Drift && Math.Abs(you.Time - group.SharedSeconds) <= PlayGroupRules.Drift && Seeks(calls, "partnerOne") <= 3,
                "play group: a clip that doesn't lead, played again by its playback after a redraw, unmarked, restarts nobody and comes back onto the shared time [LM2]",
                calls, $"shared {group.SharedSeconds}, you {you.Time}, her {her.Time}");
        }
        // Paused while its body is away: the pause read no time, so the playback's replay comes back paused on frame 0, and stood there until a
        // scrub or Play. It is put on the shared frame, as a rules replay is.
        {
            var (group, you, her, calls, run) = Two(7.33f, 2.33f, 50);
            you.Own = true;
            run(200);
            you.Redraw(30);
            run(5);
            group.TogglePlay();
            calls.Clear();
            var start = group.SharedSeconds;
            run(50);
            check(group.SharedSeconds == start && !calls.Any(call => call.EndsWith(" again", StringComparison.Ordinal)) &&
                  calls.Contains(FormattableString.Invariant($"you seek {start:0.##}")) && Math.Abs(you.Time - start) <= PlayGroupRules.Drift,
                "play group: paused while the leader's body is away, its playback's own replay comes back paused onto the shared frame [LM2]",
                calls, $"shared {start} -> {group.SharedSeconds}, you {you.Time}");
        }
        // A leader that doesn't loop, dropped by the game at its end, reads as a body away; the group's play again brings it back, from frame 0,
        // a frame after the play. That isn't a replay after a redraw: it leads again from the first update it reads a time (its time is the
        // shared one), nobody sought, nothing played twice.
        {
            var (group, you, her, calls, run) = Two(7.33f, 6f, 50);
            you.Loops = false;
            run(150);
            calls.Clear();
            var played = -1;
            for (var i = 0; i < 300 && played < 0; i++)
            {
                run(1);
                if (calls.Contains("you again"))
                    played = i;
            }
            var leads = true;
            for (var i = 0; i < 50; i++)
            {
                run(1);
                leads &= you.TimeSeconds is not { } time || group.SharedSeconds == time;
            }
            check(played >= 0 && calls.Count(call => call == "you again") == 1 && calls.Count(call => call == "partnerOne again") == 1 && Seeks(calls, "you") == 0 &&
                  leads && you.Time is > .9f and < 1.1f,
                "play group: a leader that doesn't loop, dropped at its end, plays again with the others and leads again, not taken for a replay after a redraw [LM2]",
                calls, $"shared {group.SharedSeconds}, you {you.Time}");
        }
    }

    /// <summary>
    /// A group that drops to one clip lets it play as a lone clip: one the group held at its end (paused there) while the group played is let go,
    /// and plays again from frame 0, as a lone clip at its end does (the game's own loop, or SyncEnd for one that doesn't loop, which isn't armed
    /// after the group's hold); the play bar reads playing. A group the user paused stays paused (review LM4).
    /// </summary>
    private static void Leaves(Action<bool, string> report)
    {
        void check(bool ok, string message, List<string> calls) => report(ok, ok ? message : $"{message} ({string.Join(", ", calls)})");
        (TimelinePlayGroup Group, Sim You, Sim Her, List<string> Calls, Action<int> Run) Held()
        {
            var calls = new List<string>();
            var now = 0.0;
            var group = new TimelinePlayGroup(() => now);
            var you = new Sim("you", 7.33f, calls);
            var her = new Sim("partnerOne", 2.33f, calls);
            group.Add(you);
            group.Add(her);
            void Run(int updates)
            {
                for (var i = 0; i < updates; i++)
                {
                    you.Tick(.02f);
                    her.Tick(.02f);
                    now += .02;
                    group.Update();
                }
            }
            Run(200);
            return (group, you, her, calls, Run);
        }

        {
            var (group, you, her, calls, run) = Held();
            var wasHeld = calls.Contains("partnerOne hold 2.33") && her.Paused;
            calls.Clear();
            group.Remove(you);
            run(1);
            var first = group.Playing;
            run(1);
            check(wasHeld && calls.SequenceEqual(["partnerOne resume", "partnerOne again"]) && first && group.Playing && !her.Paused && !group.Grouped,
                "play group: the other clip leaves while the group plays and holds the shorter one at its end: that one plays again, the play bar reads playing [LM4]",
                calls);
        }
        {
            var (group, you, her, calls, run) = Held();
            group.TogglePlay();
            calls.Clear();
            group.Remove(you);
            run(2);
            check(calls.Count == 0 && !group.Playing && her.Paused,
                "play group: the other clip leaves a group the user paused: the one held at its end stays paused [LM4]", calls);
        }
    }

    /// <summary>
    /// A clip as the game runs it, one update a frame: it plays on by itself and loops at its end. A redraw takes its body away for some updates
    /// (no time, no end); then its rules play it again (a replay onto the shared frame): its control binds a frame later at speed 0, where a seek
    /// waits, and runs the frame after, from that seek (38cf904e) or else from 0. A play again while the body is away is held, as the rules hold it.
    /// </summary>
    private sealed class Sim(string name, float length, List<string> calls) : IPlayGroupMember
    {
        private int away;
        private bool replayed, unbound, unstarted, paused, held, dropped, binding;
        private float? startSeek, hold;
        public float Time { get; private set; }
        // GPose's motion paused: the clip stands still where it is (a seek still moves it), and its own pause reads nothing of it.
        public bool Frozen;
        // Played again after a redraw by its playback (a clip the loader played: no rules mark that replay, review LM2): it tells the group
        // nothing, and paused it comes back on the time its pause held, the clip's start when it paused while its body was away (PlaybackHold.Replays).
        public bool Own;
        // A clip that doesn't loop: at its end the game drops it (no time, no end) until something plays it again.
        public bool Loops = true;
        // A face this long plays over the clip, which is its body (the member reads the body's time and end): the game drops the face at
        // its end, and only a play starts it again.
        public float? FaceLength;
        private float faceTime;
        public bool FaceOn { get; private set; }
        public bool OverBody => FaceLength != null;
        public string ActorName => name;
        public float? PlayedSeconds => length;
        public float? TimeSeconds => away > 0 || unbound || dropped ? null : Time;
        public bool? AtEnd => TimeSeconds == null ? null : Time >= length - .001f;
        public bool Paused => paused || held;
        public void Redraw(int updates) => away = updates;
        public void Tick(float dt)
        {
            if (away > 0)
            {
                if (--away == 0)
                    (replayed, unbound) = (true, true);
                return;
            }
            // The playback's own replay is paused for a clip held at its end too: the hold is its pause.
            var still = Own ? Paused : paused;
            if (binding)
            {
                binding = false;
                return;
            }
            if (unbound)
            {
                // A paused one is played again paused on the time it was given (cells 6, 8).
                (unbound, unstarted, Time) = (false, true, still ? Own ? hold ?? 0 : Time : 0);
                return;
            }
            if (unstarted)
            {
                (unstarted, Time) = (false, still ? startSeek ?? Time : (startSeek ?? 0) + (Frozen ? 0 : dt));
                startSeek = null;
                return;
            }
            if (paused || held || Frozen)
                return;
            Time += dt;
            if (FaceOn && (faceTime += dt) >= FaceLength)
                FaceOn = false;
            if (Time >= length && Loops)
                Time -= length;
            else if (Time >= length)
                dropped = true;
        }
        public GroupStart TakeStarted()
        {
            var was = replayed;
            replayed = false;
            return was && !Own ? GroupStart.ToFrame : GroupStart.None;
        }
        public void Seek(float seconds)
        {
            calls.Add(FormattableString.Invariant($"{name} seek {seconds:0.##}"));
            if (unstarted)
                startSeek = seconds;
            if (Paused)
                hold = seconds;
            Time = seconds;
        }
        public void Hold(float seconds)
        {
            calls.Add(FormattableString.Invariant($"{name} hold {seconds:0.##}"));
            (Time, held, hold) = (seconds, true, seconds);
        }
        public void PlayAgain()
        {
            calls.Add($"{name} again");
            if (away > 0 || unbound)
                return;
            // Dropped, it reads no control on the update after the play either, until the play's control binds: a gap the group reads as away.
            if (dropped)
                (dropped, unbound, binding) = (false, true, true);
            (Time, held, paused, hold) = (0, false, false, null);
            (faceTime, FaceOn) = (0, OverBody);
        }
        public void PlayOver()
        {
            calls.Add($"{name} over");
            (faceTime, FaceOn) = (0, OverBody);
        }
        public void Pause()
        {
            calls.Add($"{name} pause");
            // Already paused (held at its end) the pause does nothing; else it holds the time it reads, none while the body is away.
            if (!Paused)
                hold = TimeSeconds ?? hold;
            paused = true;
        }
        public void Resume()
        {
            calls.Add($"{name} resume");
            (paused, held, hold) = (false, false, null);
        }
    }

    /// <summary>A clip that logs what the group tells it.</summary>
    private sealed class Fake(string name, List<string> calls) : IPlayGroupMember
    {
        public string ActorName => name;
        public float? PlayedSeconds { get; set; }
        public float? TimeSeconds { get; set; }
        // As a real member reads both from one control: without a time it has no end either [R-F1].
        private bool? atEnd = false;
        public bool? AtEnd { get => TimeSeconds == null ? null : atEnd; set => atEnd = value; }
        public bool Paused { get; set; }
        public bool OverBody { get; set; }
        public bool Restarted;
        // How its own play started it: from frame 0 unless a test says otherwise.
        public GroupStart How = GroupStart.FromStart;
        public GroupStart TakeStarted()
        {
            var was = Restarted;
            Restarted = false;
            return was ? How : GroupStart.None;
        }
        public void Seek(float seconds) => calls.Add(FormattableString.Invariant($"{name} seek {seconds:0.##}"));
        public void Hold(float seconds) => calls.Add(FormattableString.Invariant($"{name} hold {seconds:0.##}"));
        public void PlayAgain() => calls.Add($"{name} again");
        public void PlayOver() => calls.Add($"{name} over");
        public void Pause() => calls.Add($"{name} pause");
        public void Resume() => calls.Add($"{name} resume");
    }

    private static void Group(Action<bool, string> report)
    {
        void check(bool ok, string message, List<string> calls) => report(ok, ok ? message : $"{message} ({string.Join(", ", calls)})");

        var calls = new List<string>();
        var group = new TimelinePlayGroup();
        var you = new Fake("you", calls) { PlayedSeconds = 7.33f, TimeSeconds = 1 };
        var partnerOne = new Fake("partnerOne", calls) { PlayedSeconds = 2.33f, TimeSeconds = 1 };
        group.Add(you);
        group.Update();
        check(calls.Count == 0 && !group.Grouped, "play group: one clip alone is never told anything", calls);

        group.Add(partnerOne);
        group.Update();
        check(group.Grouped && calls.SequenceEqual(["you again", "partnerOne again"]),
            "play group: a second clip joining while playing restarts both together", calls);

        calls.Clear();
        you.TimeSeconds = 2;
        partnerOne.TimeSeconds = 2;
        group.Update();
        you.TimeSeconds = 7.33f;
        you.AtEnd = true;
        partnerOne.TimeSeconds = 2.33f;
        group.Update();
        check(calls.Where(call => !call.Contains("hold")).SequenceEqual(["you again", "partnerOne again"]),
            "play group: at the leader's end both play again on one update", calls);

        calls.Clear();
        group.Update();
        check(!calls.Contains("you again"), "play group: the old control still at its end the frame after doesn't restart them again", calls);

        calls.Clear();
        you.AtEnd = false;
        group.SetFrame(4);
        check(calls.SequenceEqual(["you pause", "you seek 4", "partnerOne pause", "partnerOne hold 2.33"]) && !group.Playing && group.SharedSeconds == 4,
            "play group: a step pauses both and puts each on the frame, a shorter one on its end", calls);

        calls.Clear();
        group.TogglePlay();
        check(calls.SequenceEqual(["you resume"]) && group.Playing, "play group: Play resumes the clips not holding their end", calls);

        check(group.EndSeconds == 7.33f && group.ShorterEnds.SequenceEqual([("partnerOne", 2.33f)]), "play group: the group's end and where the shorter clip ends", calls);

        // A scrub while playing (seen 2026-11-18: it paused every actor): each on the frame, playing on from there.
        calls.Clear();
        group.SetFrame(7.33f, keepPlaying: true);
        you.TimeSeconds = 7.33f;
        you.AtEnd = true;
        group.Scrubbing = true;
        group.Update();
        check(calls.SequenceEqual(["you hold 7.33", "partnerOne hold 2.33"]) && group.Playing,
            "play group: a scrub to the end while playing holds each on its end, and nothing restarts while the scrub lasts", calls);

        calls.Clear();
        group.SetFrame(1, keepPlaying: true);
        you.TimeSeconds = 1.02f;
        you.AtEnd = false;
        partnerOne.TimeSeconds = 1.02f;
        group.Update();
        check(calls.SequenceEqual(["you resume", "you seek 1", "partnerOne resume", "partnerOne seek 1"]) && group.Playing && group.SharedSeconds == 1.02f,
            "play group: a scrub back while playing resumes the held clips there, and the group plays on after it", calls);

        calls.Clear();
        group.SpeedPercent = 50;
        var half = group.SpeedPercent;
        group.SpeedPercent = 500;
        var most = group.SpeedPercent;
        group.SpeedPercent = 1;
        check(half == 50 && most == 200 && group.SpeedPercent == 10 && calls.Count == 0,
            "play group: one Speed for every clip, 10 to 200%, which each clip takes up itself", calls);

        calls.Clear();
        group.Remove(partnerOne);
        group.Update();
        check(!group.Grouped && calls.Count == 0, "play group: a clip that leaves drops out; the one left plays alone", calls);
    }

    private static GroupMember Member(int key, float length, float? time, bool? atEnd = false, bool started = false, bool held = false, bool armed = true,
        GroupStart start = GroupStart.None, bool rejoining = false, bool over = false) =>
        new(key, length, time, atEnd, started, held, armed, start, rejoining, over);

    private static string Text(IEnumerable<GroupOrder> orders) =>
        string.Join(" ", orders.Select(o => FormattableString.Invariant($"{o.Key}:{o.Act}:{o.Seconds:0.##}")));

    private static void Rules(Action<bool, string> report)
    {
        // The orders a failing check got go with its message.
        void check(bool ok, string message, string detail = "") => report(ok, ok || detail.Length == 0 ? message : $"{message} ({detail})");
        var lone = PlayGroupRules.Step(true, 2, [Member(0, 7.33f, 7.33f, atEnd: true, started: true)]);
        check(lone.Orders.IsEmpty && lone.Shared == 7.33f, "play group: a lone clip gets no orders and plays as before");

        check(PlayGroupRules.Leader([Member(0, 7.33f, 1), Member(1, 2.33f, 1)]) == 0 &&
              PlayGroupRules.Leader([Member(3, 2f, 1), Member(1, 2f, 1)]) == 1,
            "play group: the longest clip leads, a tie the lowest key");

        var steady = PlayGroupRules.Step(true, 2.9f, [Member(0, 7.33f, 3.0f), Member(1, 5f, 3.02f)]);
        var drifted = PlayGroupRules.Step(true, 2.9f, [Member(0, 7.33f, 3.0f), Member(1, 5f, 3.1f)]);
        check(steady.Orders.IsEmpty && steady.Shared == 3.0f && Text(drifted.Orders) == "1:Seek:3",
            "play group: a member within a frame is left alone, one further off is set back on the leader", Text(drifted.Orders));

        var hold = PlayGroupRules.Step(true, 2.3f, [Member(0, 7.33f, 2.32f), Member(1, 2.33f, 2.32f)]);
        var held = PlayGroupRules.Step(true, 2.3f, [Member(0, 7.33f, 4f), Member(1, 2.33f, 2.33f, held: true)]);
        check(Text(hold.Orders) == "1:Hold:2.33" && held.Orders.IsEmpty,
            "play group: a shorter clip holds its last frame until the leader ends", Text(hold.Orders));

        // Two 611-frame loops (seen 2026-11-23): the follower was held a frame before its end and stood still until the
        // leader's play again faded it back in.
        var sameEnd = PlayGroupRules.Step(true, 20.33f, [Member(0, 20.367f, 20.35f), Member(1, 20.367f, 20.35f)]);
        check(sameEnd.Orders.IsEmpty, "play group: a clip as long as the leader plays on into its end, never held", Text(sameEnd.Orders));
        var wrapped = PlayGroupRules.Step(true, 20.35f, [Member(0, 20.367f, 20.36f), Member(1, 20.367f, 0.01f)]);
        var wrappedOff = PlayGroupRules.Step(true, 20.35f, [Member(0, 20.367f, 20.36f), Member(1, 20.367f, 0.1f)]);
        check(wrapped.Orders.IsEmpty && Text(wrappedOff.Orders) == "1:Seek:20.36",
            "play group: a clip as long as the leader that looped a frame before it isn't set back to its end", Text(wrapped.Orders));

        // A clip a frame shorter than the leader, its length as the preview gives it (frames / 30): whether it held came down
        // to float rounding, 63 beside 64 frames held and 64 beside 65 played on (review 2026-11-23). Whole frames decide now:
        // a frame shorter plays into its loop as one as long does (be10bebd), two frames shorter holds.
        var short63 = PlayGroupRules.Step(true, 62.4f / 30, [Member(0, 64 / 30f, 62.5f / 30), Member(1, 63 / 30f, 62.5f / 30)]);
        check(short63.Orders.IsEmpty, "play group: a 63-frame clip beside a 64-frame leader plays into its loop", Text(short63.Orders));
        var short64 = PlayGroupRules.Step(true, 63.4f / 30, [Member(0, 65 / 30f, 63.5f / 30), Member(1, 64 / 30f, 63.5f / 30)]);
        check(short64.Orders.IsEmpty, "play group: a 64-frame clip beside a 65-frame leader plays into its loop", Text(short64.Orders));
        var short62 = PlayGroupRules.Step(true, 61.4f / 30, [Member(0, 64 / 30f, 61.5f / 30), Member(1, 62 / 30f, 61.5f / 30)]);
        check(Text(short62.Orders) == "1:Hold:2.07", "play group: a 62-frame clip beside a 64-frame leader holds its end", Text(short62.Orders));
        var even64 = PlayGroupRules.Step(true, 63.4f / 30, [Member(0, 64 / 30f, 63.5f / 30), Member(1, 64 / 30f, 63.5f / 30)]);
        check(even64.Orders.IsEmpty, "play group: a 64-frame clip beside a 64-frame leader plays into its loop", Text(even64.Orders));

        var end = PlayGroupRules.Step(true, 7.3f, [Member(0, 7.33f, 7.33f, atEnd: true), Member(1, 2.33f, 2.33f, held: true)]);
        check(Text(end.Orders) == "0:PlayAgain:0 1:PlayAgain:0" && end.Shared == 0, "play group: at the leader's end every clip plays again", Text(end.Orders));

        // The game's own loop already fired the leader's frame-0 events: a play again of it fired them a second time, a frame later (two
        // SoundData of one file on every loop, in game 2026-11-25).
        var looped = PlayGroupRules.Step(true, 7.2f, [Member(0, 7.33f, 0.1f), Member(1, 2.33f, 2.33f, held: true)]);
        check(Text(looped.Orders) == "1:PlayAgain:0" && looped.Shared == 0.1f,
            "play group: a leader that looped by itself restarts the others with it, not itself [double sound]", Text(looped.Orders));
        var bothLooped = PlayGroupRules.Step(true, 33.55f, [Member(0, 33.57f, 0.02f), Member(1, 33.57f, 0.01f)]);
        check(bothLooped.Orders.IsEmpty && bothLooped.Shared == 0.02f,
            "play group: two clips as long that both looped by themselves play nothing again [double sound]", Text(bothLooped.Orders));
        var oneLooped = PlayGroupRules.Step(true, 33.55f, [Member(0, 33.57f, 0.02f), Member(1, 33.57f, 33.56f)]);
        check(Text(oneLooped.Orders) == "1:PlayAgain:0",
            "play group: a clip as long that hasn't looped yet when the leader did plays again, the leader doesn't [double sound]", Text(oneLooped.Orders));
        var followerLooped = PlayGroupRules.Step(true, 7.3f, [Member(0, 7.33f, 7.33f, atEnd: true), Member(1, 7.33f, 0.3f)]);
        check(Text(followerLooped.Orders) == "0:PlayAgain:0 1:Seek:0",
            "play group: at the leader's end a clip that looped by itself is set back on frame 0, not played again [double sound]", Text(followerLooped.Orders));

        // A face over a body is a member on the body's time: the body's own loop doesn't start the face over, and the game drops a face at
        // its end, so with both bodies looped by themselves nothing played and the face stayed off for the round (in game 2026-12-02).
        var overLeads = PlayGroupRules.Step(true, 5.58f, [Member(0, 5.6f, 0.03f, over: true), Member(1, 5.6f, 0.03f)]);
        check(Text(overLeads.Orders) == "0:PlayOver:0" && overLeads.Shared == 0.03f,
            "play group: a leading face whose body looped by itself plays again over it, the body and the other clip untouched", Text(overLeads.Orders));
        var overFollows = PlayGroupRules.Step(true, 5.58f, [Member(0, 5.6f, 0.03f), Member(1, 5.6f, 0.02f, over: true)]);
        check(Text(overFollows.Orders) == "1:PlayOver:0",
            "play group: a following face whose body looped by itself with the leader plays again over it", Text(overFollows.Orders));
        var overAtEnd = PlayGroupRules.Step(true, 5.58f, [Member(0, 5.6f, 5.6f, atEnd: true), Member(1, 5.6f, 0.3f, over: true)]);
        check(Text(overAtEnd.Orders) == "0:PlayAgain:0 1:PlayOver:0 1:Seek:0",
            "play group: at the leader's end a face whose body looped by itself plays again over it, the body set back on frame 0", Text(overAtEnd.Orders));
        var overOnEnd = PlayGroupRules.Step(true, 5.58f, [Member(0, 5.6f, 5.6f, atEnd: true, over: true), Member(1, 5.6f, 5.6f, atEnd: true)]);
        check(Text(overOnEnd.Orders) == "0:PlayAgain:0 1:PlayAgain:0",
            "play group: a face read on its body's end plays again with every clip, as before", Text(overOnEnd.Orders));
        var overRunning = PlayGroupRules.Step(true, 2.97f, [Member(0, 5.6f, 3f, over: true), Member(1, 5.6f, 3f)]);
        check(overRunning.Orders.IsEmpty, "play group: a face over a body in step gets no orders", Text(overRunning.Orders));

        var joinPlaying = PlayGroupRules.Step(true, 3f, [Member(0, 7.33f, 3f), Member(1, 2.33f, 0, started: true)]);
        check(Text(joinPlaying.Orders) == "0:PlayAgain:0 1:PlayAgain:0" && joinPlaying.Shared == 0,
            "play group: a clip starting while the group plays restarts every one from frame 0", Text(joinPlaying.Orders));
        var playedPlaying = PlayGroupRules.Step(true, 3f, [Member(0, 7.33f, 3f), Member(1, 2.33f, 0, started: true, start: GroupStart.FromStart)]);
        check(Text(playedPlaying.Orders) == "0:PlayAgain:0" && playedPlaying.Shared == 0,
            "play group: a clip that played from frame 0 by itself while the group plays restarts the others, not itself [double sound; cell 9]",
            Text(playedPlaying.Orders));

        // Paused first, so the seek lands in the held time: sought first, it stored no hold and found no bound control, and the pause read no
        // time, so the clip played on from 0 with its sound (review F2).
        var joinPaused = PlayGroupRules.Step(false, 4f, [Member(0, 7.33f, 4f), Member(1, 2.33f, 0, started: true)]);
        check(Text(joinPaused.Orders) == "1:Pause:0 1:Seek:2.33" && joinPaused.Shared == 4f,
            "play group: a clip starting while paused joins paused on the shared frame, at its end when shorter, paused before it seeks [F2]",
            Text(joinPaused.Orders));

        var paused = PlayGroupRules.Step(false, 4f, [Member(0, 7.33f, 4f), Member(1, 2.33f, 2.33f)]);
        check(paused.Orders.IsEmpty && paused.Shared == 4f, "play group: paused, nothing moves by itself");

        var dropped = PlayGroupRules.Step(true, 7.3f, [Member(0, 7.33f, null, atEnd: null), Member(1, 2.33f, 2.33f, held: true)]);
        check(Text(dropped.Orders) == "0:PlayAgain:0 1:PlayAgain:0",
            "play group: a leader that doesn't loop and that the game dropped at its end counts as ended", Text(dropped.Orders));

        // A redraw takes the leader's body away: its control is gone, so it reads no time and no end, as a dropped clip does. It leads nothing
        // then: the shared time runs from the others, or by the time passed when none stands in, and its round ends when that time reaches its end.
        var away = PlayGroupRules.Step(true, 3f, [Member(0, 7.33f, null, atEnd: null), Member(1, 6f, 3.5f)], elapsed: .02f);
        var awayAlone = PlayGroupRules.Step(true, 3f, [Member(0, 7.33f, null, atEnd: null), Member(1, 2.33f, 2.33f, held: true)], elapsed: .02f);
        check(away.Orders.IsEmpty && away.Shared == 3.5f && awayAlone.Orders.IsEmpty && Math.Abs(awayAlone.Shared - 3.02f) < 1e-4f,
            "play group: a leader whose body is away restarts nobody; the shared time runs from the other clip, or by the time passed [R-F1]",
            FormattableString.Invariant($"shared {away.Shared} and {awayAlone.Shared}; ") + Text(away.Orders.AddRange(awayAlone.Orders)));
        var awayEnds = PlayGroupRules.Step(true, 7.3f, [Member(0, 7.33f, null, atEnd: null), Member(1, 2.33f, 2.33f, held: true)], elapsed: .02f);
        check(Text(awayEnds.Orders) == "0:PlayAgain:0 1:PlayAgain:0" && awayEnds.Shared == 0,
            "play group: with the leader's body away, its round still ends once the shared time reaches its end [R-F1]", Text(awayEnds.Orders));
        // A shorter clip standing in that looped by itself over its hold window (review round 3): it is held, the round goes on.
        var shorterLooped = PlayGroupRules.Step(true, 5.95f, [Member(0, 7.33f, null, atEnd: null), Member(1, 6f, .02f)], .05f);
        check(Text(shorterLooped.Orders) == "1:Hold:6" && Math.Abs(shorterLooped.Shared - 6f) < 1e-4f,
            "play group: with the leader away, a shorter clip standing in that looped by itself is held on its end, not taken for the round's end [R-F1]",
            FormattableString.Invariant($"shared {shorterLooped.Shared}; ") + Text(shorterLooped.Orders));
        var standLooped = PlayGroupRules.Step(true, 7.3f, [Member(0, 7.33f, null, atEnd: null), Member(1, 7.33f, .02f)]);
        check(Text(standLooped.Orders) == "0:PlayAgain:0" && standLooped.Shared == .02f,
            "play group: a leader dropped at its end beside a clip as long that looped by itself plays again with that round [R-F1]", Text(standLooped.Orders));
        var followerAway = PlayGroupRules.Step(true, 3f, [Member(0, 7.33f, 3.5f), Member(1, 2.33f, null, atEnd: null)]);
        check(followerAway.Orders.IsEmpty && followerAway.Shared == 3.5f,
            "play group: a shorter clip whose body is away isn't held: it comes back onto the shared frame [R-F1]", Text(followerAway.Orders));

        var unarmed = PlayGroupRules.Step(true, 0.1f, [Member(0, 7.33f, 7.33f, atEnd: true, armed: false), Member(1, 2.33f, 0.1f)]);
        check(!unarmed.Orders.Any(order => order.Act == GroupAct.PlayAgain),
            "play group: an end not seen playing since the last start (the old control, a GPose freeze) restarts nothing", Text(unarmed.Orders));
    }
}
