using System.Runtime.CompilerServices;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>How a Fix clipping layer's Body line is drawn: muted, with a spinner, or in the error colour.</summary>
internal enum ClipLineTone
{
    Muted,
    Busy,
    Error,
}

/// <summary>A Fix clipping layer's Body line: its text, its tone and whether Measure again is offered. No ImGui.</summary>
internal readonly record struct ClipBodyLine(string Text, ClipLineTone Tone, bool Button)
{
    /// <summary>
    /// The line for a layer where the workspace acts on your own character (<paramref name="self"/>, see <see cref="ClipMeasure.OwnBody"/>)
    /// or not, <paramref name="measured"/> or not, while a measure runs (<paramref name="measuring"/>) or after one failed with
    /// <paramref name="problem"/>. A body measured without your face (<paramref name="face"/> false) says so. With no body, no measure
    /// and no problem only the button shows. Elsewhere there is no button: a measured layer (your edit, on a Brio actor) still says
    /// what it was measured with, an unmeasured one that it works on your character only.
    /// </summary>
    public static ClipBodyLine For(bool self, bool measured, bool measuring, string? problem, bool face = true) =>
        !self ? new(measured ? Measured(face) : "Works on your character only.", ClipLineTone.Muted, false)
        : measuring ? new("Measuring your body", ClipLineTone.Busy, false)
        : problem != null ? new(problem, ClipLineTone.Error, true)
        : measured ? new(Measured(face), ClipLineTone.Muted, true)
        : new("", ClipLineTone.Muted, true);

    private static string Measured(bool face) => face ? "Measured with your outfit" : "Measured without your face";
}

/// <summary>
/// The measures of your body running for Fix clipping layers, one per layer key, each off the draw thread, and what the last one for
/// a layer couldn't do. A finished measure becomes the layer's body: amended into the layer's add when that is still the latest step,
/// else as its own undo step; dropped when the layer or its clip is gone as it lands (a layer undone and redone meanwhile takes it).
/// No ImGui or Dalamud, so the regression suite can run it.
/// </summary>
internal sealed class ClipMeasure
{
    /// <summary>The problem shown when your character can't be read, for anything but a measure's own message.</summary>
    public const string Unreadable = "Couldn't read your character.";

    // A measure running for a layer of a clip, and the document its add made (null for Measure again).
    private sealed record Running(string Clip, TimelineDocument? Added, Task<ClipBodyMeasure> Task, CancellationTokenSource Cancel);

    private readonly Dictionary<string, Running> running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> problems = new(StringComparer.Ordinal);
    // Bodies measured without your face, by the body itself, so undo, redo and duplicates keep the line.
    private readonly ConditionalWeakTable<ClipBody, object> faceless = new();

    /// <summary>Runs a measure off the draw thread; tests run it in place.</summary>
    internal Func<Func<Task<ClipBodyMeasure>>, Task<ClipBodyMeasure>> Run = Task.Run;

    /// <summary>Whether a measure runs for the layer <paramref name="layer"/>.</summary>
    public bool Measuring(string layer) => running.ContainsKey(layer);

    /// <summary>What the last measure for <paramref name="layer"/> couldn't do, or null.</summary>
    public string? Problem(string layer) => problems.GetValueOrDefault(layer);

    /// <summary>Whether <paramref name="body"/> was measured without your face.</summary>
    public bool Faceless(ClipBody body) => faceless.TryGetValue(body, out _);

    /// <summary>
    /// Starts <paramref name="measure"/> for the layer <paramref name="layer"/> of the clip <paramref name="clip"/>, with
    /// <paramref name="added"/> the document its add made (null for Measure again). Only on your own character (<paramref name="self"/>,
    /// see <see cref="OwnBody"/>) and with a game to measure in. An add replaces a measure still running for its key (an undone add's,
    /// whose key the new layer took); Measure again does nothing while one runs. True when one started.
    /// </summary>
    public bool Start(bool self, string clip, string layer, TimelineDocument? added, Func<CancellationToken, Task<ClipBodyMeasure>>? measure)
    {
        if (!self || measure == null || added == null && running.ContainsKey(layer))
            return false;
        Forget(layer);
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        running[layer] = new Running(clip, added, Run(() => measure(token)), cancel);
        return true;
    }

    /// <summary>
    /// Every frame: each finished measure lands in <paramref name="editor"/> (see <see cref="ClipMeasure"/>) or says what it couldn't
    /// do. They wait while the document can't change (<paramref name="readOnly"/>) or a drag or field edit runs, so a result isn't
    /// lost or folded into that edit. <paramref name="unexpected"/> gets a failure that isn't a measure's own.
    /// </summary>
    public void Poll(TimelineEditor editor, string? openClip, bool readOnly, Action<Exception>? unexpected = null)
    {
        if (running.Count == 0 || readOnly || editor.Gesture != TimelineGesture.None || editor.History.InGesture)
            return;
        foreach (var (layer, run) in running.Where(pair => pair.Value.Task.IsCompleted).ToArray())
        {
            running.Remove(layer);
            run.Cancel.Dispose();
            if (run.Clip != openClip || run.Task.IsCanceled)
                continue;
            if (run.Task.Exception is { } failed)
            {
                switch (failed.InnerException ?? failed)
                {
                    case OperationCanceledException:
                        break;
                    case IOException e:
                        problems[layer] = e.Message;
                        break;
                    case InvalidOperationException:
                        problems[layer] = Unreadable;
                        break;
                    case var e:
                        problems[layer] = Unreadable;
                        unexpected?.Invoke(e);
                        break;
                }
                continue;
            }
            var measured = run.Task.Result;
            if (Landed(editor.Document, layer, measured.Body) is not { } next)
                continue;
            if (!measured.Face)
                faceless.AddOrUpdate(measured.Body, true);
            if (run.Added != null && Amends(editor.Document, layer, run.Added))
                editor.Amend(next);
            else
                editor.Commit(next);
        }
    }

    /// <summary>Stops the measure for <paramref name="layer"/>, if one runs, and forgets its problem.</summary>
    private void Forget(string layer)
    {
        problems.Remove(layer);
        if (!running.Remove(layer, out var run))
            return;
        run.Cancel.Cancel();
        run.Cancel.Dispose();
    }

    /// <summary>
    /// Whether a measure reads the character the workspace acts on: your own workspace (<paramref name="selfWorkspace"/>) acting on your
    /// character, out of GPose or on your posed character there (<paramref name="actorIndex"/>), not another GPose actor such as a Brio one.
    /// </summary>
    public static bool OwnBody(bool selfWorkspace, ushort? actorIndex) => selfWorkspace && actorIndex is null or AnimationPlayback.GPosePlayerIndex;

    /// <summary>Stops every measure and forgets them and their problems: the clip changed or the window closed.</summary>
    public void Drop()
    {
        foreach (var run in running.Values)
        {
            run.Cancel.Cancel();
            run.Cancel.Dispose();
        }
        running.Clear();
        problems.Clear();
    }

    /// <summary><paramref name="current"/> with <paramref name="body"/> as the Fix clipping layer <paramref name="layerKey"/>'s body, or null when the layer is gone.</summary>
    public static TimelineDocument? Landed(TimelineDocument current, string layerKey, ClipBody body) =>
        MotionEdits.Find(current, layerKey) is { Fix: { Kind: MotionFixKind.Clipping } fix } layer
            ? MotionEdits.Replace(current, layer with { Fix = fix with { Body = body } })
            : null;

    /// <summary>Whether the add that made <paramref name="addedDocument"/> is still the latest step, so the layer's measure folds into it.</summary>
    public static bool Amends(TimelineDocument current, string layerKey, TimelineDocument addedDocument) =>
        ReferenceEquals(current, addedDocument) && MotionEdits.Find(current, layerKey) != null;

    /// <summary>
    /// The frames the layer <paramref name="layerKey"/> changed for its summary line: counted from <paramref name="marks"/> only when they
    /// were found for the current document (<paramref name="current"/>) and hold the layer; null while a search runs or only older
    /// marks show, so no stale count reads.
    /// </summary>
    public static int? SummaryFrames(IReadOnlyDictionary<string, NaturalMarks>? marks, bool current, string layerKey) =>
        current && marks != null && marks.TryGetValue(layerKey, out var found) ? ChangedFrames(found) : null;

    /// <summary>How many frames <paramref name="marks"/> covers, each counted once.</summary>
    public static int ChangedFrames(NaturalMarks marks)
    {
        var (count, next) = (0, int.MinValue);
        foreach (var span in marks.Spans)
        {
            var first = Math.Max(span.First, next);
            if (span.Last >= first)
                count += span.Last - first + 1;
            next = Math.Max(next, span.Last + 1);
        }
        return count;
    }
}
