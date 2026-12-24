using System.Collections.Immutable;
using System.Numerics;

namespace InstantEdit.Services.Actors;

/// <summary>Where a spawned partner is: waiting to draw, drawn and waiting for its draw object, or done with its links.</summary>
internal enum PartnerStage : byte
{
    Waiting,
    Drawn,
    Ready,
}

/// <summary>
/// A spawned partner as the UI shows it: the name it spawned with, its stage and each link that didn't apply. Spawn numbers
/// the spawns from 1, so a respawn of the preset is told apart even on the same object index.
/// </summary>
internal sealed record PartnerView(Guid PresetId, string Name, ushort ObjectIndex, PartnerStage Stage, ImmutableArray<string> Problems, Guid? TemporaryProfile,
    int Spawn);

/// <summary>
/// Spawns partners from presets and despawns them, a few steps each frame on the framework thread. Each spawn records what
/// it changed (the collection assignment, the look, the temporary profile) the moment it applies, and the despawn undoes
/// only that.
/// </summary>
internal sealed class PartnerService : IDisposable, IRecordingProfiles
{
    public const string NotInGPose = "Enter GPose to spawn a partner.";
    public const string TreatedAsYou = "Penumbra would treat this partner as you";
    public const string DrawnLate = "Took too long to load";
    public const string LinksFailed = "Could not apply partner links";

    private static readonly TimeSpan DrawWait = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Frames a partner whose collection the spawn assigned waits before its draw. Penumbra builds the file list of a collection
    /// it just started using in its next framework update; drawn before that, the partner loads the game's own files and keeps
    /// them until a redraw (a save state load spawned in one framework update and drew in the same one, measured 2026-12-01).
    /// Two frames cover Penumbra's update running before or after ours.
    /// </summary>
    internal const int CollectionFrames = 2;

    // Not readonly: the Bridge test swaps them.
    private PartnerPresetStore store;
    private IPartnerCollections collections;
    private readonly IPartnerActors actors;
    private readonly IPartnerLooks looks;
    private readonly IPartnerProfiles profiles;
    private readonly Func<TimeSpan> clock;
    private readonly Action<string>? warn;
    private readonly List<Partner> partners = [];
    // The user's own collections that the names of partners gone by themselves still have to get back.
    private readonly Dictionary<string, Guid> vanished = new(StringComparer.OrdinalIgnoreCase);
    // How many actors this service spawned; each partner's view carries its number.
    private int spawns;

    /// <summary>A spawned partner: the preset as it was at spawn and what the spawn changed.</summary>
    private sealed class Partner(PartnerPreset preset, string name, SpawnedActor actor, TimeSpan started, int spawn)
    {
        public readonly PartnerPreset Preset = preset;
        public readonly string Name = name;
        public readonly SpawnedActor Actor = actor;
        public TimeSpan Since = started;
        public bool Late;
        public bool Assigned;
        public Guid? Previous;
        public bool Looked;
        // The profile is off for a recording and goes back on when it ends.
        public bool Lifted;
        public bool Grounded;
        // The frames it has waited to draw.
        public int Waited;
        public PartnerView View = new(preset.Id, name, actor.ObjectIndex, PartnerStage.Waiting, [], null, spawn);

        public void Problem(string text) => View = View with { Problems = View.Problems.Add(text) };
    }

    /// <param name="warn">Gets each exception a game or plugin call threw, which the service caught, and each restore Penumbra refused.</param>
    public PartnerService(PartnerPresetStore store, IPartnerActors actors, IPartnerCollections collections, IPartnerLooks looks, IPartnerProfiles profiles,
        Func<TimeSpan>? clock = null, Action<string>? warn = null)
    {
        this.store = store;
        this.actors = actors;
        this.collections = collections;
        this.looks = looks;
        this.profiles = profiles;
        this.clock = clock ?? (() => TimeSpan.FromMilliseconds(Environment.TickCount64));
        this.warn = warn;
        actors.Updated += Update;
    }

    public PartnerPresetStore Store => store;
    public IPartnerCollections Collections => collections;
    public IPartnerLooks Looks => looks;
    public IPartnerProfiles Profiles => profiles;
    public IPartnerActors Actors => actors;

    /// <summary>The spawned partner of this preset, or null.</summary>
    public PartnerView? Find(Guid presetId) => Tracked(presetId)?.View;

    /// <summary>
    /// The Customize+ profile the spawned partner of this preset wears now, as the preset had it at spawn: null without one, and while
    /// it is lifted for a recording.
    /// </summary>
    public Guid? ProfileOn(Guid presetId) => Tracked(presetId) is { View.TemporaryProfile: not null } partner ? partner.Preset.Profile?.Id : null;

    public bool Lift(ushort objectIndex)
    {
        if (TrackedAt(objectIndex) is not { View: { Stage: PartnerStage.Ready, TemporaryProfile: { } temporary } } partner)
            return false;
        Guarded(partner, "the profile removal for a recording", () => profiles.Remove(temporary));
        partner.View = partner.View with { TemporaryProfile = null };
        partner.Lifted = true;
        return true;
    }

    public void PutBack(ushort objectIndex)
    {
        if (TrackedAt(objectIndex) is not { Lifted: true } partner)
            return;
        partner.Lifted = false;
        if (partner.Preset.Profile is not { } profile)
            return;
        Guarded(partner, "the profile after a recording", () =>
        {
            var (outcome, temporary) = profiles.Apply(objectIndex, profile.Id);
            partner.View = partner.View with { TemporaryProfile = temporary };
            if (outcome.Status != LinkStatus.Applied)
                partner.Problem(ProblemText("Profile", "Customize+", profile, outcome));
        });
    }

    private Partner? TrackedAt(ushort objectIndex)
    {
        foreach (var partner in partners)
            if (partner.Actor.ObjectIndex == objectIndex)
                return partner;
        return null;
    }

    /// <summary>The preset of the partner spawned at this object index, whatever its stage; null for any other actor.</summary>
    public Guid? PresetAt(ushort objectIndex) => TrackedAt(objectIndex)?.Preset.Id;

    /// <summary>
    /// Makes the preset's actor and sets its collection; the next frames draw it and apply the look and profile. Why it
    /// was refused, or null (also when it is already spawned). A call that throws deletes the actor again and rethrows.
    /// </summary>
    public string? Spawn(PartnerPreset preset)
    {
        if (!actors.InGPose)
            return NotInGPose;
        if (Tracked(preset.Id) != null)
            return null;
        if (PartnerNames.Problem(preset.Name, [], preset.Id, actors.PlayerName) is { } refused)
            return refused;
        var name = preset.Name.Trim();
        // A preset renamed while spawned leaves its old name on the partner.
        if (partners.Any(partner => string.Equals(partner.Name, name, StringComparison.OrdinalIgnoreCase)))
            return PartnerNames.Taken;
        var (made, problem) = actors.Spawn(name);
        if (made is not { } actor)
            return problem ?? "Could not create partner";

        // Tracked at once, so whatever throws below finds it and its recorded changes to undo.
        var partner = new Partner(preset, name, actor, clock(), ++spawns);
        partners.Add(partner);
        try
        {
            if (!collections.Available)
            {
                if (preset.Collection is { } missing)
                    partner.Problem(ProblemText("Collection", "Penumbra", missing, new LinkOutcome(LinkStatus.NotLoaded)));
                return null;
            }
            var parent = collections.ParentOf(actor.ObjectIndex);
            if (parent != actor.ObjectIndex && parent != -1)
            {
                partners.Remove(partner);
                actors.Delete(actor);
                return TreatedAsYou;
            }
            if (preset.Collection is { } link)
            {
                // A name whose assignment we made and never removed (a crash) has no previous one of the user's to put back; one whose
                // partner went by itself still has the user's from then.
                var current = collections.Current(actor.ObjectIndex);
                var previous = vanished.TryGetValue(name, out var theirs) ? theirs
                    : store.OwnsAssignment(name) || current is not { IndividualSet: true } set ? (Guid?)null : set.Collection;
                var outcome = collections.Assign(actor.ObjectIndex, link.Id, true, true);
                if (outcome.Status == LinkStatus.Applied)
                {
                    partner.Assigned = true;
                    partner.Previous = previous;
                    vanished.Remove(name);
                    if (previous == null)
                        store.SetOwnsAssignment(name, true);
                }
                else
                    partner.Problem(ProblemText("Collection", "Penumbra", link, outcome));
            }
            return null;
        }
        catch (Exception e)
        {
            Warn(partner, "the spawn", e);
            Undo(partner);
            throw;
        }
    }

    /// <summary>Undoes what the spawn changed, in reverse, and deletes the actor.</summary>
    public void Despawn(Guid presetId)
    {
        if (Tracked(presetId) is { } partner)
            Undo(partner);
    }

    /// <summary>Puts the preset's spawned partner where you are drawn, facing your way: why not, or null (also when it isn't spawned).</summary>
    public string? MoveToYou(Guid presetId)
    {
        if (Tracked(presetId) is not { } partner)
            return null;
        try { return actors.MoveToYou(partner.Actor); }
        catch (Exception e)
        {
            Warn(partner, "the move", e);
            return "Could not move partner";
        }
    }

    /// <summary>The preset's spawned partner's spot and facing relative to you; null when it isn't spawned or drawn.</summary>
    public (Vector3 Offset, float Yaw)? Placement(Guid presetId)
    {
        if (Tracked(presetId) is not { } partner)
            return null;
        try { return actors.Placement(partner.Actor); }
        catch (Exception e)
        {
            Warn(partner, "the placement read", e);
            return null;
        }
    }

    /// <summary>Puts the preset's spawned partner at a spot and facing relative to you: why not, or null (also when it isn't spawned).</summary>
    public string? Place(Guid presetId, Vector3 offset, float yaw)
    {
        if (Tracked(presetId) is not { } partner)
            return null;
        try { return actors.Place(partner.Actor, offset, yaw); }
        catch (Exception e)
        {
            Warn(partner, "the move", e);
            return "Could not move partner";
        }
    }

    /// <summary>Despawns the preset's partner, then removes the preset from the store.</summary>
    public void Delete(Guid presetId)
    {
        Despawn(presetId);
        store.Delete(presetId);
    }

    public void DespawnAll()
    {
        while (partners.Count > 0)
            Undo(partners[^1]);
    }

    /// <summary>
    /// Each frame: despawns everything once GPose ends, drops lost actors and moves each partner a step on. A partner
    /// whose step throws is marked Ready with <see cref="LinksFailed"/> and not tried again; the others go on.
    /// </summary>
    public void Update()
    {
        if (!actors.InGPose)
        {
            DespawnAll();
            return;
        }
        for (var i = partners.Count - 1; i >= 0; i--)
        {
            var partner = partners[i];
            try { Step(partner); }
            catch (Exception e)
            {
                Warn(partner, "a frame step", e);
                partner.Problem(LinksFailed);
                partner.View = partner.View with { Stage = PartnerStage.Ready };
            }
        }
    }

    private void Step(Partner partner)
    {
        if (!actors.Exists(partner.Actor))
        {
            Lose(partner);
            return;
        }
        // The frame after Ready at the earliest: Simple Heels gives the copy your offset in the game's frame after the spawn.
        if (partner.View.Stage == PartnerStage.Ready && !partner.Grounded)
        {
            partner.Grounded = true;
            actors.ClearDrawOffset(partner.Actor);
        }
        if (partner.View.Stage == PartnerStage.Waiting && (!partner.Assigned || ++partner.Waited > CollectionFrames) &&
            (actors.ReadyToDraw(partner.Actor) || TimedOut(partner)))
        {
            actors.Draw(partner.Actor);
            partner.Since = clock();
            partner.View = partner.View with { Stage = PartnerStage.Drawn };
        }
        // Glamourer can't find an actor without its draw object, so the links wait for it.
        if (partner.View.Stage == PartnerStage.Drawn && (actors.IsDrawn(partner.Actor) || TimedOut(partner)))
            ApplyLinks(partner);
    }

    /// <summary>Whether a second passed since the partner's last step; the first time, notes it was drawn late.</summary>
    private bool TimedOut(Partner partner)
    {
        if (clock() - partner.Since < DrawWait)
            return false;
        if (!partner.Late)
        {
            partner.Late = true;
            partner.Problem(DrawnLate);
        }
        return true;
    }

    private void ApplyLinks(Partner partner)
    {
        var index = partner.Actor.ObjectIndex;
        if (partner.Preset.Design is { } design)
        {
            var outcome = looks.Apply(index, design.Id);
            if (outcome.Status == LinkStatus.Applied)
                partner.Looked = true;
            else
                partner.Problem(ProblemText("Design", "Glamourer", design, outcome));
        }
        if (partner.Preset.Profile is { } profile)
        {
            var (outcome, temporary) = profiles.Apply(index, profile.Id);
            partner.View = partner.View with { TemporaryProfile = temporary };
            if (outcome.Status != LinkStatus.Applied)
                partner.Problem(ProblemText("Profile", "Customize+", profile, outcome));
        }
        partner.View = partner.View with { Stage = PartnerStage.Ready };
    }

    /// <summary>
    /// Stops tracking the partner first, so nothing the calls set off sees it, then undoes what its spawn recorded. Each
    /// step that throws is reported and the next runs, so the actor is always deleted. An actor already gone takes the
    /// lost path instead: its index may hold another object now.
    /// </summary>
    private void Undo(Partner partner)
    {
        partners.Remove(partner);
        if (!actors.Exists(partner.Actor))
        {
            Lose(partner);
            return;
        }
        var index = partner.Actor.ObjectIndex;
        if (partner.View.TemporaryProfile is { } temporary)
            Guarded(partner, "the profile removal", () => profiles.Remove(temporary));
        if (partner.Looked)
            Guarded(partner, "the look release", () => looks.Release(index));
        if (partner.Assigned)
            Guarded(partner, "the collection restore", () =>
            {
                if (partner.Previous is { } previous)
                {
                    var restored = collections.Assign(index, previous, false, false);
                    if (restored.Status != LinkStatus.Applied)
                        warn?.Invoke($"Partner {partner.Name}: Penumbra could not restore the collection ({restored.Status} {restored.Code}). The assignment stays as it is.");
                }
                else if (collections.Assign(index, null, false, true).Status == LinkStatus.Applied)
                    store.SetOwnsAssignment(partner.Name, false);
            });
        Guarded(partner, "the collection cleanup", () => ClearLeftovers(partner));
        actors.Delete(partner.Actor);
    }

    /// <summary>
    /// Undoes the assignments partners gone by themselves left on names no preset has any more: no spawn of those comes to do it. Penumbra
    /// finds a name only by an object called that, so <paramref name="leaving"/>, about to be deleted, takes each name for it.
    /// </summary>
    private void ClearLeftovers(Partner leaving)
    {
        if (!collections.Available)
            return;
        var index = leaving.Actor.ObjectIndex;
        var used = store.Presets.Select(preset => preset.Name).Concat(partners.Select(partner => partner.Name)).Append(leaving.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in store.OwnedAssignments.Concat(vanished.Keys).Where(name => !used.Contains(name)).ToArray())
        {
            actors.Rename(leaving.Actor, name);
            var theirs = vanished.TryGetValue(name, out var collection) ? collection : (Guid?)null;
            if (collections.Assign(index, theirs, false, theirs == null).Status != LinkStatus.Applied)
                continue;
            vanished.Remove(name);
            store.SetOwnsAssignment(name, false);
        }
    }

    /// <summary>
    /// An actor gone by itself: only the profile can go without the object. The assignment stays recorded, for the next spawn of the name
    /// or, once no preset has it, the next despawn (<see cref="ClearLeftovers"/>).
    /// </summary>
    private void Lose(Partner partner)
    {
        partners.Remove(partner);
        if (partner is { Assigned: true, Previous: { } theirs })
            vanished[partner.Name] = theirs;
        if (partner.View.TemporaryProfile is { } temporary)
            Guarded(partner, "the profile removal", () => profiles.Remove(temporary));
    }

    private void Guarded(Partner partner, string step, Action action)
    {
        try { action(); }
        catch (Exception e) { Warn(partner, step, e); }
    }

    private void Warn(Partner partner, string step, Exception e) => warn?.Invoke($"Partner {partner.Name}: {step} failed: {e.GetType().Name}: {e.Message}");

    private Partner? Tracked(Guid presetId)
    {
        foreach (var partner in partners)
            if (partner.Preset.Id == presetId)
                return partner;
        return null;
    }

    /// <summary>The line a link that didn't apply shows: the plugin isn't loaded, the linked item is gone, or the plugin's error code.</summary>
    public static string ProblemText(string kind, string plugin, PartnerLink link, LinkOutcome outcome) => outcome.Status switch
    {
        LinkStatus.NotLoaded => $"{plugin} isn't loaded",
        LinkStatus.Missing => $"{kind} \"{link.Name}\" no longer exists",
        _ => $"{plugin} error {outcome.Code}",
    };

    /// <summary>Despawns every partner on the framework thread and stops the frame updates, even when a despawn throws.</summary>
    public void Dispose()
    {
        try { actors.OnFramework(DespawnAll); }
        finally { actors.Updated -= Update; }
    }
}
