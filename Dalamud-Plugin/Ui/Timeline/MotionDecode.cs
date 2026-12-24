using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The open clip's motion, decoded on its source skeleton once per file on a task: what Live shows
/// the layers over, what the bone editor, the clip band and the cut panels measure, and the line each
/// of them shows while it is read or why it failed.
/// </summary>
internal sealed class MotionDecode(TimelineSession session)
{
    private Task<(MotionClip Clip, HashSet<string> Moved)>? task;
    private CancellationTokenSource? cancel;
    private volatile string status = "Reading the motion";
    // Why the last read of this version of the clip failed; it is not read again until Live asks or the clip changes.
    private string? failedKey;
    // The decoded motion as the document last cut or stretched it (see OutputMotion), and what its natural blends came out as.
    private (MotionClip Decoded, MotionCuts? Cuts, int Length, TransitionGuides? Guides, MotionClip Output, List<TransitionResult> Blends)? outputMotion;
    // The game's transitions the decoded motion's natural blends follow, read once one needs them (see GuidesFor).
    private Task<TransitionGuides?>? guides;
    // When to read them again after that failed.
    private long guidesAgain;
    // A face's output motion held until its face event (see OutputMotion), for the output it was made from.
    private (MotionClip Output, int Anchor, MotionClip Delayed)? delayedMotion;

    /// <summary>The decoded motion; null until read.</summary>
    public MotionClip? Decoded { get; private set; }

    /// <summary>The bones the decoded motion takes off their rest pose (<see cref="AnimationBones.Moved"/>); null until read.</summary>
    public IReadOnlySet<string>? Moved { get; private set; }

    /// <summary>The <see cref="KeyOf"/> of the motion decoded or being decoded.</summary>
    public string? DecodedKey { get; private set; }

    /// <summary>How far the read is.</summary>
    public string Status => status;

    /// <summary>Why the last read failed.</summary>
    public string? Error { get; private set; }

    /// <summary>A read is running.</summary>
    public bool Reading => task != null;

    /// <summary>
    /// Identifies a decode: the clip, its file version, the skeleton it is read on, then the motion layers apply to and the
    /// rebuild's skeleton. An expression's are its face's (<see cref="AnimationTimelineSource.MotionTarget"/>).
    /// </summary>
    public static string KeyOf(AnimationTimelineSource loaded)
    {
        var motion = loaded.MotionTarget;
        return $"{TimelineSession.ClipKey(loaded)}|{motion.Resource.Hash}|{motion.Clip.BindingFingerprint}|{motion.Clip.Resolution?.Selected?.Skeleton.Fingerprint}|" +
               $"{motion.BaseHash}~{loaded.Rebuild?.Target.Skeleton.Fingerprint}";
    }

    /// <summary>
    /// A <see cref="KeyOf"/> without its last part, the motion layers apply to and the rebuild's skeleton: the same clip
    /// played on the same skeleton, so Live reads it again and starts again on it.
    /// </summary>
    public static string ClipPart(string key) => key[..key.LastIndexOf('|')];

    /// <summary>Whether the last read failed for <paramref name="loaded"/> as it is now.</summary>
    public bool FailedFor(AnimationTimelineSource loaded) => Error != null && failedKey == KeyOf(session.Fresh(loaded));

    /// <summary>Starts decoding the clip's motion unless this version of it is decoded or being decoded, or its skeleton is still being matched.</summary>
    public void Ensure(AnimationTimelineSource loaded)
    {
        // A clip whose skeleton is still being matched can't be read yet (back in GPose it is matched again for a moment).
        if (session.Animations is not { } service || loaded.Clip.Resolution is { State: SkeletonResolutionState.Searching })
            return;
        var key = KeyOf(loaded);
        if (key == DecodedKey && (Decoded != null || task != null) || key == failedKey)
            return;
        Forget();
        DecodedKey = key;
        status = "Reading the motion";
        cancel = new CancellationTokenSource();
        var token = cancel.Token;
        task = Task.Run(async () =>
        {
            var clip = await service.DecodeMotionAsync(loaded, message => status = message, token).ConfigureAwait(false);
            return (clip, AnimationBones.Moved(clip));
        }, token);
    }

    /// <summary>Lets a clip whose last read failed be read again.</summary>
    public void ReadAgain()
    {
        failedKey = null;
        Error = null;
    }

    /// <summary>Every frame: takes a finished read. True when it failed just now.</summary>
    public bool Poll()
    {
        if (task is not { IsCompleted: true } done)
            return false;
        task = null;
        if (done.IsCanceled)
            return false;
        if (done.IsFaulted)
        {
            // Remembered so the panels that need the motion say why instead of reading it again every frame.
            failedKey = DecodedKey;
            Error = TimelineSession.ErrorText(done.Exception);
            DecodedKey = null;
            return true;
        }
        (Decoded, Moved) = done.Result;
        return false;
    }

    /// <summary>Drops the decoded motion and any decode still running, when the window closes or the clip goes.</summary>
    public void Forget()
    {
        cancel?.Cancel();
        cancel?.Dispose();
        cancel = null;
        task = null;
        guides = null;
        guidesAgain = 0;
        Decoded = null;
        Moved = null;
        DecodedKey = null;
        failedKey = null;
        Error = null;
    }

    /// <summary>The decoded motion when it is this clip's current one; null while it is read, which this starts.</summary>
    public MotionClip? DecodedPose(AnimationTimelineSource loaded)
    {
        var fresh = session.Fresh(loaded);
        if (Decoded != null && DecodedKey == KeyOf(fresh))
            return Decoded;
        Ensure(fresh);
        return null;
    }

    /// <summary>The game's transitions are being read.</summary>
    public bool ReadingGuides => guides is { IsCompleted: false };

    /// <summary>The game's transitions for the natural blends of <paramref name="cuts"/> on the decoded motion; null without one and while they are read, which this starts.</summary>
    public TransitionGuides? GuidesFor(MotionCuts? cuts)
    {
        if (cuts is not { BlendsNaturally: true })
            return null;
        if (guides is { IsCompleted: true, IsCompletedSuccessfully: false } failed)
        {
            // Seen here, so it isn't reported as an error nobody looked at.
            _ = failed.Exception;
            guides = null;
            guidesAgain = Environment.TickCount64 + 10_000;
        }
        if (guides == null && Environment.TickCount64 >= guidesAgain && Decoded is { } decoded && cancel is { } running && session is { Animations: { } service, Source: { } source })
        {
            var loaded = session.Fresh(source).MotionTarget;
            var race = loaded.Rebuild?.Model ?? AnimationBakeRules.SourceModel(loaded.MotionClip);
            var token = running.Token;
            guides = Task.Run(() => service.TransitionGuidesAsync(race, decoded.Skeleton, loaded.Capture, token));
        }
        return guides is { IsCompletedSuccessfully: true } done ? done.Result : null;
    }

    /// <summary>What the natural blend part <paramref name="part"/> came out as when the motion was last cut; null for another part.</summary>
    public TransitionResult? Transition(TimelineEditor current, MotionClip clip, int part)
    {
        OutputMotion(current, clip);
        return outputMotion?.Blends.FirstOrDefault(blend => blend.Part == part);
    }

    /// <summary>
    /// <paramref name="clip"/> as the document's cuts and length play it, as Live and a save cut it before the
    /// bone layers; the clip itself when neither changes it. During a drag or a field edit the last cut stands until it ends. A face
    /// plays at its own length, not the canvas's, held at its first frame until its face event (<see cref="TimelineFace.Delayed"/>).
    /// </summary>
    public MotionClip OutputMotion(TimelineEditor current, MotionClip clip)
    {
        // A prop's view has neither cuts nor a length of its own: asked with its editor, the motion would come back uncut without a word.
        var face = PropMotions.RequireWhole(current.Document).Face;
        var output = Stretched(current, clip, face != null ? current.Document with { Face = null, Length = face.Frames, SourceLength = face.SourceFrames }
            : current.Document);
        if (face is not { Anchor: > 0 })
            return output;
        if (delayedMotion is { } cached && ReferenceEquals(cached.Output, output) && cached.Anchor == face.Anchor)
            return cached.Delayed;
        try
        {
            var delayed = TimelineFace.Delayed(output, face.Anchor);
            delayedMotion = (output, face.Anchor, delayed);
            return delayed;
        }
        catch (InvalidDataException)
        {
            return output;
        }
    }

    private MotionClip Stretched(TimelineEditor current, MotionClip clip, TimelineDocument doc)
    {
        // A held or typed number holds history open without a pointer gesture: solving a natural blend for each step would stutter.
        var gesture = current.Gesture != TimelineGesture.None || current.History.InGesture;
        if (!doc.Cut && !doc.Stretched)
        {
            // The clip as it is counts as the last cut, so a drag or field edit from here doesn't show an older one.
            if (!gesture && !ReferenceEquals(outputMotion?.Output, clip))
                outputMotion = (clip, doc.Cuts, doc.Length, null, clip, []);
            return clip;
        }
        var follows = GuidesFor(doc.Cuts);
        if (outputMotion is { } cached && ReferenceEquals(cached.Decoded, clip) &&
            (ReferenceEquals(cached.Cuts, doc.Cuts) && cached.Length == doc.Length && ReferenceEquals(cached.Guides, follows) || gesture))
            return cached.Output;
        try
        {
            var whole = (int)TimelineDocument.Frames(clip.Duration);
            var blends = new List<TransitionResult>();
            var output = MotionCutter.Apply(clip, doc.Cuts ?? MotionCuts.WholeOf(whole), doc.Length, guides: follows, results: blends);
            outputMotion = (clip, doc.Cuts, doc.Length, follows, output, blends);
            return output;
        }
        catch (InvalidDataException)
        {
            return clip;
        }
    }

    /// <summary> In place of what needs the clip's motion: the reading's progress, or why it failed. </summary>
    public void DrawWait()
    {
        if (Error is { } error)
        {
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(Theme.Warning, "Couldn't read the motion: " + error);
            return;
        }
        Lu.Spinner();
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, status);
    }

    /// <summary>While the motion is read, how far along; why it failed when it did.</summary>
    public void DrawNote()
    {
        if (session.Source is { } loaded && FailedFor(loaded))
            ImGui.TextColored(Theme.Warning, "Couldn't read the motion: " + Error);
        else
            ImGui.TextColored(Theme.Muted, status);
    }
}
