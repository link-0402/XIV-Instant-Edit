using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Live's display (<see cref="MotionLiveDisplay"/>) through its requests (<see cref="LiveRequests{TEdits}"/>): a build's fault ends Live
/// only when it is the newest request's of the current session (phase 4 Task 11, findings a-e). Ending reads as the rules read it, the
/// display's error set and nothing building ("live: the display failed"). The calls are the display's: Show requests, each update
/// polls the build then starts the next.
/// </summary>
internal static class LiveDisplayFixture
{
    private const long Copy = 6_600_000;

    public static void Run(Action<bool, string> check)
    {
        PutOff(check);
        NotRequestedYet(check);
        NoBuildClears(check);
        EndedSession(check);
        Face(check);
    }

    // The rules' "live: the display failed": an error and no newer build that may clear it.
    private static bool Ends<T>(LiveRequests<T> requests) where T : struct, IEquatable<T> => requests.Error.Length > 0 && !requests.Building;

    // The display's Evaluate: nothing wanted; no copy needed (the clip's own motion); put off by MayBuild; else a build starts.
    private static void Evaluate<T>(LiveRequests<T> requests, bool mayBuild = true, Func<T, bool>? copies = null) where T : struct, IEquatable<T>
    {
        if (!requests.Wanted(out var edits))
            return;
        if (copies != null && !copies(edits))
        {
            requests.NeedsNoBuild(edits);
            return;
        }
        if (mayBuild)
            requests.Started(edits);
    }

    private static LiveRequests<int> Building(int edits)
    {
        var requests = new LiveRequests<int>();
        requests.Begin(new object(), 0, 0);
        requests.Request(edits);
        Evaluate(requests);
        return requests;
    }

    /// <summary>(a) A newer request MayBuild puts off past the replaced copies' budget counts as building.</summary>
    private static void PutOff(Action<bool, string> check)
    {
        var requests = Building(1);
        requests.Request(2);
        requests.Faulted("The layers failed.");
        // Polled at once after the fault, the last build just ended: over the budget, the newer build waits for its interval.
        var may = MotionLiveDisplay.MayBuild(MotionLiveDisplay.ReplacedBudget, Copy, 0);
        Evaluate(requests, may);
        // Nothing runs and nothing waits for a request: only the put-off request counts as building.
        check(!may && !requests.Running && requests.Building && requests.Wanted(out var waiting) && waiting == 2 && !Ends(requests),
            "Live display (a): an older build's fault doesn't end Live while MayBuild puts the newer one off");
        Evaluate(requests);
        check(requests.Running && !Ends(requests), "Live display (a): the newer build starts once its interval has passed");
        requests.Faulted("The newer layers failed.");
        Evaluate(requests);
        requests.Request(2);
        check(Ends(requests) && requests.Error == "The newer layers failed.", "Live display (a): the newest build's own fault still ends Live");

        // Undo then redo while the newer build is put off: the document hands back the failed edits' own array.
        var back = Building(1);
        back.Request(2);
        back.Faulted("The layers failed.");
        Evaluate(back, mayBuild: false);
        back.Request(0);
        back.Request(1);
        Evaluate(back, mayBuild: false);
        check(back.Shown == 0 && !back.Running && Ends(back) && back.Error == "The layers failed.",
            "Live display (a): back on the failed edits, their fault ends Live, and they never count as shown");
    }

    /// <summary>(b) For You, the edit made in the draw before the fault's frame is requested only after the facts are read.</summary>
    private static void NotRequestedYet(Action<bool, string> check)
    {
        var requests = Building(1);
        requests.Faulted("The layers failed.");
        Evaluate(requests);
        check(!Ends(requests), "Live display (b): a fault doesn't end Live before the next request says whether it is still the newest");
        requests.Request(2);
        Evaluate(requests);
        check(requests.Running && !Ends(requests), "Live display (b): an edit requested after the fault builds, the fault dropped");

        var settled = Building(1);
        settled.Faulted("The layers failed.");
        Evaluate(settled);
        settled.Request(1);
        Evaluate(settled);
        check(Ends(settled) && settled.Error == "The layers failed." && !settled.Running,
            "Live display (b): a fault the next request asks for again ends Live, and isn't tried again (cell 23)");
    }

    /// <summary>(c) A newer request that needs no build clears an older build's fault.</summary>
    private static void NoBuildClears(Action<bool, string> check)
    {
        // The failing layer removed while its build runs: what is left needs no copy.
        var requests = Building(1);
        requests.Request(2);
        requests.Faulted("The layers failed.");
        Evaluate(requests, copies: edits => edits != 2);
        check(!Ends(requests) && requests.Error.Length == 0 && requests.Shown == 2,
            "Live display (c): removing the failing layer while its build runs doesn't end Live");

        // The fault lands first and waits for the next request, which has the failing layer removed.
        var held = Building(1);
        held.Faulted("The layers failed.");
        Evaluate(held, copies: edits => edits != 2);
        held.Request(2);
        Evaluate(held, copies: edits => edits != 2);
        check(held.Error.Length == 0 && !Ends(held) && held.Shown == 2 && !held.Running,
            "Live display (c): a fault waiting for the next request is gone when that request needs no build");
    }

    /// <summary>(d) A fault of a build from a session that ended never reaches the next.</summary>
    private static void EndedSession(Action<bool, string> check)
    {
        var requests = Building(1);
        // Stop and Start: the old build runs on past its last cancel check.
        requests.End();
        requests.Begin(new object(), 0, 0);
        requests.Request(1);
        Evaluate(requests);
        check(!requests.Wanted(out _), "Live display (d): the next session's build waits for the running one");
        requests.Faulted("The ended session's layers failed.");
        check(requests.Error.Length == 0 && !Ends(requests), "Live display (d): an ended session's fault doesn't show on the next one");
        Evaluate(requests);
        check(requests.Running, "Live display (d): the next session builds its own once the old build ended");

        var built = Building(1);
        built.End();
        built.Begin(new object(), 0, 0);
        check(!built.Built() && built.Shown == 0, "Live display (d): an ended session's copy is never shown on the next one");
    }

    /// <summary>(e) A face clip's Live layers are the same array while the document is, so a faulting face build isn't retried.</summary>
    private static void Face(Action<bool, string> check)
    {
        var face = TimelineFace.Open(new TimelineDocument(150, 150, null, [], 1), 30, 100, 150) with { Motion = [Layer(30, 90, 45)] };
        var first = PreviewContent.LiveLayers(face);
        check(first == PreviewContent.LiveLayers(face), "Live display (e): an anchored face's Live layers are the same array on every call");
        PreviewContent.LiveLayers(face);
        var before = GC.GetAllocatedBytesForCurrentThread();
        PreviewContent.LiveLayers(face);
        check(GC.GetAllocatedBytesForCurrentThread() == before, "Live display (e): an unchanged face's Live layers allocate nothing");
        var moved = face with { Motion = [Layer(40, 90, 45)] };
        check(PreviewContent.LiveLayers(moved).Single().Start == 10 && PreviewContent.LiveLayers(face).Single().Start == 0 &&
              TimelineFace.ToFace(face.Motion, 20).Single().Start == 10 && PreviewContent.LiveLayers(face).Single().Start == 0,
            "Live display (e): another document or anchor gives its own layers");
        ImmutableArray<MotionLayer> pinned = [new("m2", MotionLayerKind.Pin, "Pin 1", 0, 10, 0, 0, 1, PoseComponents.All, MotionInterpolation.Smooth)];
        static bool Refused(ImmutableArray<MotionLayer> layers)
        {
            try { TimelineFace.ToFace(layers, 30); }
            catch (InvalidDataException) { return true; }
            return false;
        }
        check(Refused(pinned), "Live display (e): a layer a face doesn't take is refused");
        check(Refused(pinned), "Live display (e): the same layers asked again are refused again, not taken from the memo");

        var requests = new LiveRequests<ImmutableArray<MotionLayer>>();
        requests.Begin(new object(), [], []);
        requests.Request(PreviewContent.LiveLayers(face));
        Evaluate(requests);
        requests.Faulted("The face's layers failed.");
        Evaluate(requests);
        requests.Request(PreviewContent.LiveLayers(face));
        Evaluate(requests);
        check(!requests.Running && !requests.Wanted(out _) && Ends(requests),
            "Live display (e): a faulting face build isn't tried again until the face changes, and ends Live");

        // Phase 4 Task 17 (1): the gizmo's drag hold asks Shows, which compares the layers shown with the ones asked by reference. Built from
        // an anchored face's Live layers, the ones shown are what the hold now asks with (LiveLayers again), and never the document's own.
        var shows = new LiveRequests<ImmutableArray<MotionLayer>>();
        shows.Begin(new object(), [], []);
        shows.Request(PreviewContent.LiveLayers(face));
        Evaluate(shows);
        check(shows.Built() && shows.Shown == PreviewContent.LiveLayers(face) && shows.Shown != face.Motion,
            "Live display (e): Live built from an anchored face shows the layers the gizmo's hold asks about, not the document's own [phase 4 Task 17 (1)]");
    }

    private static MotionLayer Layer(int start, int end, int keyFrame) => new("m1", MotionLayerKind.Offset, "Offset 1", start, end, 0, 0, 1,
        PoseComponents.All, MotionInterpolation.Smooth, ["j_f_ago"],
        [new MotionKey(keyFrame, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_f_ago",
            new BoneTransform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, .2f), Vector3.One)))]);
}
