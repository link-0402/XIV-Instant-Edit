using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;

namespace InstantEdit.Services.Actors;

/// <summary>A GPose actor as <see cref="YourCopy.Resolve"/> judges it: whether it is a player character, one of our partners, and its name.</summary>
internal readonly record struct PosedActor(int Index, bool Player, bool Partner, string Name);

/// <summary>
/// Which GPose actor is the posed copy of your character. Usually object 201, but at a crowded spot the game copies nearby players into
/// GPose too, and yours landed at 200 and another time at 202 (measured 2026-12-15).
/// </summary>
internal static class YourCopy
{
    /// <summary>GPose's actors start here, and the game puts its copies in the <see cref="Slots"/> indices from it.</summary>
    public const int First = 200;
    public const int Slots = 43;
    /// <summary>Where the copy usually is: the answer until it can be found.</summary>
    public const int Usual = 201;
    /// <summary>No GPose actor is your copy; the object table has nothing at it.</summary>
    public const int None = -1;

    private static Func<int>? find;

    /// <summary>Your copy's object index, or <see cref="None"/>. Framework thread only.</summary>
    public static int Index => find?.Invoke() ?? Usual;

    /// <summary>Finds the copy with <paramref name="finder"/> from now on.</summary>
    public static void Attach(Func<int> finder) => find = finder;

    /// <summary>
    /// The lowest player character, not a partner of ours, that Penumbra ties to you (<paramref name="parentOf"/> gives 0, your object's
    /// index; -1 for no parent, less when Penumbra can't say): then <c>Named</c>. Without that answer, as in the first frames of GPose, the
    /// lowest one with your name that Penumbra ties to nobody else; else <see cref="Usual"/>, unless what is there can't be you.
    /// </summary>
    public static (int Index, bool Named) Resolve(IEnumerable<PosedActor> actors, string? yourName, Func<int, int> parentOf)
    {
        var usualFits = true;
        int? byName = null;
        foreach (var actor in actors.OrderBy(actor => actor.Index))
        {
            var parent = actor is { Player: true, Partner: false } ? parentOf(actor.Index) : int.MaxValue;
            if (parent == 0)
                return (actor.Index, true);
            if (parent > 0)
                usualFits &= actor.Index != Usual;
            else if (byName == null && !string.IsNullOrEmpty(yourName) && string.Equals(actor.Name, yourName, StringComparison.Ordinal))
                byName = actor.Index;
        }
        return (byName ?? (usualFits ? Usual : None), false);
    }
}

/// <summary>
/// Reads GPose's actors for <see cref="YourCopy"/>. Asked several times a frame, it looks at them once a tick and works the copy out again
/// when one came or went, and every so often besides: Penumbra ties the copies to their players a few frames after GPose begins.
/// </summary>
internal sealed class YourCopyFinder(IObjectTable objects, Func<ushort, bool> partner, Func<int, int> parentOf)
{
    private const long NamedEveryMs = 1000, UnnamedEveryMs = 100;

    private readonly nint[] seen = new nint[YourCopy.Slots];
    private long checkedAt = -1, due;
    private int index = YourCopy.Usual;

    public int Find()
    {
        var now = Environment.TickCount64;
        if (now == checkedAt)
            return index;
        checkedAt = now;
        var changed = false;
        for (var slot = 0; slot < seen.Length; slot++)
        {
            var address = objects.GetObjectAddress(YourCopy.First + slot);
            changed |= seen[slot] != address;
            seen[slot] = address;
        }
        if (!changed && now < due)
            return index;
        (index, var named) = YourCopy.Resolve(Actors(), objects.LocalPlayer?.Name.TextValue, parentOf);
        due = now + (named ? NamedEveryMs : UnnamedEveryMs);
        return index;
    }

    private IEnumerable<PosedActor> Actors()
    {
        for (var slot = 0; slot < seen.Length; slot++)
            if (seen[slot] != 0 && objects[YourCopy.First + slot] is { } actor)
                yield return new PosedActor(actor.ObjectIndex, actor is IPlayerCharacter, partner(actor.ObjectIndex), actor.Name.TextValue);
    }
}
