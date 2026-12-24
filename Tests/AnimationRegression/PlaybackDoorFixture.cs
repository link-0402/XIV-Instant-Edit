using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The playback's one door: in the compiled plugin, no type of the UI but the allowed ones calls a watched mutating method of the
/// playback, the preview mod or the Live display (<see cref="Targets"/>; others, such as the playback's OffsetCleared, aren't watched).
/// Read from the IL and the metadata without loading a type, so a method that mentions ImGui can't make it throw. Also what a removal, a
/// build and a look reload do when a stop lands between their steps.
/// </summary>
internal static partial class PlaybackDoorFixture
{
    private const string ServiceNamespace = "InstantEdit.Services.Animations.Preview";

    // The mutating methods watched, by their type.
    private static readonly (string Type, string[] Methods)[] Targets =
    [
        ("AnimationPlayback", ["Play", "Pause", "Resume", "Seek", "SetSpeed", "Stop", "GiveReplayBack"]),
        ("AnimationPreviewService", ["ShowAsync", "StopAsync", "StopIfAsync", "RedrawAsync"]),
        ("MotionLiveDisplay", ["Start", "Show", "Stop"]),
    ];

    // The types that may call them: the port and the Physics window's own playback.
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "PlaybackPort", "PhysicsWindow",
    };

    public static void Run(Action<bool, string> check)
    {
        using var stream = File.OpenRead(typeof(TimelinePlayGroup).Assembly.Location);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();

        var targets = new Dictionary<MethodDefinitionHandle, string>();
        var missing = new List<string>();
        foreach (var (typeName, methods) in Targets)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(typeHandle);
                if (reader.GetString(type.Name) != typeName || reader.GetString(type.Namespace) != ServiceNamespace)
                    continue;
                foreach (var methodHandle in type.GetMethods())
                {
                    var name = reader.GetString(reader.GetMethodDefinition(methodHandle).Name);
                    if (methods.Contains(name))
                    {
                        targets[methodHandle] = $"{typeName}.{name}";
                        found.Add(name);
                    }
                }
            }
            missing.AddRange(methods.Where(name => !found.Contains(name)).Select(name => $"{typeName}.{name}"));
        }
        check(missing.Count == 0, "playback door: the scan finds every service method it watches: " + string.Join("; ", missing));

        var offenders = new List<string>();
        var hitsInPort = new HashSet<string>(StringComparer.Ordinal);
        foreach (var methodHandle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(methodHandle);
            if (method.RelativeVirtualAddress == 0)
                continue;
            // Lambdas and async state machines count for the type they are written in.
            var outerHandle = method.GetDeclaringType();
            while (reader.GetTypeDefinition(outerHandle).GetDeclaringType() is { IsNil: false } declaring)
                outerHandle = declaring;
            var outer = reader.GetTypeDefinition(outerHandle);
            if (!reader.GetString(outer.Namespace).StartsWith("InstantEdit.Ui", StringComparison.Ordinal))
                continue;
            var outerName = reader.GetString(outer.Name);
            var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes();
            if (il == null)
                continue;
            // call, callvirt, ldftn and ldvirtftn take a method token; a byte that only looks like
            // one can only fail this, never pass it.
            for (var at = 0; at < il.Length; at++)
            {
                var operand = il[at] is 0x28 or 0x6F ? at + 1
                    : il[at] == 0xFE && at + 1 < il.Length && il[at + 1] is 0x06 or 0x07 ? at + 2
                    : -1;
                if (operand < 0 || operand + 4 > il.Length)
                    continue;
                var token = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(operand, 4));
                var row = token & 0xFFFFFF;
                // The watched types are the plugin's own and not generic, so a call of theirs always takes a definition's token.
                var target = token >>> 24 == 0x06 && row > 0 && row <= reader.MethodDefinitions.Count
                    ? targets.GetValueOrDefault(MetadataTokens.MethodDefinitionHandle(row))
                    : null;
                if (target == null)
                    continue;
                if (outerName == "PlaybackPort")
                    hitsInPort.Add(target);
                if (Allowed.Contains(outerName))
                    continue;
                var offender = $"{outerName}.{WrittenIn(reader, method, outerHandle)} calls {target}";
                if (!offenders.Contains(offender))
                    offenders.Add(offender);
            }
        }
        check(offenders.Count == 0,
            "playback door: no UI type but the port and the Physics window calls a watched mutating method of the playback, the preview mod or the Live display: " +
            string.Join("; ", offenders));
        var watched = Targets.Sum(target => target.Methods.Length);
        check(hitsInPort.Count == watched, $"playback door: the scan sees the port call each of the {watched} watched methods, {hitsInPort.Count} seen");
        Removal(check);
        BuildResult(check);
        BuildRedraw(check);
        ReloadMod(check);
        WaitKept(check);
    }

    /// <summary>
    /// Phase 4 Task 8 (a): a look reload's job that ends on another epoch (a stop meanwhile) takes its own mod down unless someone else holds
    /// it then. Its ShowMod and a stop's StopMod each reach the preview mod's gate from a task of their own (AnimationPreviewService's Task.Run
    /// before its gate), so the gate's order isn't the order of the calls, and a stop that finds no mod up yet (the job's ShowMod not at the gate)
    /// orders no removal at all. The job's return (RedrawMark.ReloadGoesOn) is driven with the gate's order as the test lands it; its takedown is
    /// the conditional stop (AnimationPreviewService.StopIfAsync), which removes the mod under the gate only while it still shows the revision the
    /// reload's ShowMod registered (review F2), and a takedown that removed files redraws (review F1).
    /// </summary>
    private static void ReloadMod(Action<bool, string> check)
    {
        // The revision the mod shows as the gate leaves it (none when down), and the calls in the order they reach the gate. Landing: the stop's
        // StopMod wins the gate before the job's ShowMod ("stop first"), and its StopAndRedraw then redraws with the reload's files in ("stop then
        // redraw"); the stop found no mod up and removed nothing ("nothing up"); the stop's StopMod comes after the ShowMod ("stop after"); Stop
        // then Preview, the new build's ShowMod reaching the gate before the takedown ("build first"). With owned, a new build holds the mod when
        // the job reads its epoch, and its ShowMod comes after.
        static (string? Mod, string Calls) Ran(string? landing, bool owned = false)
        {
            string? mod = null;
            var epoch = 1;
            var calls = new List<string>();
            void Show(string who)
            {
                mod = who;
                calls.Add($"{who}: show");
            }
            void Stop()
            {
                mod = null;
                calls.Add("stop: remove");
            }
            // The conditional stop, under the gate: only the revision the reload showed comes down.
            bool StopIf()
            {
                if (mod != "job")
                {
                    calls.Add("job: keep");
                    return false;
                }
                mod = null;
                calls.Add("job: remove");
                return true;
            }
            if (landing != null)
                epoch++;
            if (landing is "stop first" or "stop then redraw")
                Stop();
            Show("job");
            if (landing == "stop then redraw")
                calls.Add("stop: redraw");
            if (landing == "stop after")
                Stop();
            if (landing == "build first")
                Show("build");
            var goes = RedrawMark.ReloadGoesOn(() => Task.FromResult((epoch == 1, owned)), () => Task.FromResult(StopIf()),
                () => { calls.Add("job: redraw"); return Task.CompletedTask; }).GetAwaiter().GetResult();
            if (goes)
                calls.Add("job: goes on");
            if (owned)
                Show("build");
            return (mod, string.Join("; ", calls));
        }

        var plain = Ran(null);
        check(plain is ("job", "job: show; job: goes on"), $"reload mod: a look reload not stopped shows its mod and goes on to its redraw ({plain}) [Task 8 (a)]");
        var first = Ran("stop first");
        check(first is (null, "stop: remove; job: show; job: remove; job: redraw"),
            $"reload mod: a stop whose removal wins the gate before the look reload's ShowMod: the job, on another epoch, takes its mod down and redraws ({first}) [Task 8 (a)]");
        var redrawn = Ran("stop then redraw");
        check(redrawn is (null, "stop: remove; job: show; stop: redraw; job: remove; job: redraw"),
            $"reload mod: a stop's redraw that loaded the late reload's files: the job takes them down and redraws again, so no stale looks stay shown ({redrawn}) [Task 8 (a); review F1]");
        var nothing = Ran("nothing up");
        check(nothing is (null, "job: show; job: remove; job: redraw"),
            $"reload mod: a stop that found no mod up removed nothing: the job, on another epoch, takes its mod down ({nothing}) [Task 8 (a)]");
        var after = Ran("stop after");
        check(after is (null, "job: show; stop: remove; job: keep"),
            $"reload mod: a stop whose removal comes after the ShowMod takes the mod down; the job finds nothing of its own, removes and redraws nothing ({after}) [Task 8 (a)]");
        var build = Ran("build first");
        check(build is ("build", "job: show; build: show; job: keep"),
            $"reload mod: Stop then Preview, the new build's ShowMod at the gate before the takedown: the build keeps its files, no redraw ({build}) [Task 8 (a); review F2]");
        var held = Ran("stop first", owned: true);
        check(held is ("build", "stop: remove; job: show; build: show"),
            $"reload mod: a new build holding the mod when the job reads its epoch keeps it: the job takes nothing down, the build's files go in ({held}) [Task 8 (a)]");

        // Whom the mod is held for: the build running on the epoch now, or a preview built and shown since (also under Live over it); not a build
        // stopped since (its job takes its own mod down), Live on the clip's own file, or nothing.
        var none = default(PlaybackState) with { Timeline = 3182, BuildEpoch = 5, LooksEpoch = 4 };
        var shown = none with { Print = "A", Actor = 201 };
        check(TimelinePreview.ModOwned(none with { Job = true, JobEpoch = 5 }) && !TimelinePreview.ModOwned(none with { Job = true, JobEpoch = 4 }) &&
              TimelinePreview.ModOwned(shown) && TimelinePreview.ModOwned(shown with { LiveWanted = true, LiveStarted = true, LivePreview = new LiveOver("A", 3182, 201, null) }) &&
              !TimelinePreview.ModOwned(shown with { Print = "B", LiveWanted = true, LiveStarted = true }) && !TimelinePreview.ModOwned(none),
            "reload mod: the mod is held by the build running now or a preview shown (also under Live over it), not by a stopped build, Live on " +
            "the clip's own file or nothing [Task 8 (a)]");
    }

    /// <summary>Phase 4 Task 5 (b): the waiting preview's kept arguments stay only while the state waits, so every end of a wait clears them.</summary>
    private static void WaitKept(Action<bool, string> check)
    {
        (InstantEdit.Models.SkeletonStandard? Repair, bool Live) kept = (InstantEdit.Models.SkeletonStandard.Ivcs, true);
        check(TimelinePreview.KeptWait(true, kept) == kept && TimelinePreview.KeptWait(false, kept) == null && TimelinePreview.KeptWait(true, null) == null,
            "playback door: a run leaves the waiting preview's kept arguments only while the state waits [phase 4 Task 5 (b); review F5]");
    }

    /// <summary>
    /// Phase 3 Task 11 (review F5): a stop landing while the build's job checks its epoch leaves the redraw owed to exactly one side, which
    /// makes it, and none owed after. The job's order of the mark and the check (RedrawMark.BuildGoesOn) is driven with a stop taking the
    /// mark as the RemoveMod act takes it, landed before the job's step, before and after its epoch read, and after it goes on.
    /// </summary>
    private static void BuildRedraw(Action<bool, string> check)
    {
        // What the stop and the job call, in order, and whether a redraw is still owed after.
        // Shown: an earlier preview still shown while this one builds owes its redraw already. "split": the stop's epoch is written at its
        // first order and its mark taken at RemoveMod several orders later, the whole job landing between the two.
        static (string Calls, bool Owed) Ran(string? landing, bool shown = false)
        {
            var mark = new RedrawMark();
            if (shown)
                mark.Owe();
            var epoch = 1;
            var calls = new List<string>();
            void Take() => calls.Add(mark.Take() ? "stop: remove, redraw" : "stop: remove");
            void Stop()
            {
                epoch++;
                Take();
            }
            if (landing == "before")
                Stop();
            if (landing == "split")
                epoch++;
            var goes = mark.BuildGoesOn(() =>
                {
                    if (landing == "before read")
                        Stop();
                    var same = epoch == 1;
                    if (landing == "after read")
                        Stop();
                    return same;
                },
                () => { calls.Add("job: remove"); return Task.CompletedTask; }).GetAwaiter().GetResult();
            if (goes)
            {
                if (landing == "after")
                    Stop();
                calls.Add("job: redraw");
            }
            if (landing == "split")
                Take();
            return (string.Join("; ", calls), mark.Owed);
        }

        var plain = Ran(null);
        check(plain is ("job: redraw", true), $"build redraw: a build not stopped marks the redraw owed once and makes its own ({plain}) [Task 11; F5]");
        var before = Ran("before");
        check(before is ("stop: remove; job: remove", false),
            $"build redraw: a stop before the job marks removes the mod alone; the job reads another epoch, takes its mark back and only takes its mod down, no redraw, as before ({before}) [Task 11; F5]");
        var between = Ran("before read");
        check(between is ("stop: remove, redraw; job: remove", false),
            $"build redraw: a stop between the job's mark and its epoch read takes the mark and redraws; the job only takes its mod down ({between}) [Task 11; F5]");
        var read = Ran("after read");
        check(read is ("stop: remove, redraw; job: redraw", false),
            $"build redraw: a stop right after the job's epoch read takes the mark the job set first and redraws, so none stays owed for nobody ({read}) [Task 11; F5]");
        var after = Ran("after");
        check(after is ("stop: remove, redraw; job: redraw", false),
            $"build redraw: a stop after the job goes on takes the mark and redraws, the job's redraw the build's own ({after}) [Task 11; F5]");
        var split = Ran("split");
        check(split is ("job: remove; stop: remove", false),
            $"build redraw: a stop whose epoch is written before the job and whose mark is taken after it: the job takes back its own mark, the stop removes alone ({split}) [Task 11; F5]");
        // An earlier preview still shown (Preview pressed again over it) owes its redraw: the job never takes that mark back, so the stop
        // still redraws for it, however the two land (review of Task 11, F1).
        var shownSplit = Ran("split", shown: true);
        check(shownSplit is ("job: remove; stop: remove, redraw", false),
            $"build redraw: over a preview still shown, a stop whose mark is taken after the stopped job still redraws for that preview ({shownSplit}) [Task 11; F5]");
        var shownBefore = Ran("before", shown: true);
        check(shownBefore is ("stop: remove, redraw; job: remove", false),
            $"build redraw: over a preview still shown, a stop before the job redraws for that preview; the job takes back only its own mark ({shownBefore}) [Task 11; F5]");
        var shownBetween = Ran("before read", shown: true);
        var shownPlain = Ran(null, shown: true);
        check(shownBetween is ("stop: remove, redraw; job: remove", false) && shownPlain is ("job: redraw", true),
            $"build redraw: over a preview still shown, a stop between the job's mark and its read redraws once; a build not stopped owes one redraw ({shownBetween}; {shownPlain}) [Task 11; F5]");
    }

    /// <summary>
    /// Phase 3 Task 10 (d): a failed build's note is its own job's error. The preview keeps its build's own result (PreviewJobResult), written
    /// inside the job before the animation service reads idle, as the service's status forms the text; a cancelled build is no failure, and
    /// another job's failure, or the next job's start, never reaches it.
    /// </summary>
    private static void BuildResult(Action<bool, string> check)
    {
        // Runs a job's work as the service's Launch does (its catch takes every failure); the result as the next continuation reads it, which
        // runs before anything that waits for the job to end (the service reading idle).
        static (string? Seen, bool Faulted) Ran(PreviewJobResult? result, Func<Task> work)
        {
            string? seen = null;
            var job = PreviewJobResult.Watch(result, work);
            var read = job.ContinueWith(_ => seen = result?.Failed, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            read.Wait();
            return (seen, job.IsFaulted);
        }
        static Func<Task> Fails(Exception error) => async () =>
        {
            await Task.Yield();
            throw error;
        };

        var own = new PreviewJobResult();
        var (seen, faulted) = Ran(own, Fails(new InvalidDataException("A prop's file is gone.")));
        check(seen == "A prop's file is gone." && faulted && TimelinePreview.BuildFailed(own) == "A prop's file is gone.",
            $"build result: a build that fails keeps its own error, written before its job ends, and still fails the job for the service's status ({seen ?? "none"}) [Task 10]");
        // The next job's start resets the service's LastFailed; another job ending well or failing after it leaves the build's own result.
        Ran(null, () => Task.CompletedTask);
        Ran(null, Fails(new InvalidOperationException("Another edit failed.")));
        check(TimelinePreview.BuildFailed(own) == "A prop's file is gone.",
            "build result: the build's own failure is not lost when another job ran since, well or failed [Task 10]");

        var mine = new PreviewJobResult();
        Ran(mine, () => Task.CompletedTask);
        Ran(null, Fails(new InvalidOperationException("Another edit failed.")));
        check(TimelinePreview.BuildFailed(mine) == null, "build result: a build that ended well takes no other job's failure [Task 10]");

        var wrapped = new PreviewJobResult();
        Ran(wrapped, Fails(new InvalidOperationException("The build failed.", new InvalidDataException("The skeleton is gone."))));
        check(TimelinePreview.BuildFailed(wrapped) == "The skeleton is gone.",
            "build result: the error's text is the one the service's status forms (the inner exception's message first) [Task 10]");

        var cancelled = new PreviewJobResult();
        var stopped = new PreviewJobResult();
        Ran(cancelled, Fails(new OperationCanceledException()));
        Ran(stopped, Fails(new TaskCanceledException()));
        check(TimelinePreview.BuildFailed(cancelled) == null && TimelinePreview.BuildFailed(stopped) == null && TimelinePreview.BuildFailed(new PreviewJobResult()) == null &&
              TimelinePreview.BuildFailed(null) == null,
            "build result: a cancelled build, one whose job never started and none at all show no error [Task 10]");

        // The status the build's job ends on (the service's, which Save every actor's row and the Working note show): playing, with the redraw's
        // note; not played, the preview has ended (another epoch, ended while it waited, or its play refused: ruling 2026-11-27), so the
        // error alone, no "Preview on.".
        check(!TimelinePreview.BuildStatus(true, null, "x").Contains('x') &&
              TimelinePreview.BuildStatus(false, null, "The GPose target changed. Press Preview again.") == "The GPose target changed. Press Preview again." &&
              TimelinePreview.BuildStatus(false, "Redrawn late.", null) == "",
            "build status: a build that played says no error; one that didn't ended its preview, and says only the error [ruling 2026-11-27]");
        // The job's status takes the text its BuildDone carries (the refusal's, the throw's), not the playback's error, which the preview's Stop
        // has cleared by then (Stopped.) and a throw never wrote (review F1).
        var told = new TaskCompletionSource<(bool Played, string? Text)>();
        TimelinePreview.TellBuild(told, new PlaybackOrder(PlaybackAct.BuildDone, Text: "The GPose target changed. Press Preview again."));
        var playedTold = new TaskCompletionSource<(bool Played, string? Text)>();
        TimelinePreview.TellBuild(playedTold, new PlaybackOrder(PlaybackAct.BuildDone, Flag: true));
        check(told.Task.IsCompleted && TimelinePreview.BuildStatus(told.Task.Result.Played, null, told.Task.Result.Text) == "The GPose target changed. Press Preview again." &&
              playedTold.Task.Result == (true, null),
            "build status: the job ends on the text its BuildDone order carries, the refusal's or the throw's [ruling 2026-11-27; review F1]");
    }

    private static void Removal(Action<bool, string> check)
    {
        var removed = 0;
        var stop = new TaskCompletionSource();
        var gone = TimelinePreview.After(stop.Task, () => { removed++; return Task.CompletedTask; });
        check(removed == 0, "playback door: the mod's removal is not issued when a read or save asks for it");
        var waiting = gone();
        check(removed == 0 && !waiting.IsCompleted, "playback door: it waits for the removal already running");
        stop.SetResult();
        waiting.GetAwaiter().GetResult();
        check(removed == 1, "playback door: then the mod is removed again, once, on the task that awaits it");

        var failed = new TaskCompletionSource();
        failed.SetException(new InvalidOperationException("The removal failed."));
        var removedAfterFault = 0;
        var faulted = TimelinePreview.After(failed.Task, () => { removedAfterFault++; return Task.CompletedTask; });
        var threw = false;
        try { faulted().GetAwaiter().GetResult(); }
        catch (InvalidOperationException e) when (e.Message == "The removal failed.") { threw = true; }
        check(threw && removedAfterFault == 0, "playback door: when the removal already running faults, awaiting the next one faults and the mod isn't removed again");

        // A save takes the removal running (its task, as the save's own task faults with it): the save's status shows that removal's error,
        // and every one of a join's (Live's looks, then the mod again), not the first only.
        static string Saved(Task ending)
        {
            var save = Task.Run(async () => await TimelinePreview.After(ending, () => Task.CompletedTask)());
            try { save.Wait(); }
            catch (AggregateException) { }
            return TimelinePreview.FaultText(save.Exception);
        }
        check(Saved(failed.Task) == "The removal failed.", "playback door: a save that took a failed removal shows its error [removal error]");
        var looks = new TaskCompletionSource();
        looks.SetException(new InvalidOperationException("The looks could not be removed."));
        var joined = Saved(Task.WhenAll(looks.Task, failed.Task));
        check(joined.Contains("The looks could not be removed.", StringComparison.Ordinal) && joined.Contains("The removal failed.", StringComparison.Ordinal),
            $"playback door: a save that took a join of removals shows every one's error ({joined}) [removal error]");

        // The window closed (or Cancel) while a save still awaited its removal: no wait is set up after it, which nothing would step (F1).
        check(TimelinePreview.SaveWaitsFor(redrawn: true, released: false) && !TimelinePreview.SaveWaitsFor(redrawn: true, released: true) &&
              !TimelinePreview.SaveWaitsFor(redrawn: false, released: false),
            "playback door: a save waits for its stop's redraw only when it redrew and the save wasn't released since its stop [cell 14; F1]");
    }

    /// <summary>
    /// The method <paramref name="method"/> is written in, as its source names it: a lambda's, a local function's and an async state
    /// machine's is the method around it; an explicit interface implementation keeps its interface.
    /// </summary>
    private static string WrittenIn(MetadataReader reader, MethodDefinition method, TypeDefinitionHandle outer)
    {
        var name = reader.GetString(method.Name);
        var generated = Generated().Match(name);
        for (var type = method.GetDeclaringType(); !generated.Success && type != outer; type = reader.GetTypeDefinition(type).GetDeclaringType())
            generated = Generated().Match(reader.GetString(reader.GetTypeDefinition(type).Name));
        var written = generated.Success ? generated.Groups[1].Value : name;
        var parts = written.Split('.');
        return parts.Length > 2 ? $"{parts[^2]}.{parts[^1]}" : written;
    }

    // A compiler-generated name: <Method>b__0_1, <Method>g__Local|0_1, <<Method>b__0>d, <Method>d__12.
    [GeneratedRegex("^<+([^<>]+)>")]
    private static partial Regex Generated();
}
