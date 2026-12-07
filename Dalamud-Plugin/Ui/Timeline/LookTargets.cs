using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Ui.Timeline;

/// <summary>One choice of a look's Looks at row: Spot when <paramref name="Actor"/> is null, else whose bones the Bone row lists.</summary>
internal readonly record struct LookTarget(WorkspaceKey? Actor)
{
    public static LookTarget SpotTarget => default;

    public bool Spot => Actor == null;
}

/// <summary>A choice picked in the Looks at row (<paramref name="Shown"/>) and what the look followed then (<paramref name="From"/>).</summary>
internal readonly record struct LookPick(LookTarget Shown, LookTarget From);

/// <summary>
/// A look-at layer's Looks at row without ImGui (<see cref="LookFields"/> draws it): Spot, this actor and each partner, and which one
/// shows. Pure.
/// </summary>
internal static class LookTargets
{
    public const string SpotName = "Spot";

    /// <summary>What <paramref name="look"/> follows: Spot, this actor (<paramref name="self"/>) for its own bone, or the partner's workspace.</summary>
    public static LookTarget Followed(MotionLook look, WorkspaceKey self) =>
        look.Follow == null ? LookTarget.SpotTarget : new LookTarget(look.Partner is { } partner ? new WorkspaceKey(partner.Workspace) : self);

    /// <summary>
    /// The row's choices: Spot, then this actor and each other workspace as a pin's Actor row lists them (<see cref="PinPartners.Actors"/>),
    /// the partner the look follows, named <paramref name="followedName"/>, kept while its clip is closed.
    /// </summary>
    public static List<(LookTarget Target, string Name)> Choices(MotionLook look, WorkspaceKey self, string ownName, IEnumerable<LinkCandidate> candidates,
        string? followedName) =>
    [
        (LookTarget.SpotTarget, SpotName),
        .. PinPartners.Actors(self, ownName, candidates, Followed(look, self).Actor ?? self, followedName).Select(actor => (new LookTarget(actor.Key), actor.Name)),
    ];

    /// <summary>
    /// The choice that shows: the one picked in the row while it is still listed and the look still follows what it did then (an undo
    /// or a synced edit drops it), else what the look follows.
    /// </summary>
    public static LookTarget Shown(LookPick? pick, LookTarget followed, IReadOnlyList<(LookTarget Target, string Name)> choices) =>
        pick is { } picked && picked.From == followed && choices.Any(choice => choice.Target == picked.Shown) ? picked.Shown : followed;
}
