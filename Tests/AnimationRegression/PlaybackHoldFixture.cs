using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using InstantEdit.Services.Animations.Preview;

/// <summary>
/// Phase 4 Task 9 (c), (d) and Task 10 (b), (c): the clip time a paused playback holds, on a seek and on the playback's own replay after a
/// redraw, and what that replay plays (<see cref="PlaybackHold"/>), and that AnimationPlayback decides it there: the playback needs the game,
/// the seam doesn't. Read from the IL without loading a type of the playback.
/// </summary>
internal static class PlaybackHoldFixture
{
    public static void Run(Action<bool, string> check)
    {
        // (c), ruling 2026-11-28: a redraw took the clip off the actor and nothing played it again. For a play the Timeline replays itself (owned),
        // the user's scrub still moves the held time, so the replay comes back paused at the scrubbed frame, the playhead staying there; a seek
        // nobody made (the mirror's after its frame was forgotten, the play group's) moves none, so the replay comes back at the time held before.
        check(PlaybackHold.Sought(1.5f, paused: true, away: true, owned: true, user: true, seconds: 2f) == 2f &&
              PlaybackHold.Sought(null, paused: true, away: true, owned: true, user: true, seconds: 2f) == 2f,
            "playback hold: the user's scrub of a paused clip while a redraw has it off the actor moves the held time [phase 4 Task 9 (c); ruling 2026-11-28]");
        check(PlaybackHold.Sought(1.5f, paused: true, away: true, owned: true, user: false, seconds: 2f) == 1.5f &&
              PlaybackHold.Sought(null, paused: true, away: true, owned: true, user: false, seconds: 2f) == null,
            "playback hold: a seek nobody made (the mirror's, the play group's) while a redraw has the Timeline's clip off the actor moves no held time [phase 4 Task 9 (c)]");
        // Review F1: a clip the playback replays itself (the loader's, paused in the play group) is replayed at its held time and sought by nothing
        // after; the group's seek while its body is away (the user's scrub in the group) moves its held time, as before the gate.
        check(PlaybackHold.Sought(1.5f, paused: true, away: true, owned: false, user: false, seconds: 2f) == 2f,
            "playback hold: the play group's seek of a paused loader's clip whose body a redraw took moves its held time, which the playback replays it at [phase 4 Task 9 (c); review F1]");
        // A paused seek once the clip played again holds the time sought, whoever made it, also before its controls bind (review F2); playing,
        // nothing is held. Each argument decides a case of its own (review F4: a swapped pair fails one).
        check(PlaybackHold.Sought(1.5f, paused: true, away: false, owned: true, user: false, seconds: 2f) == 2f &&
              PlaybackHold.Sought(null, paused: true, away: false, owned: false, user: true, seconds: 2f) == 2f &&
              PlaybackHold.Sought(null, paused: false, away: false, owned: true, user: true, seconds: 2f) == null &&
              PlaybackHold.Sought(null, paused: false, away: true, owned: true, user: true, seconds: 2f) == null &&
              PlaybackHold.Sought(1.5f, paused: false, away: true, owned: false, user: false, seconds: 2f) == 1.5f,
            "playback hold: a paused seek of a clip that plays holds the time sought, before its controls bind too; playing, nothing is held [review F2; control]");
        // The paused mirror's seek is the user's once the playhead moved since the frame last sought or a scrub runs; after the frame was forgotten
        // (-1) it only puts the pose back on the playhead.
        check(PlaybackHold.UserSeek(scrubbing: false, lastSought: 30) && PlaybackHold.UserSeek(scrubbing: true, lastSought: -1) &&
              !PlaybackHold.UserSeek(scrubbing: false, lastSought: -1),
            "playback hold: the paused mirror's seek is the user's after a step or a scrub, not after the frame last sought was forgotten [phase 4 Task 9 (c)]");
        // Phase 4 Task 10 (b), and Task 9 (d) with it: the playback's own replay of a paused clip after a redraw (Resume(Session)) pauses in the
        // play's own call (as the rules' paused replays, Play's pausedAt) at the time held before the redraw, which no pause's reading of the
        // game's start of the clip replaces any more; at the clip's start with none held; playing, it plays.
        check(PlaybackHold.Replays(7, owned: false, face: false, away: true, paused: true, held: 1.5f) == new OwnReplay(7, false, false, 1.5f, false) &&
              PlaybackHold.Replays(7, owned: false, face: false, away: true, paused: true, held: null) == new OwnReplay(7, false, false, 0f, false),
            "playback hold: the playback's own paused replay after a redraw pauses at the time held before it in the play's own call [phase 4 Task 10 (b); Task 9 (d)]");
        check(PlaybackHold.Replays(7, owned: false, face: false, away: true, paused: false, held: null) == new OwnReplay(7, false, false, null, false),
            "playback hold: the playback's own replay of a playing clip plays it [phase 4 Task 10 (b); control]");
        // (c) A face played over a body clip in one session: the body clip goes back under the face as its base, and the face plays again
        // over it, the playback's (paused at its held time), or the rules' when the face is the Timeline's own.
        check(PlaybackHold.Replays(7, owned: false, face: true, away: true, paused: true, held: 1.5f) == new OwnReplay(7, true, true, 1.5f, false) &&
              PlaybackHold.Replays(7, owned: false, face: true, away: true, paused: false, held: null) == new OwnReplay(7, true, true, null, false),
            "playback hold: after a redraw the playback plays the body clip again under the face it played over it, and the face over it [phase 4 Task 10 (c)]");
        check(PlaybackHold.Replays(7, owned: true, face: true, away: true, paused: true, held: 1.5f) == new OwnReplay(7, true, false, null, false),
            "playback hold: under the Timeline's own face the playback puts the body clip back, and leaves the face to the rules [phase 4 Task 10 (c)]");
        // Review F2: a face played in the frame the body came back (a stop's or the poll's let go) kept the release: the body clip goes back under
        // it, and that face doesn't play twice.
        check(PlaybackHold.Replays(7, owned: false, face: true, away: false, paused: true, held: 1.5f) == new OwnReplay(7, true, false, null, true) &&
              PlaybackHold.Replays(7, owned: false, face: true, away: false, paused: false, held: null) == new OwnReplay(7, true, false, null, true),
            "playback hold: a face played again before the playback's replay gets its body clip back under it, not a second play [phase 4 Task 10 (c); review F2]");
        // Review round 3: the face slot is emptied under the body clip only while no face plays over it yet (owned or not, away); a face played
        // since the body went (owned or not, not away) keeps it.
        check(PlaybackHold.Replays(7, owned: false, face: true, away: true, paused: false, held: null) is { KeepsFace: false } &&
              PlaybackHold.Replays(7, owned: true, face: true, away: true, paused: false, held: null) is { KeepsFace: false } &&
              PlaybackHold.Replays(7, owned: false, face: true, away: false, paused: false, held: null) is { KeepsFace: true } &&
              PlaybackHold.Replays(7, owned: true, face: true, away: false, paused: true, held: 1.5f) == new OwnReplay(7, true, false, null, true),
            "playback hold: a face played again since the body went keeps the face slot under its body clip; one not played yet gets it emptied [phase 4 Task 10 (c); review round 3]");
        check(PlaybackHold.Replays(7, owned: true, face: false, away: true, paused: true, held: 1.5f) == null &&
              PlaybackHold.Replays(0, owned: false, face: true, away: true, paused: true, held: 1.5f) == null &&
              PlaybackHold.Replays(0, owned: false, face: false, away: true, paused: false, held: null) == null,
            "playback hold: nothing to replay for the Timeline's own body clip or the actor's own base [phase 4 Task 10; control]");
        Wired(check);
    }

    // AnimationPlayback decides the hold through the seam: Seek through Sought, its own replay through Replays; the body's release sets the
    // session's Away and the play clears it (the IL shows each calls the setter). Whether a seek is the user's comes through the door: the port's
    // Seek and the playback's take a user flag and the port hands it on, and the paused mirror (SyncPlayback) asks the seam whose seek it is;
    // the rules' seeks (the group's, the seek back after a replay) pass none.
    private static void Wired(Action<bool, string> check)
    {
        using var stream = File.OpenRead(typeof(PlaybackHold).Assembly.Location);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        // The calls of the plugin's methods a method of the named type makes, each as "Type.Method" with its IL and the call's offset (every
        // overload's); and the parameters' names.
        var parameters = new HashSet<string>(StringComparer.Ordinal);
        List<(string Target, byte[] Il, int At)> Sites(string name, string typeName = "AnimationPlayback")
        {
            var sites = new List<(string Target, byte[] Il, int At)>();
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(typeHandle);
                if (reader.GetString(type.Name) != typeName || !reader.GetString(type.Namespace).StartsWith("InstantEdit.", StringComparison.Ordinal))
                    continue;
                foreach (var methodHandle in type.GetMethods())
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    if (reader.GetString(method.Name) == name)
                        foreach (var parameter in method.GetParameters())
                            parameters.Add($"{typeName}.{name}({reader.GetString(reader.GetParameter(parameter).Name)})");
                }
                foreach (var methodHandle in type.GetMethods())
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    if (reader.GetString(method.Name) != name || method.RelativeVirtualAddress == 0 || pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes() is not { } il)
                        continue;
                    for (var at = 0; at + 4 < il.Length; at++)
                    {
                        if (il[at] is not (0x28 or 0x6F))
                            continue;
                        var token = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(at + 1, 4));
                        var row = token & 0xFFFFFF;
                        if (token >>> 24 != 0x06 || row == 0 || row > reader.MethodDefinitions.Count)
                            continue;
                        var target = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row));
                        sites.Add(($"{reader.GetString(reader.GetTypeDefinition(target.GetDeclaringType()).Name)}.{reader.GetString(target.Name)}", il, at));
                    }
                }
            }
            return sites;
        }
        HashSet<string> Calls(string name, string typeName = "AnimationPlayback") => [.. Sites(name, typeName).Select(site => site.Target)];
        // Whether a call to target is made right after the given IL bytes (the arguments it was handed last), or right before a call to next.
        static bool After(List<(string Target, byte[] Il, int At)> sites, string target, params byte[] before) =>
            sites.Any(site => site.Target == target && site.At >= before.Length && site.Il.AsSpan(site.At - before.Length, before.Length).SequenceEqual(before));
        bool Before(List<(string Target, byte[] Il, int At)> sites, string target, string next) =>
            sites.Any(site => site.Target == target && sites.Any(other => other.Target == next && other.Il == site.Il && other.At == site.At + 5));

        var seek = Calls("Seek");
        var resume = Calls("Resume");
        check(seek.Contains("PlaybackHold.Sought") && resume.Contains("PlaybackHold.Replays") && Calls("Release").Contains("Session.set_Away") &&
              Calls("Play").Contains("Session.set_Away"),
            "playback hold: AnimationPlayback's seek and its own replay take the held time from the seam, and the body's release and the play mark the clip " +
            $"away and back (Seek calls the seam: {seek.Contains("PlaybackHold.Sought")}; Resume: {resume.Contains("PlaybackHold.Replays")}) [phase 4 Task 9 (c), (d)]");
        var mirror = Calls("SyncPlayback", "TimelinePreview");
        var port = Calls("Seek", "PlaybackPort");
        check(parameters.Contains("AnimationPlayback.Seek(user)") && parameters.Contains("PlaybackPort.Seek(user)") &&
              port.Contains("AnimationPlayback.Seek") && mirror.Contains("PlaybackHold.UserSeek") && mirror.Contains("PlaybackPort.Seek"),
            "playback hold: the user's seek reaches the playback through the port with its flag, which the paused mirror asks the seam for " +
            $"(SyncPlayback asks: {mirror.Contains("PlaybackHold.UserSeek")}) [phase 4 Task 9 (c); ruling 2026-11-28]");

        // Review F4, the values the IL hands on (ldc.i4.1 0x17, ldc.i4.0 0x16, ldarg.1 0x03, ldarg.3 0x05, ldarg.s 0x0E): the release sets Away
        // true, the play and Resume(Session) set it false; the playback's Seek hands the seam its user flag and its seconds, last, as named; the
        // port hands its user flag (its fourth parameter) to the playback's Seek; and SyncPlayback's seek takes UserSeek's answer as its last
        // argument (the port's user flag), the call right after it.
        check(After(Sites("Release"), "Session.set_Away", 0x17) && After(Sites("Play"), "Session.set_Away", 0x16) && After(Sites("Resume"), "Session.set_Away", 0x16),
            "playback hold: the body's release marks the clip away, the play and the playback's own replay mark it back [phase 4 Task 9 (c); review F4]");
        check(After(Sites("Seek"), "PlaybackHold.Sought", 0x05, 0x03) && After(Sites("Seek", "PlaybackPort"), "AnimationPlayback.Seek", 0x0E, 0x04) &&
              Before(Sites("SyncPlayback", "TimelinePreview"), "PlaybackHold.UserSeek", "PlaybackPort.Seek"),
            "playback hold: the paused mirror's answer of whose seek it is reaches the seam as the user flag, through the port and the playback's Seek " +
            "[phase 4 Task 9 (c); review F4]");

        // Phase 4 Task 10: Resume(Session) asks the seam what it replays, pauses through Play's pausedAt, never by a Pause after its play (b);
        // the body clip under a face goes back through the body part of a play, checked against the skeleton, as Play's own (c).
        var under = Calls("PlayUnder");
        check(resume.Contains("PlaybackHold.Replays") && resume.Contains("AnimationPlayback.Play") && !resume.Contains("AnimationPlayback.Pause"),
            $"playback hold: the playback's own replay after a redraw asks the seam and pauses in its play's own call, not after it (calls Pause: {resume.Contains("AnimationPlayback.Pause")}) [phase 4 Task 10 (b)]");
        check(resume.Contains("AnimationPlayback.PlayUnder") && under.Contains("AnimationPlayback.BodyProblem") && under.Contains("AnimationPlayback.StartBody") &&
              under.Contains("AnimationPlayback.Play") && Calls("Play").Contains("AnimationPlayback.StartBody"),
            "playback hold: the body clip under a face goes back after a redraw through the play's own body part, checked against the skeleton, and the face over it [phase 4 Task 10 (c)]");
        // As review F4 for Seek: the session's flags reach the seam in its order (each ldarg.2, then the getter's callvirt, 6 bytes; the last
        // right before the call), so a swapped pair fails.
        static bool Handed(List<(string Target, byte[] Il, int At)> sites, string target, params string[] getters) =>
            sites.Any(site => site.Target == target && getters.Select((getter, i) => (Getter: getter, At: site.At - 5 - 6 * (getters.Length - 1 - i)))
                .All(p => sites.Any(other => other.Target == p.Getter && other.Il == site.Il && other.At == p.At)));
        check(Handed(Sites("Resume"), "PlaybackHold.Replays", "Session.get_OwnedReplay", "Session.get_PlayingFace", "Session.get_Away", "Session.get_Paused",
                  "Session.get_Hold"),
            "playback hold: the playback's own replay hands the seam its owned, face, away, paused and held flags in the seam's order [phase 4 Task 10 (b), (c); review F4]");
        // Review F4 of round 1: each play the replay makes takes the seam's paused time as its last argument (pausedAt: the getter right before the
        // call), Resume routes by Under and PlayUnder plays the face by Face, not the other way round; and a face play keeps a pending release (F2).
        // Named arguments are spilled into locals: the getter's value is the call's last argument when it goes right into the call, or into a
        // local (stloc.s n, 0x13 n; stloc.0-3, 0x0A-0x0D) that the call loads last (ldloc.s n, 0x11 n; ldloc.0-3, 0x06-0x09).
        static bool Last(List<(string Target, byte[] Il, int At)> sites, string getter, string target) =>
            sites.Any(got => got.Target == getter && sites.Any(call => call.Target == target && call.Il == got.Il && call.At > got.At &&
                (call.At == got.At + 5 ||
                 got.Il[got.At + 5] == 0x13 && call.Il[call.At - 2] == 0x11 && call.Il[call.At - 1] == got.Il[got.At + 6] ||
                 got.Il[got.At + 5] is >= 0x0A and <= 0x0D && call.Il[call.At - 1] == got.Il[got.At + 5] - 4)));
        var resumeSites = Sites("Resume");
        var underSites = Sites("PlayUnder");
        check(Last(resumeSites, "OwnReplay.get_PausedAt", "AnimationPlayback.Play") && Last(underSites, "OwnReplay.get_PausedAt", "AnimationPlayback.Play") &&
              resume.Contains("OwnReplay.get_Under") && !resume.Contains("OwnReplay.get_Face") && under.Contains("OwnReplay.get_Face") && !under.Contains("OwnReplay.get_Under"),
            "playback hold: the replay's plays are paused at the seam's time, routed by Under and Face as the seam names them " +
            $"(Resume hands it: {Last(resumeSites, "OwnReplay.get_PausedAt", "AnimationPlayback.Play")}; PlayUnder: {Last(underSites, "OwnReplay.get_PausedAt", "AnimationPlayback.Play")}) " +
            "[phase 4 Task 10 (b), (c); review F4]");
        // Round 3: PlayUnder hands the seam's KeepsFace to StartBody as its last argument, and StartBody's face slot clear is behind it (a
        // branch on the argument, ldarg.s 4 0x0E 0x04, comes before the clear); Play's own body play passes none (the default, it clears).
        var startSites = Sites("StartBody");
        check(Last(underSites, "OwnReplay.get_KeepsFace", "AnimationPlayback.StartBody") &&
              startSites.Any(clear => clear.Target == "AnimationPlayback.ClearFaceSlot" && clear.Il.AsSpan(0, clear.At).IndexOf(new byte[] { 0x0E, 0x04 }) >= 0) &&
              parameters.Contains("AnimationPlayback.StartBody(keepFace)"),
            "playback hold: the body clip under a face played since the body went leaves the face slot to it [phase 4 Task 10 (c); review round 3]");
        check(Calls("Play").Contains("Session.set_Released"),
            "playback hold: a play still ends a pending release, a body play's [phase 4 Task 10 (c); review F2; control]");

        // Phase 4 Task 17 (2): Pause writes the session's pause, hold, pending seek and speed mark only after Apply took them, so a throw in
        // Apply leaves the playback reading as playing, as the rules take it.
        var pauseSites = Sites("Pause");
        var applied = pauseSites.Where(site => site.Target == "AnimationPlayback.Apply").ToList();
        var marks = pauseSites.Where(site => site.Target is "Session.set_Paused" or "Session.set_Hold" or "Session.set_StartSeek" or "Session.set_SpeedSet").ToList();
        check(applied.Count > 0 && marks.Count >= 4 && marks.All(mark => applied.Any(apply => apply.Il == mark.Il && apply.At < mark.At)),
            "playback hold: a pause marks the session paused, its hold and its speed only once Apply took them " +
            $"(marks before Apply: {marks.Count(mark => !applied.Any(apply => apply.Il == mark.Il && apply.At < mark.At))}) [phase 4 Task 17 (2)]");
        // Review F3 of Task 17: Apply sets the slot speeds first, so a throw after them would leave the character still while the session reads
        // playing (and, its speed never set, no frame's Apply puts it back): the pause's Apply sits in a catch that puts the slot speeds back and
        // throws on (rethrow, 0xFE 0x1A), as before the pause.
        string? Called(byte[] il, int at)
        {
            var token = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(at + 1, 4));
            var row = token & 0xFFFFFF;
            return (token >>> 24) switch
            {
                0x06 when row > 0 && row <= reader.MethodDefinitions.Count => reader.GetString(reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row)).Name),
                0x0A when row > 0 && row <= reader.GetTableRowCount(TableIndex.MemberRef) => reader.GetString(reader.GetMemberReference(MetadataTokens.MemberReferenceHandle(row)).Name),
                _ => null,
            };
        }
        var restored = false;
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            if (reader.GetString(type.Name) != "AnimationPlayback")
                continue;
            foreach (var methodHandle in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                if (reader.GetString(method.Name) != "Pause" || method.RelativeVirtualAddress == 0)
                    continue;
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                var il = body.GetILBytes()!;
                for (var at = 0; at + 4 < il.Length; at++)
                    if (il[at] is 0x28 or 0x6F && Called(il, at) == "Apply")
                        restored |= body.ExceptionRegions.Any(region => region.Kind == ExceptionRegionKind.Catch && region.TryOffset <= at && at < region.TryOffset + region.TryLength &&
                            il.AsSpan(region.HandlerOffset, region.HandlerLength).IndexOf(new byte[] { 0xFE, 0x1A }) >= 0 &&
                            Enumerable.Range(region.HandlerOffset, region.HandlerLength - 4).Any(call => il[call] is 0x28 or 0x6F && Called(il, call) == "SetSlotSpeed"));
            }
        }
        check(restored, "playback hold: a pause whose Apply throws puts the slot speeds back before the throw goes on [phase 4 Task 17 (2); review F3]");

        // Phase 4 Task 17 (7): the clear of the clip's last error when an edit starts runs on the framework thread, handed to it from the
        // launch (a worker thread's Launch, such as a Bridge script's MakeInstantStartup, otherwise writes the listener's lists from there).
        var launchReferenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var site in Sites("LaunchLocked", "AnimationEditService").Select(site => site.Il).Distinct())
            for (var at = 0; at + 4 < site.Length; at++)
            {
                if (site[at] is not (0x28 or 0x6F))
                    continue;
                var token = BinaryPrimitives.ReadInt32LittleEndian(site.AsSpan(at + 1, 4));
                var row = token & 0xFFFFFF;
                EntityHandle handle = token >>> 24 == 0x0A && row > 0 && row <= reader.GetTableRowCount(TableIndex.MemberRef) ? MetadataTokens.MemberReferenceHandle(row)
                    : token >>> 24 == 0x2B && row > 0 && row <= reader.GetTableRowCount(TableIndex.MethodSpec) ? reader.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row)).Method
                    : default;
                if (handle.Kind == HandleKind.MemberReference)
                    launchReferenced.Add(reader.GetString(reader.GetMemberReference((MemberReferenceHandle)handle).Name));
            }
        var launchCalls = Calls("LaunchLocked", "AnimationEditService");
        check(!launchCalls.Contains("AnimationObserver.ReportOperationError") && launchReferenced.Contains("RunOnFrameworkThread"),
            "playback hold: an edit's start clears its clip's last error on the framework thread, not on the thread that launched it " +
            $"(LaunchLocked calls it itself: {launchCalls.Contains("AnimationObserver.ReportOperationError")}) [phase 4 Task 17 (7)]");
        // Review F2 of Task 17: queued from a worker thread, the clear runs on a framework tick in no set order with the job's own report of its
        // failure, which could come first and be wiped. The job waits for the clear before its action (its state machine loads the clear's
        // task, ldfld 0x7B, before the action's Invoke), so the clear always comes first, and a throw in it fails the job.
        int? clearAt = null, actionAt = null;
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            if (!reader.GetString(type.Name).Contains("<LaunchLocked>", StringComparison.Ordinal))
                continue;
            foreach (var methodHandle in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                if (reader.GetString(method.Name) != "MoveNext" || method.RelativeVirtualAddress == 0)
                    continue;
                var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
                for (var at = 0; at + 4 < il.Length; at++)
                {
                    var token = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(at + 1, 4));
                    var row = token & 0xFFFFFF;
                    if (il[at] == 0x7B && token >>> 24 == 0x04 && row > 0 && row <= reader.FieldDefinitions.Count &&
                        reader.GetString(reader.GetFieldDefinition(MetadataTokens.FieldDefinitionHandle(row)).Name) == "cleared")
                        clearAt ??= at;
                    if (il[at] == 0x6F && Called(il, at) == "Invoke")
                        actionAt ??= at;
                }
            }
        }
        check(clearAt is { } cleared && actionAt is { } acted && cleared < acted,
            $"playback hold: an edit's job waits for the clear of its clip's last error before it runs, so its own report comes after it (clear read at {clearAt?.ToString() ?? "none"}, action at {actionAt?.ToString() ?? "none"}) [phase 4 Task 17 (7); review F2]");
    }
}
