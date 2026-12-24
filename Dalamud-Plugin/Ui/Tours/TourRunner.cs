namespace InstantEdit.Ui.Tours;

/// <summary>
/// Runs one tour at a time: which step shows, when it goes on, and the tours finished. Dalamud-free; the overlay ticks
/// it once a frame, after the windows marked their controls.
/// </summary>
internal sealed class TourRunner
{
    /// <summary> Frames a step's target may be missing before its fallback shows. </summary>
    public const int MissingTargetFrames = 30;

    /// <summary> Frames a gate shows its met line before it goes on. </summary>
    public const int GateHoldFrames = 45;

    /// <summary> Milliseconds a step's window may stay closed before the tour pauses. </summary>
    public const long PauseAfterMs = 2000;

    private readonly Func<IList<string>> _completed;
    private readonly Action _save;
    private readonly Func<long> _clock;
    private readonly Action? _paused;
    private readonly Action<TourDefinition>? _ended;
    private Func<bool>? _check;
    private int _missing;
    private int _metFrames = -1;
    private bool _entered;
    // When the step's window was found closed, while it stays closed.
    private long? _closedSince;

    /// <param name="completed"> The finished tours' keys, read when a tour finishes. </param>
    /// <param name="save"> Saves them. </param>
    /// <param name="clock"> Milliseconds for the pause rule; the system's tick count when null. </param>
    /// <param name="paused"> Runs when a tour pauses. </param>
    /// <param name="ended"> Runs when a tour finishes or is closed; not when it pauses or another tour takes its place. </param>
    public TourRunner(Func<IList<string>> completed, Action save, Func<long>? clock = null, Action? paused = null, Action<TourDefinition>? ended = null)
    {
        _completed = completed;
        _save = save;
        _clock = clock ?? (() => Environment.TickCount64);
        _paused = paused;
        _ended = ended;
    }

    /// <summary> The tour that paused when its window closed, and the step it goes on from; kept for this session only. </summary>
    public (string Key, int Index)? Paused { get; private set; }

    public TourDefinition? Tour { get; private set; }

    public int Index { get; private set; }

    public TourStep? Step => Tour is { } tour ? tour.Steps[Index].Shows?.Invoke() ?? tour.Steps[Index] : null;

    public bool Running => Tour is not null;

    /// <summary> The step's target has been missing long enough to show its fallback. </summary>
    public bool ShowFallback => _missing >= MissingTargetFrames;

    /// <summary> The gate's check passed; it goes on after <see cref="GateHoldFrames"/>. </summary>
    public bool GateMet => _metFrames >= 0;

    /// <summary> A user's step is done and waits for Next: it was so before the user did anything, or it is one to <see cref="TourStep.Linger"/> on. </summary>
    public bool Passed { get; private set; }

    /// <summary> The step's "n of N", extra steps left out. </summary>
    public int Number { get; private set; }
    public int Count { get; private set; }

    /// <summary> Starts <paramref name="tour"/> at its first step, ending any other. </summary>
    public void Start(TourDefinition tour) => StartAt(tour, 0, fresh: true);

    /// <summary>
    /// Goes on with the paused <paramref name="tour"/> from the step it paused on, or the one its <see cref="TourDefinition.ResumeAt"/>
    /// picks; starts it anew when it isn't the paused one.
    /// </summary>
    public void Resume(TourDefinition tour)
    {
        if (Paused is not { } paused || paused.Key != tour.Key)
        {
            Start(tour);
            return;
        }
        var index = tour.ResumeAt?.Invoke(paused.Index) ?? paused.Index;
        StartAt(tour, Math.Clamp(index, 0, Math.Max(0, tour.Steps.Count - 1)), fresh: false);
    }

    private void StartAt(TourDefinition tour, int index, bool fresh)
    {
        Stop();
        Paused = null;
        if (tour.Steps.Count == 0)
            return;
        Tour = tour;
        Count = tour.Steps.Count(step => !step.Extra);
        // Before the first step's SkipIf and Arm read what the tour keeps.
        if (fresh)
            tour.Started?.Invoke();
        Enter(index);
    }

    /// <summary> Ends the tour without finishing it: the user closed it. </summary>
    public void End()
    {
        if (Tour is not { } tour)
            return;
        Stop();
        _ended?.Invoke(tour);
    }

    private void Stop()
    {
        Tour = null;
        Index = 0;
        _check = null;
        _missing = 0;
        _metFrames = -1;
        _closedSince = null;
        Passed = false;
    }

    /// <summary> The Next button: goes on from a Next step or a <see cref="Passed"/> one, finishing the tour after its last. </summary>
    public void Next()
    {
        if (Passed || Step is { Kind: TourStepKind.Next })
            Advance();
    }

    /// <summary> Skips the step, whatever its kind, unless it can't be skipped. </summary>
    public void Skip()
    {
        if (Step is not { Skippable: true })
            return;
        Advance();
    }

    /// <summary> Every step after this one would be skipped now: going on finishes the tour. </summary>
    public bool IsLast
    {
        get
        {
            if (Tour is not { } tour)
                return false;
            for (var index = Index + 1; index < tour.Steps.Count; index++)
                if (tour.Steps[index].SkipIf?.Invoke() != true)
                    return false;
            return true;
        }
    }

    /// <summary> There is a Next step to go back to. </summary>
    public bool CanBack => BackIndex() >= 0;

    /// <summary>
    /// Goes back to the last Next step before this one, over the steps done by the user (their checks may pass at once) and
    /// those skipped now. Going forward again enters and arms each of them anew.
    /// </summary>
    public void Back()
    {
        if (BackIndex() is var index and >= 0)
            Enter(index);
    }

    private int BackIndex()
    {
        if (Tour is not { } tour)
            return -1;
        for (var index = Index - 1; index >= 0; index--)
            if (tour.Steps[index] is { Kind: TourStepKind.Next } step && step.SkipIf?.Invoke() != true)
                return index;
        return -1;
    }

    /// <summary>
    /// Once a frame: passes skipped steps by, pauses the tour once the step's window has stayed closed, counts a missing target,
    /// and goes on once the step's check passes.
    /// </summary>
    /// <param name="seen"> Whether a target id was drawn this frame. </param>
    /// <param name="held"> A mouse button is down: a drag still runs, so the user's step isn't over yet. </param>
    public void Tick(Func<string, bool> seen, bool held = false)
    {
        if (Step is not { } step)
            return;
        if (step.SkipIf?.Invoke() == true)
        {
            Advance();
            return;
        }
        if (step.Window?.Invoke() == false)
        {
            var now = _clock();
            _closedSince ??= now;
            if (now - _closedSince >= PauseAfterMs)
            {
                Pause();
                return;
            }
        }
        else
            _closedSince = null;
        _missing = step.Target is null || seen(step.Target) ? 0 : _missing + 1;
        if (_missing == MissingTargetFrames)
            Recover(step);
        if (held && !step.InPopup && step.Kind is (TourStepKind.YourTurn or TourStepKind.Pointer))
            return;
        var first = _entered;
        _entered = false;
        switch (step.Kind)
        {
            case TourStepKind.Gate:
                if (_metFrames >= 0)
                {
                    if (++_metFrames >= GateHoldFrames)
                        Advance();
                }
                else if (_check?.Invoke() == true)
                {
                    // A gate already open on entry is passed through.
                    if (first)
                        Advance();
                    else
                        _metFrames = 0;
                }
                break;
            case TourStepKind.YourTurn:
            case TourStepKind.Pointer:
                if (Passed || _check?.Invoke() != true)
                    break;
                // Over a menu the bubble has no buttons, so there it always goes on.
                if ((first || step.Linger) && !step.InPopup)
                    Passed = true;
                else
                    Advance();
                break;
        }
    }

    private void Advance()
    {
        if (Tour is not { } tour)
            return;
        if (Index + 1 >= tour.Steps.Count)
            Finish(tour);
        else
            Enter(Index + 1);
    }

    private void Enter(int index)
    {
        var tour = Tour!;
        while (index < tour.Steps.Count && tour.Steps[index].SkipIf?.Invoke() == true)
            index++;
        if (index >= tour.Steps.Count)
        {
            Finish(tour);
            return;
        }
        Index = index;
        _missing = 0;
        _metFrames = -1;
        _closedSince = null;
        _entered = true;
        Passed = false;
        var counted = 0;
        for (var i = 0; i < index; i++)
            if (!tour.Steps[i].Extra)
                counted++;
        Number = Math.Min(Count, counted + 1);
        var step = tour.Steps[index];
        step.Prepare?.Invoke();
        _check = step.Arm?.Invoke();
    }

    /// <summary>
    /// Once each time the step's target goes missing: its Prepare again (a tab switched away, a filter changed), unless its window
    /// is closed, which pauses the tour instead; then what its lost entry shows to point at.
    /// </summary>
    private static void Recover(TourStep step)
    {
        if (step.Window?.Invoke() != false)
            step.Prepare?.Invoke();
        step.Lost?.Invoke()?.Show?.Invoke();
    }

    /// <summary> Stops the tour, keeping where it was for <see cref="Resume"/>. </summary>
    private void Pause()
    {
        var paused = (Tour!.Key, Index);
        Stop();
        Paused = paused;
        _paused?.Invoke();
    }

    private void Finish(TourDefinition tour)
    {
        Stop();
        var completed = _completed();
        if (!completed.Contains(tour.Key))
        {
            completed.Add(tour.Key);
            _save();
        }
        _ended?.Invoke(tour);
    }
}
