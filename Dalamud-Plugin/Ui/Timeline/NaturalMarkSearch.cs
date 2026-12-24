using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The frames each Natural joints and Fix clipping layer changed (<see cref="NaturalJoints.Apply"/>, <see cref="ClipFix.Apply"/>), for the
/// marks on its bar: the layers applied to a copy of the output motion on a task, as <see cref="MarkerSearch"/> searches the key markers;
/// a Fix clipping pass worked out here is kept for Live and the draw thread to replay. A search runs once per decode, cuts,
/// length and layer list, never during a gesture; a newer key cancels an older search, and the last marks found stay to show.
/// </summary>
internal sealed class NaturalMarkSearch
{
    private static readonly ImmutableDictionary<string, NaturalMarks> NoMarks = ImmutableDictionary<string, NaturalMarks>.Empty;

    // Guards the fields below: the draw thread asks for marks while a task publishes them.
    private readonly object gate = new();
    private string? building;
    private CancellationTokenSource? cancel;
    private (string Key, string Decode, ImmutableDictionary<string, NaturalMarks> Marks)? finished;
    private string? failedKey;

    /// <summary>Runs a search off the draw thread; tests run it in place.</summary>
    internal Func<Action, Task> Start = Task.Run;

    /// <summary>The last marks a search finished for <paramref name="decodeKey"/>, whatever the document; null before the first.</summary>
    public ImmutableDictionary<string, NaturalMarks>? Last(string decodeKey)
    {
        lock (gate)
            return finished is { } done && done.Decode == decodeKey ? done.Marks : null;
    }

    /// <summary>
    /// Each Natural joints and Fix clipping layer's marks by its key, when found for exactly <paramref name="doc"/>'s cuts, length and layers on
    /// <paramref name="output"/>; empty without such a layer. Null while they are searched, during a <paramref name="gesture"/>, or when the
    /// search for this key failed. <paramref name="links"/> are the partner tracks; they count only with a Fix clipping layer that follows one.
    /// </summary>
    public ImmutableDictionary<string, NaturalMarks>? Find(string decodeKey, MotionClip output, TimelineDocument doc, bool gesture, MotionLinkSet? links = null)
    {
        if (!doc.Motion.Any(layer => layer.Fix?.Kind is MotionFixKind.NaturalJoints or MotionFixKind.Clipping))
            return NoMarks;
        if (!doc.Motion.Any(ClipPartners.FollowsPartner))
            links = null;
        var key = KeyOf(decodeKey, doc, links);
        CancellationToken token;
        lock (gate)
        {
            if (finished is { } done && done.Key == key)
                return done.Marks;
            if (failedKey == key || building == key)
                return null;
            cancel?.Cancel();
            (cancel, building) = (null, null);
            if (gesture)
                return null;
            cancel = new CancellationTokenSource();
            building = key;
            token = cancel.Token;
        }
        var layers = doc.Motion;
        Start(() => Build(key, decodeKey, output, layers, links, token));
        lock (gate)
            return finished is { } now && now.Key == key ? now.Marks : null;
    }

    /// <summary>What marks are found for: the decode, by reference the cuts, each layer (every edit replaces them) and the partner tracks, and the length.</summary>
    private static string KeyOf(string decodeKey, TimelineDocument doc, MotionLinkSet? links) =>
        $"{decodeKey}|{RuntimeHelpers.GetHashCode(doc.Cuts)}|{doc.Length}|{string.Join(",", doc.Motion.Select(RuntimeHelpers.GetHashCode))}" +
        (links == null ? "" : $"|{RuntimeHelpers.GetHashCode(links)}");

    private void Build(string key, string decodeKey, MotionClip output, ImmutableArray<MotionLayer> layers, MotionLinkSet? links, CancellationToken token)
    {
        var marks = ImmutableDictionary.CreateBuilder<string, NaturalMarks>(StringComparer.Ordinal);
        try
        {
            // Without partner tracks, link layers are left out, as everywhere a partner is missing.
            MotionEvaluator.Apply(output.Clone(), layers, token, links, searchMarkers: false, naturalMarks: (layer, found) => marks[layer] = found);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        // Nothing is logged from this thread: the key is failed and the bar shows no marks for it.
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            lock (gate)
                if (!token.IsCancellationRequested && building == key)
                    (failedKey, cancel, building) = (key, null, null);
            return;
        }
        lock (gate)
        {
            if (token.IsCancellationRequested || building != key)
                return;
            finished = (key, decodeKey, marks.ToImmutable());
            (cancel, building) = (null, null);
        }
    }
}

/// <summary>The open clip's Natural joints marks for the timeline (see <see cref="NaturalMarkSearch"/>). Runs on the draw thread.</summary>
internal sealed class NaturalMarkers(TimelineSession session, MotionDecode decode)
{
    private readonly NaturalMarkSearch search = new();

    /// <summary>
    /// The marks to draw for <paramref name="current"/>'s layers: the ones found for it, else the last found for this decode; null before
    /// the motion is decoded. <c>Current</c> says they were found for this document.
    /// </summary>
    public (ImmutableDictionary<string, NaturalMarks>? Marks, bool Current) For(TimelineEditor current, AnimationTimelineSource source)
    {
        var doc = current.Document;
        if (!doc.HasClip || source.Standalone || session.Animations == null || decode.DecodedPose(source) is not { } decoded)
            return (null, false);
        var gesture = current.Gesture != TimelineGesture.None || current.History.InGesture;
        var decodeKey = decode.DecodedKey ?? "";
        var found = search.Find(decodeKey, decode.OutputMotion(current, decoded), doc, gesture, session.Links);
        return (found ?? search.Last(decodeKey), found != null);
    }
}
