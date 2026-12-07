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
/// playback, the preview mod or the Live display (<see cref="Targets"/>; others, such as the playback's OffsetCleared, aren't watched),
/// and TimelinePreview keeps no playback flag in a field of its own (<see cref="Fields"/>). Read from the IL and the metadata without
/// loading a type, so a method that mentions ImGui can't make it throw.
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

    // TimelinePreview's instance fields, an auto-property's by its property's name: every playback flag is in the state, which only the
    // rules write; the rest is the shell's (services, tasks, per-frame derivations, a run's hand-offs) and the content it owns.
    private static readonly HashSet<string> PreviewFields = new(StringComparer.Ordinal)
    {
        // The state, the port and the facts cache.
        "state", "port", "facts", "factsStale", "factsCalls", "factsClears", "factsGathered", "factsRead", "factsSkeleton", "factsUnavailable",
        // The shell.
        "session", "decode", "content", "memberFingerprint", "memberLength", "loaderFingerprint", "loaderTimeline",
        "lastMirror", "lastGroupFrame", "playheadFollowed", "workerGeneration", "previewRedrawn", "previewStop", "lastSeekFrame", "lookSync",
        "lookSyncing", "waitingFor", "Dragging", "Follow", "ExpressionsIntoMod", "SaveDestination", "FileChanged", "running", "lastPlayed", "lastRedraw",
        "reloadGoesOn", "buildDone", "buildShown", "reloadDone", "saveDone", "stopRedraws", "OtherSaveWaits", "saveReleased", "buildJob",
        "buildJobs",
    };

    // PreviewContent's services, which it shares with the shell or is handed by it, and its own fields: the shown content (phase 4 Task 15).
    private static readonly HashSet<string> ContentServices = new(StringComparer.Ordinal) { "session", "effectLooks", "soundFiles", "facesChoice" };
    private static readonly HashSet<string> ContentFields = new(StringComparer.Ordinal)
    {
        "previewDocument", "liveDecoded", "previewSkeleton", "builtDocument", "builtPrints", "builtFaces", "previewBaseFiles", "previewManipulations",
        "previewRest", "shownLooks", "lookPending", "lookPendingAt", "staleChecked", "lookChecked", "previewStale", "builtFor", "builtLength",
        // The body's build a face plays over (ruling 2026-11-29).
        "Underlay",
        // What the built timeline was written from, and VFX events moved since, shown without a build (effect gizmo, 2026-12-04).
        "builtWritten", "placing",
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

        // The one door from outside the Timeline (cell 23): the Physics window's walk reaches the preview only through the callback the plugin
        // wires to TimelineWindow.OutsidePlay, which steps TimelinePreview.OutsidePlay; no other type steps it.
        var previewMethods = new Dictionary<MethodDefinitionHandle, string>();
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            if (reader.GetString(type.Name) == "TimelinePreview" && reader.GetString(type.Namespace) == "InstantEdit.Ui.Timeline")
                foreach (var methodHandle in type.GetMethods())
                    previewMethods[methodHandle] = reader.GetString(reader.GetMethodDefinition(methodHandle).Name);
        }
        var doorCallers = new HashSet<string>(StringComparer.Ordinal);
        var physicsReaches = new HashSet<string>(StringComparer.Ordinal);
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
            // call, callvirt, ldftn and ldvirtftn take a method token, a definition's or a reference's; a byte that only looks like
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
                if (token >>> 24 == 0x06 && row > 0 && row <= reader.MethodDefinitions.Count &&
                    previewMethods.TryGetValue(MetadataTokens.MethodDefinitionHandle(row), out var previewMethod))
                {
                    if (previewMethod == "OutsidePlay")
                        doorCallers.Add(outerName);
                    if (outerName == "PhysicsWindow")
                        physicsReaches.Add(previewMethod);
                }
                var target = row == 0 ? null
                    : token >>> 24 == 0x06 && row <= reader.MethodDefinitions.Count ? targets.GetValueOrDefault(MetadataTokens.MethodDefinitionHandle(row))
                    : token >>> 24 == 0x0A && row <= reader.GetTableRowCount(TableIndex.MemberRef) ? Watched(reader, MetadataTokens.MemberReferenceHandle(row))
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
        check(previewMethods.ContainsValue("OutsidePlay") && doorCallers.SetEquals(["TimelineWindow"]) && physicsReaches.Count == 0,
            "playback door: the Physics window's walk reaches the Timeline's playback through one door, TimelineWindow.OutsidePlay, the only caller of " +
            $"TimelinePreview.OutsidePlay [cell 23] (callers: {string.Join(", ", doorCallers)}; the Physics window calls: {string.Join(", ", physicsReaches)})");
        var watched = Targets.Sum(target => target.Methods.Length);
        check(hitsInPort.Count == watched, $"playback door: the scan sees the port call each of the {watched} watched methods, {hitsInPort.Count} seen");
        // This assembly reaches the plugin's methods through MemberRefs: the scan's reading of one names the method it refers to.
        using (var own = new PEReader(File.OpenRead(typeof(PlaybackDoorFixture).Assembly.Location)))
        {
            var ownReader = own.GetMetadataReader();
            check(ownReader.MemberReferences.Any(handle => Named(ownReader, handle) == ("InstantEdit.Ui.Timeline", "TimelinePreview", "After")),
                "playback door: the scan reads a MemberRef's type and name");
        }
        Fields(reader, check);
        Removal(check);
        BuildResult(pe, reader, check);
        BuildRedraw(check);
        ReloadMod(pe, reader, check);
        LooseEnds(pe, reader, check);
    }

    /// <summary>
    /// Phase 4 Task 8 (a): a look reload's job that ends on another epoch (a stop meanwhile) takes its own mod down unless someone else holds
    /// it then. Its ShowMod and a stop's StopMod each reach the preview mod's gate from a task of their own (AnimationPreviewService's Task.Run
    /// before its gate), so the gate's order isn't the order of the calls, and a stop that finds no mod up yet (the job's ShowMod not at the gate)
    /// orders no removal at all. The job's return (RedrawMark.ReloadGoesOn) is driven with the gate's order as the test lands it; its takedown is
    /// the conditional stop (AnimationPreviewService.StopIfAsync), which removes the mod under the gate only while it still shows the revision the
    /// reload's ShowMod registered (review F2), and a takedown that removed files redraws (review F1).
    /// </summary>
    private static void ReloadMod(PEReader pe, MetadataReader reader, Action<bool, string> check)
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

        // The IL: ShowAndReload (its lambdas and state machines too) returns through ReloadGoesOn, and its takedown is the conditional stop,
        // keyed on the revision its ShowMod registered, never the stop's StopAndRedraw (review F2).
        var called = new HashSet<string>(StringComparer.Ordinal);
        foreach (var methodHandle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(methodHandle);
            if (method.RelativeVirtualAddress == 0)
                continue;
            var outerHandle = method.GetDeclaringType();
            while (reader.GetTypeDefinition(outerHandle).GetDeclaringType() is { IsNil: false } declaring)
                outerHandle = declaring;
            var outer = reader.GetTypeDefinition(outerHandle);
            if (reader.GetString(outer.Name) != "TimelinePreview" || reader.GetString(outer.Namespace) != "InstantEdit.Ui.Timeline" ||
                WrittenIn(reader, method, outerHandle) != "ShowAndReload" || pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes() is not { } il)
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
                called.Add($"{reader.GetString(reader.GetTypeDefinition(target.GetDeclaringType()).Name)}.{reader.GetString(target.Name)}");
            }
        }
        check(called.Contains("RedrawMark.ReloadGoesOn") && called.Contains("PlaybackPort.StopModIf") && !called.Contains("TimelinePreview.StopAndRedraw"),
            "reload mod: ShowAndReload returns through ReloadGoesOn and takes its files down through the conditional stop, never StopAndRedraw " +
            $"(calls: {string.Join(", ", called.Order(StringComparer.Ordinal))}) [Task 8 (a); review F2]");
    }

    /// <summary>
    /// Phase 4 Task 5, the shell's own leftovers, read from the IL: (b) the waiting preview's kept arguments follow the state's wait after every
    /// run (Run writes waitingFor), so every end of a wait clears them; (e) the clip a preview was built for is forgotten once the window
    /// closes (PreviewContent.WindowClosed, which TimelineWorkspace.Close calls, writes builtFor), as BuiltOnce's "since the window opened" says.
    /// </summary>
    private static void LooseEnds(PEReader pe, MetadataReader reader, Action<bool, string> check)
    {
        // A method's IL by its type's and its own name (every overload's, concatenated); none when there is no such method.
        byte[] Il(string typeName, string name)
        {
            var all = new List<byte>();
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(typeHandle);
                if (reader.GetString(type.Name) != typeName || reader.GetString(type.Namespace) != "InstantEdit.Ui.Timeline")
                    continue;
                foreach (var methodHandle in type.GetMethods())
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    if (reader.GetString(method.Name) == name && method.RelativeVirtualAddress != 0 && pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes() is { } il)
                        all.AddRange(il);
                }
            }
            return [.. all];
        }
        // The fields a method of the type stores to: stfld with a field definition's token, or ldflda right before initobj (a nullable
        // struct set to null).
        HashSet<string> Stores(string name, string typeName = "TimelinePreview")
        {
            var il = Il(typeName, name);
            var stored = new HashSet<string>(StringComparer.Ordinal);
            for (var at = 0; at + 4 < il.Length; at++)
            {
                if (il[at] != 0x7D && !(il[at] == 0x7C && at + 6 < il.Length && il[at + 5] == 0xFE && il[at + 6] == 0x15))
                    continue;
                var token = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(at + 1, 4));
                var row = token & 0xFFFFFF;
                if (token >>> 24 == 0x04 && row > 0 && row <= reader.FieldDefinitions.Count)
                    stored.Add(reader.GetString(reader.GetFieldDefinition(MetadataTokens.FieldDefinitionHandle(row)).Name));
            }
            return stored;
        }
        // The methods of TimelinePreview (or of intoType) a method of the given type calls (call or callvirt with a method definition's token).
        HashSet<string> CallsIntoPreview(string typeName, string name, string intoType = "TimelinePreview")
        {
            var il = Il(typeName, name);
            var called = new HashSet<string>(StringComparer.Ordinal);
            for (var at = 0; at + 4 < il.Length; at++)
            {
                if (il[at] is not (0x28 or 0x6F))
                    continue;
                var token = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(at + 1, 4));
                var row = token & 0xFFFFFF;
                if (token >>> 24 != 0x06 || row == 0 || row > reader.MethodDefinitions.Count)
                    continue;
                var method = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row));
                if (reader.GetString(reader.GetTypeDefinition(method.GetDeclaringType()).Name) == intoType)
                    called.Add(reader.GetString(method.Name));
            }
            return called;
        }

        var run = Stores("Run");
        var runCalls = CallsIntoPreview("TimelinePreview", "Run");
        // The condition is the seam's (KeptWait), checked by value; the IL shows Run hands its result to the field. What Run passes it (the
        // state's Waiting, not its negation) the IL can't tell: a wait's end clearing the arguments shows only in game (review F5).
        (InstantEdit.Models.SkeletonStandard? Repair, bool Live) kept = (InstantEdit.Models.SkeletonStandard.Ivcs, true);
        check(TimelinePreview.KeptWait(true, kept) == kept && TimelinePreview.KeptWait(false, kept) == null && TimelinePreview.KeptWait(true, null) == null &&
              run.Contains("waitingFor") && runCalls.Contains("KeptWait"),
            "playback door: every run leaves the waiting preview's kept arguments only while the state waits, so every end of a wait clears them " +
            $"(Run stores: {string.Join(", ", run.Order(StringComparer.Ordinal))}; calls KeptWait: {runCalls.Contains("KeptWait")}) [phase 4 Task 5 (b); review F5]");
        // The window's close (TimelineWorkspace.Close, which a removed workspace's close runs too) forgets the clip a preview was built for through
        // a call of its own; a save's Cancel (ReleaseSave, which Close calls as well) doesn't (review F3). The clip is the content's (Task 15): a
        // preview method forgets it by storing it itself or through a content method that does.
        HashSet<string> Forgets(string name) =>
        [
            .. Stores(name).Where(field => field == "builtFor"),
            .. CallsIntoPreview("TimelinePreview", name, "PreviewContent").Where(called => Stores(called, "PreviewContent").Contains("builtFor")).Select(called => "content." + called),
        ];
        var closing = CallsIntoPreview("TimelineWorkspace", "Close").Where(name => name is not ("Stop" or "ReleaseSave") && Forgets(name).Count > 0).ToList();
        var release = Forgets("ReleaseSave");
        check(closing.Count > 0 && release.Count == 0,
            "playback door: the window's close forgets the clip a preview was built for, so Preview reads plain when the window opens again, and a " +
            $"save's Cancel doesn't (Close's own call: {string.Join(", ", closing)}; ReleaseSave forgets: {string.Join(", ", release.Order(StringComparer.Ordinal))}) [phase 4 Task 5 (e); review F3]");

        // The content steps no rule, calls no port or trace and never the shell back (Task 15): every method of PreviewContent, its lambdas too.
        var reached = new HashSet<string>(StringComparer.Ordinal);
        foreach (var methodHandle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(methodHandle);
            if (method.RelativeVirtualAddress == 0)
                continue;
            var outerHandle = method.GetDeclaringType();
            while (reader.GetTypeDefinition(outerHandle).GetDeclaringType() is { IsNil: false } declaring)
                outerHandle = declaring;
            var outer = reader.GetTypeDefinition(outerHandle);
            if (reader.GetString(outer.Name) != "PreviewContent" || reader.GetString(outer.Namespace) != "InstantEdit.Ui.Timeline" ||
                pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes() is not { } il)
                continue;
            for (var at = 0; at + 4 < il.Length; at++)
            {
                if (il[at] is not (0x28 or 0x6F or 0x73))
                    continue;
                var token = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(at + 1, 4));
                var row = token & 0xFFFFFF;
                if (token >>> 24 != 0x06 || row == 0 || row > reader.MethodDefinitions.Count)
                    continue;
                var type = reader.GetString(reader.GetTypeDefinition(reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row)).GetDeclaringType()).Name);
                if (type is "PlaybackRules" or "PlaybackRunner" or "PlaybackPort" or "PlaybackTrace" or "TimelinePreview")
                    reached.Add(type);
            }
        }
        check(reached.Count == 0 && Il("PreviewContent", "Prepare").Length > 0,
            "playback door: PreviewContent calls no method of PlaybackRules, PlaybackRunner, PlaybackPort, PlaybackTrace or TimelinePreview (the " +
            "faces delegate it is handed is its only call into the shell) [Task 15]" +
            (reached.Count > 0 ? ": " + string.Join(", ", reached.Order(StringComparer.Ordinal)) : ""));

        // PreviewWanted hands PreviewNeeded the state's reads in the order of its parameters (review of Task 15, L2): after its own early
        // return (LiveWanted, LivePreview), shown is Print's and live LiveWanted's. Two bools swapped compile, so the IL's state getters
        // before the call pin it. Live on its own, the early return's case, is handed no more (phase 4 Task 17 (9)).
        var wanted = Il("TimelinePreview", "PreviewWanted");
        var reads = new List<string>();
        var needed = false;
        for (var at = 0; at + 4 < wanted.Length && !needed; at++)
        {
            if (wanted[at] is not (0x28 or 0x6F))
                continue;
            var token = BinaryPrimitives.ReadInt32LittleEndian(wanted.AsSpan(at + 1, 4));
            var row = token & 0xFFFFFF;
            if (token >>> 24 != 0x06 || row == 0 || row > reader.MethodDefinitions.Count)
                continue;
            var called = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row));
            var type = reader.GetString(reader.GetTypeDefinition(called.GetDeclaringType()).Name);
            var name = reader.GetString(called.Name);
            if (type == "PlaybackState")
                reads.Add(name.Replace("get_", "", StringComparison.Ordinal));
            needed = type == "PreviewContent" && name == "PreviewNeeded";
        }
        check(needed && reads.SequenceEqual(["LiveWanted", "LivePreview", "Print", "LiveWanted"]),
            "playback door: Preview's wanted note hands PreviewNeeded shown (Print) and live (LiveWanted) in that order, and no Live on its own " +
            $"(reads before the call: {string.Join(", ", reads)}) [Task 15; review L2; phase 4 Task 17 (9)]");

        // Phase 4 Task 17 (1): the gizmo's hold after a drag asks the display whether it shows the layers it was given, the face's shifted to
        // its anchor (PreviewContent.LiveLayers, as UpdateLive hands them), not the document's own, which an anchored face never shows.
        var gizmo = CallsIntoPreview("TimelineWorkspace", "DrawGizmo", "PreviewContent");
        check(gizmo.Contains("LiveLayers") && gizmo.Contains("LiveLinks"),
            $"playback door: the gizmo's hold reads Live as showing the layers Live was handed (calls: {string.Join(", ", gizmo.Order(StringComparer.Ordinal))}) [phase 4 Task 17 (1)]");

        // Phase 4 Task 17 (8): the service's PreviewTimeline hands back Launch's task, null when it started none (a worker thread's edit
        // launched between Build's Busy read and the call), and Build reads it: the build ends as refused, as when the service is busy.
        var returns = reader.MethodDefinitions.Select(reader.GetMethodDefinition)
            .Where(method => reader.GetString(method.Name) == "PreviewTimeline" && reader.GetString(reader.GetTypeDefinition(method.GetDeclaringType()).Name) == "AnimationEditService")
            .Select(method =>
            {
                var blob = reader.GetBlobReader(method.Signature);
                if (blob.ReadSignatureHeader().IsGeneric)
                    blob.ReadCompressedInteger();
                blob.ReadCompressedInteger();
                return blob.ReadSignatureTypeCode();
            }).ToList();
        var build = Il("TimelinePreview", "Build");
        var dropped = new List<bool>();
        for (var at = 0; at + 5 < build.Length; at++)
        {
            if (build[at] is not (0x28 or 0x6F))
                continue;
            var token = BinaryPrimitives.ReadInt32LittleEndian(build.AsSpan(at + 1, 4));
            var row = token & 0xFFFFFF;
            if (token >>> 24 == 0x06 && row > 0 && row <= reader.MethodDefinitions.Count &&
                reader.GetString(reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row)).Name) == "PreviewTimeline")
                dropped.Add(build[at + 5] == 0x26);
        }
        check(returns.Count == 1 && returns[0] != SignatureTypeCode.Void && dropped is [false],
            $"playback door: a preview build whose job the service didn't start ends as refused (PreviewTimeline returns {(returns.Count == 1 ? returns[0] : "?")}; " +
            $"Build's calls dropping it: {string.Join(", ", dropped)}) [phase 4 Task 17 (8)]");

        // Review M3: a run that sets no clip (Poll's, the build's own step) can order Live on after a build that won't play, whose read acts on
        // the clip open now: LiveSource falls back to the session's open clip (an IL pin of the fallback, not its behaviour; the shell has no
        // seam to run it offline).
        var liveSource = CallsIntoPreview("TimelinePreview", "LiveSource", "TimelineSession");
        check(liveSource.Contains("get_Source") && liveSource.Contains("Fresh"),
            $"playback door: Live's read in a run that set no clip reads the clip open now (LiveSource calls: {string.Join(", ", liveSource.Order(StringComparer.Ordinal))}) [review M3]");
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
    /// another job's failure, or the next job's start, never reaches it. TimelinePreview never reads the service's last job of any kind.
    /// </summary>
    private static void BuildResult(PEReader pe, MetadataReader reader, Action<bool, string> check)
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
        check(TimelinePreview.BuildStatus(true, null, "x") == "Preview playing." && TimelinePreview.BuildStatus(true, "Redrawn late.", null) == "Preview playing. Redrawn late." &&
              TimelinePreview.BuildStatus(false, null, "The GPose target changed. Press Preview again.") == "The GPose target changed. Press Preview again." &&
              TimelinePreview.BuildStatus(false, "Redrawn late.", null) == "",
            "build status: a build that played says so; one that didn't ended its preview, and says only the error [ruling 2026-11-27]");
        // The job's status takes the text its BuildDone carries (the refusal's, the throw's), not the playback's error, which the preview's Stop
        // has cleared by then (Stopped.) and a throw never wrote (review F1).
        var told = new TaskCompletionSource<(bool Played, string? Text)>();
        TimelinePreview.TellBuild(told, new PlaybackOrder(PlaybackAct.BuildDone, Text: "The GPose target changed. Press Preview again."));
        var playedTold = new TaskCompletionSource<(bool Played, string? Text)>();
        TimelinePreview.TellBuild(playedTold, new PlaybackOrder(PlaybackAct.BuildDone, Flag: true));
        check(told.Task.IsCompleted && TimelinePreview.BuildStatus(told.Task.Result.Played, null, told.Task.Result.Text) == "The GPose target changed. Press Preview again." &&
              playedTold.Task.Result == (true, null) && TimelinePreview.BuildStatus(playedTold.Task.Result.Played, null, playedTold.Task.Result.Text) == "Preview playing.",
            "build status: the job ends on the text its BuildDone order carries, the refusal's or the throw's [ruling 2026-11-27; review F1]");

        // The IL: no method of TimelinePreview or its content (their lambdas and state machines too) reads AnimationEditService.LastFailed, the
        // service's last job of any kind.
        var readers = new List<string>();
        foreach (var methodHandle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(methodHandle);
            if (method.RelativeVirtualAddress == 0)
                continue;
            var outerHandle = method.GetDeclaringType();
            while (reader.GetTypeDefinition(outerHandle).GetDeclaringType() is { IsNil: false } declaring)
                outerHandle = declaring;
            var outer = reader.GetTypeDefinition(outerHandle);
            if (reader.GetString(outer.Name) is not ("TimelinePreview" or "PreviewContent") || reader.GetString(outer.Namespace) != "InstantEdit.Ui.Timeline")
                continue;
            var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes();
            if (il == null)
                continue;
            for (var at = 0; at + 4 < il.Length; at++)
            {
                if (il[at] is not (0x28 or 0x6F))
                    continue;
                var token = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(at + 1, 4));
                var row = token & 0xFFFFFF;
                if (token >>> 24 != 0x06 || row == 0 || row > reader.MethodDefinitions.Count)
                    continue;
                var called = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row));
                if (reader.GetString(called.Name) == "get_LastFailed" && reader.GetString(reader.GetTypeDefinition(called.GetDeclaringType()).Name) == "AnimationEditService")
                    readers.Add(WrittenIn(reader, method, outerHandle));
            }
        }
        check(readers.Count == 0,
            $"build result: TimelinePreview and its content never read the animation service's last job of any kind (LastFailed){(readers.Count == 0 ? "" : ": " + string.Join(", ", readers.Distinct()))} [Task 10]");
    }

    /// <summary>
    /// TimelinePreview holds no field but <see cref="PreviewFields"/>: a new playback flag goes into the state, as a row of PlaybackRules
    /// with its test in PlaybackRulesFixture, never into a field of the shell.
    /// </summary>
    private static void Fields(MetadataReader reader, Action<bool, string> check)
    {
        var fields = InstanceFields(reader, "TimelinePreview").Keys.ToHashSet(StringComparer.Ordinal);
        var added = fields.Except(PreviewFields).Order(StringComparer.Ordinal).ToList();
        var gone = PreviewFields.Except(fields).Order(StringComparer.Ordinal).ToList();
        check(fields.Count > 0 && added.Count == 0 && gone.Count == 0,
            "playback fields: TimelinePreview's instance fields are the state, the port, the facts cache, the shell's own and its content; " +
            "a new playback case goes into PlaybackRules as a row, with its test in PlaybackRulesFixture" +
            (added.Count > 0 ? "; new: " + string.Join(", ", added) : "") + (gone.Count > 0 ? "; gone (take it off the list): " + string.Join(", ", gone) : ""));

        // The content is its own class (phase 4 Task 15): its fields are the shown content and the services it is handed, none of them the
        // shell's own, and none of them the rules' state, facts, port or trace, or the shell itself.
        var content = InstanceFields(reader, "PreviewContent");
        var expected = ContentFields.Concat(ContentServices).ToHashSet(StringComparer.Ordinal);
        var contentAdded = content.Keys.Except(expected).Order(StringComparer.Ordinal).ToList();
        var contentGone = expected.Except(content.Keys).Order(StringComparer.Ordinal).ToList();
        check(content.Count > 0 && contentAdded.Count == 0 && contentGone.Count == 0,
            "playback fields: PreviewContent's instance fields are the shown content and its services" +
            (contentAdded.Count > 0 ? "; new: " + string.Join(", ", contentAdded) : "") +
            (contentGone.Count > 0 ? "; gone (take it off the list): " + string.Join(", ", contentGone) : ""));
        var shared = ContentFields.Intersect(fields).Order(StringComparer.Ordinal).ToList();
        check(shared.Count == 0 && !ContentFields.Overlaps(PreviewFields),
            "playback fields: TimelinePreview holds none of the content's fields [Task 15]" + (shared.Count > 0 ? ": " + string.Join(", ", shared) : ""));
        var rules = content.Where(field => field.Value.Contains("Playback", StringComparison.Ordinal) || field.Value.Contains("TimelinePreview", StringComparison.Ordinal))
            .Select(field => $"{field.Key} ({field.Value})").Order(StringComparer.Ordinal).ToList();
        check(content.Values.Any(type => type == "TimelineSession") && rules.Count == 0,
            "playback fields: PreviewContent holds no playback state, facts, port or trace, nor the shell [Task 15]" +
            (rules.Count > 0 ? ": " + string.Join(", ", rules) : ""));
    }

    // A type's instance fields in InstantEdit.Ui.Timeline, an auto-property's by its property's name, with each field's type as its signature
    // names it (a generic one with its arguments).
    private static Dictionary<string, string> InstanceFields(MetadataReader reader, string typeName)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            if (reader.GetString(type.Name) != typeName || reader.GetString(type.Namespace) != "InstantEdit.Ui.Timeline")
                continue;
            foreach (var fieldHandle in type.GetFields())
            {
                var field = reader.GetFieldDefinition(fieldHandle);
                if ((field.Attributes & System.Reflection.FieldAttributes.Static) != 0)
                    continue;
                var name = reader.GetString(field.Name);
                fields[BackingField().Match(name) is { Success: true } backing ? backing.Groups[1].Value : name] = field.DecodeSignature(new TypeNames(), null);
            }
        }
        return fields;
    }

    // A signature's types by name, for the fields' check: what a field holds, never loaded.
    private sealed class TypeNames : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => reader.GetString(reader.GetTypeDefinition(handle).Name);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => reader.GetString(reader.GetTypeReference(handle).Name);
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[,]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPinnedType(string elementType) => elementType;
        public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments) =>
            $"{genericType}<{string.Join(",", typeArguments)}>";
        public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;
        public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
    }

    // An auto-property's backing field: <Name>k__BackingField.
    [GeneratedRegex("^<([^<>]+)>k__BackingField$")]
    private static partial Regex BackingField();

    // The watched method a MemberRef names, as Type.Method; null for any other.
    private static string? Watched(MetadataReader reader, MemberReferenceHandle handle) =>
        Named(reader, handle) is (ServiceNamespace, var type, var name) && Targets.Any(target => target.Type == type && target.Methods.Contains(name))
            ? $"{type}.{name}"
            : null;

    // A method MemberRef's parent type and its name: a type defined, referenced, or a generic instance of either.
    private static (string Namespace, string Type, string Name)? Named(MetadataReader reader, MemberReferenceHandle handle)
    {
        var reference = reader.GetMemberReference(handle);
        return reference.GetKind() == MemberReferenceKind.Method && TypeOf(reader, reference.Parent) is (var space, var type)
            ? (space, type, reader.GetString(reference.Name))
            : null;
    }

    private static (string Namespace, string Type)? TypeOf(MetadataReader reader, EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
                var definition = reader.GetTypeDefinition((TypeDefinitionHandle)handle);
                return (reader.GetString(definition.Namespace), reader.GetString(definition.Name));
            case HandleKind.TypeReference:
                var reference = reader.GetTypeReference((TypeReferenceHandle)handle);
                return (reader.GetString(reference.Namespace), reader.GetString(reference.Name));
            case HandleKind.TypeSpecification:
                var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                    return null;
                // The class or value type mark, then the generic type itself.
                blob.ReadSignatureTypeCode();
                return TypeOf(reader, blob.ReadTypeHandle());
            default:
                return null;
        }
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
        check(TimelinePreview.FaultText(null) == "Something went wrong.", "playback door: a fault without a text says something went wrong [removal error]");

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
