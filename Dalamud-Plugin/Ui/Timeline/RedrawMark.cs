namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The redraw a preview owes once it ends: its build or a look update redrew the character to load the preview's files, so the stop that
/// removes the mod redraws it again for its own. Written from the build's worker and the framework thread, each write one atomic exchange
/// (a full fence), so a stop that comes after the build's epoch read always finds the mark (review F5).
/// </summary>
internal sealed class RedrawMark
{
    private int owed;

    /// <summary>A redraw is owed now (the facts' Redrawn).</summary>
    public bool Owed => Volatile.Read(ref owed) != 0;

    /// <summary>The redraw is owed from now on; true when it was owed already (an earlier preview's, still shown).</summary>
    public bool Owe() => Interlocked.Exchange(ref owed, 1) != 0;

    /// <summary>Clears the mark: true when a redraw was owed, which the caller then makes (or drops, for an actor that is gone).</summary>
    public bool Take() => Interlocked.Exchange(ref owed, 0) != 0;

    /// <summary>
    /// The build's job once its mod is up, on the job's worker: whether it goes on to its redraw. The redraw is owed before
    /// <paramref name="current"/> reads whether its epoch is still the preview's: a stop writes the epoch before it takes the mark, so either
    /// the stop finds the mark or the job finds the new epoch. Stopped or replaced, the job takes back the mark it set (a stop that came before
    /// it found none and redrew nothing; the job hasn't redrawn either, so none is owed) and its mod comes down again (<paramref name="takeDown"/>),
    /// as before F5: a stop during a build makes no redraw of its own. A mark owed already (an earlier preview shown while this one builds) is
    /// left for the stop, which still owes that preview's redraw.
    /// </summary>
    public async Task<bool> BuildGoesOn(Func<bool> current, Func<Task> takeDown)
    {
        var already = Owe();
        if (current())
            return true;
        if (!already)
            Take();
        await takeDown();
        return false;
    }

    /// <summary>
    /// A look reload's job once its files are in the mod, on the job's worker: whether it goes on to its redraw, as <paramref name="before"/>
    /// reads it on the framework thread (the rules' BeforeReload) with whether someone else holds the mod then. Its ShowMod and a stop's
    /// StopMod reach the preview mod's gate each from a task of its own, so the stop's may come first, and a stop that found no mod up yet
    /// removed nothing: stopped or replaced, the job takes its own mod down unless someone else holds it then (phase 4 Task 8). The takedown
    /// (<paramref name="takeDown"/>) is the conditional stop, decided under the gate: it removes the mod only while it still shows the reload's
    /// revision, so a build's files shown since stay (review F2), and says whether it removed it. Then the character is redrawn
    /// (<paramref name="redraw"/>): a stop's redraw, which doesn't wait for the gate, may have loaded the late files (review F1). That redraw
    /// shows only in this race; a takedown that removed nothing redraws nothing.
    /// </summary>
    public static async Task<bool> ReloadGoesOn(Func<Task<(bool GoesOn, bool Owned)>> before, Func<Task<bool>> takeDown, Func<Task> redraw)
    {
        var (goesOn, owned) = await before();
        if (goesOn)
            return true;
        if (!owned && await takeDown())
            await redraw();
        return false;
    }
}
