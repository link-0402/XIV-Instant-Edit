using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>An impact layer's body line: its text, its tone and whether Read again is offered. No ImGui.</summary>
internal readonly record struct ImpactBodyLine(string Text, ClipLineTone Tone, bool Button)
{
    /// <summary>
    /// The line for a layer on your own workspace (<paramref name="self"/>) or <paramref name="name"/>'s, while a read runs
    /// (<paramref name="reading"/>), after one failed with <paramref name="problem"/>, or with the body it holds: not read yet, read with
    /// no area's skin on it, or read. Every line but the reading one offers Read again.
    /// </summary>
    public static ImpactBodyLine For(bool self, string name, bool reading, string? problem, ImpactBody? body)
    {
        var whose = self ? "your" : name + "'s";
        return reading ? new($"Reading {whose} body", ClipLineTone.Busy, false)
            : problem != null ? new(problem, ClipLineTone.Error, true)
            : body == null ? new("The body isn't read yet.", ClipLineTone.Error, true)
            : body.Patches.IsEmpty ? new("No breast or butt skin on the body.", ClipLineTone.Error, true)
            : new($"Read from {whose} body.", ClipLineTone.Muted, true);
    }
}

/// <summary>
/// The reads of the workspace's actor's skin running for its impact layers, one per layer key, each off the draw thread, and what the
/// last one for a layer couldn't do. A finished read becomes the layer's body (<see cref="MotionImpact.Body"/>): amended into the
/// layer's add when that is still the latest step, else as its own undo step; dropped when the layer or its clip is gone as it lands.
/// As <see cref="ClipMeasure"/> does for Fix clipping. No ImGui or Dalamud, so the regression suite can run it.
/// </summary>
internal sealed class ImpactMeasure
{
    /// <summary>The problem shown when the body can't be read, for anything but a read's own message.</summary>
    public const string Unreadable = "Couldn't read the body.";

    // A read running for a layer of a clip, and the document its add made (null for Read again).
    private sealed record Running(string Clip, TimelineDocument? Added, Task<ImpactBody> Task, CancellationTokenSource Cancel);

    private readonly Dictionary<string, Running> running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> problems = new(StringComparer.Ordinal);

    /// <summary>Runs a read off the draw thread; tests run it in place.</summary>
    internal Func<Func<Task<ImpactBody>>, Task<ImpactBody>> Run = Task.Run;

    /// <summary>Whether a read runs for the layer <paramref name="layer"/>.</summary>
    public bool Reading(string layer) => running.ContainsKey(layer);

    /// <summary>What the last read for <paramref name="layer"/> couldn't do, or null.</summary>
    public string? Problem(string layer) => problems.GetValueOrDefault(layer);

    /// <summary>
    /// Starts <paramref name="read"/> for the layer <paramref name="layer"/> of the clip <paramref name="clip"/>, with <paramref name="added"/>
    /// the document its add made (null for Read again). An add replaces a read still running for its key; Read again does nothing while
    /// one runs. True when one started; false without a read (no game, actor or skeleton).
    /// </summary>
    public bool Start(string clip, string layer, TimelineDocument? added, Func<CancellationToken, Task<ImpactBody>>? read)
    {
        if (read == null || added == null && running.ContainsKey(layer))
            return false;
        Forget(layer);
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        running[layer] = new Running(clip, added, Run(() => read(token)), cancel);
        return true;
    }

    /// <summary>
    /// Every frame: each finished read lands in <paramref name="editor"/> (see <see cref="ImpactMeasure"/>) or says what it couldn't do.
    /// They wait while the document can't change (<paramref name="readOnly"/>) or a drag or field edit runs. <paramref name="unexpected"/>
    /// gets a failure that isn't a read's own.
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
            if (Landed(editor.Document, layer, run.Task.Result) is not { } next)
                continue;
            if (run.Added != null && ClipMeasure.Amends(editor.Document, layer, run.Added))
                editor.Amend(next);
            else
                editor.Commit(next);
        }
    }

    /// <summary><paramref name="current"/> with <paramref name="body"/> as the impact layer <paramref name="layerKey"/>'s body, or null when the layer is gone.</summary>
    public static TimelineDocument? Landed(TimelineDocument current, string layerKey, ImpactBody body) =>
        MotionEdits.Find(current, layerKey) is { Kind: MotionLayerKind.Impact, Impact: { } impact } layer
            ? MotionEdits.Replace(current, layer with { Impact = impact with { Body = body } })
            : null;

    /// <summary>Stops every read and forgets them and their problems: the clip changed or the window closed.</summary>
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

    private void Forget(string layer)
    {
        problems.Remove(layer);
        if (!running.Remove(layer, out var run))
            return;
        run.Cancel.Cancel();
        run.Cancel.Dispose();
    }
}
