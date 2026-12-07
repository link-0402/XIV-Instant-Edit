namespace InstantEdit.Ui.Timeline;

/// <summary>
/// A face edited over the body's built preview, which plays on under it, without ImGui or Dalamud: when the body's build can be handed over,
/// whether a face opening hands over or stops, when opening an expression sets the body clip aside, whether a clip opening keeps what plays,
/// and the status note (user ruling 2026-11-29).
/// </summary>
internal static class UnderlayRules
{
    /// <summary>The note while a face plays over the body's build: its clip's name and the rest of the sentence.</summary>
    internal const string UnderFace = " plays under this face.";

    /// <summary>The note after Back, while the body's build plays on and no preview of the body runs yet.</summary>
    internal const string PlaysOn = "Your edit is still playing. Click Preview to update it.";

    /// <summary>
    /// Whether the body's build plays and can play on under a face: it is the target (<paramref name="shown"/>), not a face's
    /// (<paramref name="face"/>), its files are kept (<paramref name="bodyBuilt"/>), no build or wait runs (<paramref name="busy"/>), and Live
    /// is off or runs over that build (<paramref name="liveOverBuild"/>) without looks of its own (<paramref name="liveLooks"/>), which come
    /// down with a redraw. Live on the clip's own file has no build to hand over.
    /// </summary>
    internal static bool CanHandOver(bool shown, bool face, bool bodyBuilt, bool busy, bool liveWanted, bool liveOverBuild, bool liveLooks) =>
        shown && !face && bodyBuilt && !busy && (!liveWanted || liveOverBuild) && !liveLooks;

    /// <summary>
    /// A face opens (Edit face, an expression from the loader or Now playing, Back from a face): it hands over, so the body plays on, when the
    /// body's build can be handed over (<paramref name="canHandOver"/>) or a face already plays over it (<paramref name="underlayHeld"/>);
    /// else the preview stops as before.
    /// </summary>
    internal static bool HandsOver(bool canHandOver, bool underlayHeld) => canHandOver || underlayHeld;

    /// <summary>
    /// Edit face with Live on the clip's own file (<paramref name="liveOnOwnFile"/>), which has no build to hand over: the body is built first,
    /// as Preview builds it, and the face opens once that build plays (user ruling 2026-11-30).
    /// </summary>
    internal static bool BuildsFirst(bool canHandOver, bool underlayHeld, bool liveOnOwnFile) => !canHandOver && !underlayHeld && liveOnOwnFile;

    /// <summary>
    /// Whether this actor's play group member is the body under the face rather than the face (user report 2026-11-30): a face
    /// (<paramref name="face"/>) plays in the group (<paramref name="member"/>) over the body's build (<paramref name="underlayHeld"/>). The
    /// group then reads the body's time, length and end, and its seeks move the body with the face, so the actors stay in step.
    /// </summary>
    internal static bool MemberIsBody(bool face, bool member, bool underlayHeld) => face && member && underlayHeld;

    /// <summary>What a face waiting for the body's build does this frame.</summary>
    internal enum FaceWait : byte
    {
        Wait,
        Open,
        Cancel,
    }

    /// <summary>
    /// A face waiting for the body's build (<see cref="BuildsFirst"/>): it opens once the build can be handed over, waits while the build runs or
    /// Live is coming back over it (<paramref name="building"/>), else is let go: the build failed or was stopped, and its note says why.
    /// </summary>
    internal static FaceWait Waits(bool canHandOver, bool building) => canHandOver ? FaceWait.Open : building ? FaceWait.Wait : FaceWait.Cancel;

    /// <summary>
    /// Whether opening <paramref name="opensExpression"/> sets the open clip aside as Edit face does, Back returning to it with its edits, instead
    /// of asking to lose them: a body clip is open (<paramref name="bodyOpen"/>), or a face is open over one set aside already
    /// (<paramref name="parked"/>) and has no unsaved edits of its own (<paramref name="faceDirty"/>).
    /// </summary>
    internal static bool Parks(bool bodyOpen, bool parked, bool faceDirty, bool opensExpression) =>
        opensExpression && (bodyOpen && !parked || parked && !faceDirty);

    /// <summary>
    /// Whether a clip opening keeps what plays (the mod alone comes down) rather than stopping it: the playback plays
    /// (<paramref name="active"/>) what the Timeline no longer drives (<paramref name="untargeted"/>), with no Live and no build, and no preview
    /// mod up (<paramref name="previewActive"/>), or a body handed over to a face (<paramref name="underlayHeld"/>), whose mod is still coming down.
    /// </summary>
    internal static bool KeepsPlaying(bool active, bool untargeted, bool live, bool building, bool previewActive, bool underlayHeld) =>
        active && untargeted && !live && !building && (!previewActive || underlayHeld);

    /// <summary>
    /// The status note for the body's build under a face (<paramref name="name"/>, null for none): while a face is open
    /// (<paramref name="faceOpen"/>), that it plays under it; on the body after Back, while no preview of its own is shown or being built
    /// (<paramref name="shown"/>, <paramref name="building"/>), that it plays on; else none.
    /// </summary>
    internal static string? Note(string? name, bool faceOpen, bool shown, bool building) =>
        name == null ? null : faceOpen ? name + UnderFace : !shown && !building ? PlaysOn : null;
}
