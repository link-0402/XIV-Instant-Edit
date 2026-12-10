using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>
/// Which copy of a game path an open mod uses when several of its places have one. Of the places
/// that are on, Penumbra's order inside one mod decides (<see cref="ModCheck.Outranks"/>: any group
/// beats the default files, the higher group priority, then the later group; inside a group the
/// higher option priority, then the earlier option). With the collection's picks not known, or none
/// of the copies' places on, the order the resource graph links by stands (as
/// <c>ResourceGraphBuilder.Prefer</c>): the referencing file's own option, the default files, then
/// the first other place in the mod's order. Dalamud-free: the picks come in as a delegate.
/// </summary>
internal sealed class OptionPrecedence
{
    private readonly Dictionary<OptionRef, CheckContainer> _containers = new();
    private readonly Dictionary<OptionRef, int> _order = new();
    private readonly Func<OptionRef, bool?> _isOn;

    private OptionPrecedence(CheckModel model, Func<OptionRef, bool?>? isOn)
    {
        foreach (var container in model.Containers)
            if (_containers.TryAdd(container.Option, container))
                _order[container.Option] = _order.Count;
        _isOn = isOn ?? (_ => null);
    }

    /// <param name="folder">The mod's folder (only used to tell which files meta.json names).</param>
    /// <param name="isOn">The collection's pick for a place (<c>ActiveSettings.IsOn</c>); null, or a null answer, when not known.</param>
    public static OptionPrecedence For(PenumbraModMeta meta, string folder, Func<OptionRef, bool?>? isOn)
        => new(CheckModel.Build(meta, folder), isOn);

    /// <summary>Whether the collection's picks are known.</summary>
    public bool PicksKnown => _isOn(OptionRef.Default) != null;

    /// <summary>Whether the collection has <paramref name="option"/> on; null when not known.</summary>
    public bool? IsOn(OptionRef option) => _isOn(option);

    /// <summary>
    /// Whether <paramref name="option"/> is on seen from <paramref name="viewed"/>: the place looked at
    /// counts as on, and the places only one of which is on with it (its pick-one group, its combining
    /// group's other combinations) as off. Without a place looked at, the picks as they are.
    /// </summary>
    public bool? IsOn(OptionRef option, OptionRef? viewed)
    {
        if (viewed is not { } seen)
            return _isOn(option);
        if (option == seen)
            return true;
        if (_containers.TryGetValue(option, out var a) && _containers.TryGetValue(seen, out var b) && a.IsExclusiveWith(b))
            return false;
        return _isOn(option);
    }

    /// <summary>Whether Penumbra takes <paramref name="a"/>'s file at a game path over <paramref name="b"/>'s when both are on.</summary>
    public bool Outranks(OptionRef a, OptionRef b)
    {
        if (!_containers.TryGetValue(a, out var first))
            return false;
        return !_containers.TryGetValue(b, out var second) || ModCheck.Outranks(first, second);
    }

    /// <summary>The copy in use with the picks (seen from <paramref name="viewed"/>), or null when the picks are not known or no copy's place is on.</summary>
    public ResourceNode? InUse(IReadOnlyList<ResourceNode> copies, OptionRef? viewed = null)
    {
        ResourceNode? best = null;
        foreach (var copy in copies)
        {
            if (!copy.IsModContent || IsOn(copy.Option, viewed) != true)
                continue;
            if (best == null || Outranks(copy.Option, best.Option))
                best = copy;
        }
        return best;
    }

    /// <summary>
    /// The copy in use (<see cref="InUse"/>), else the order without picks: the copy in
    /// <paramref name="near"/> (the referencing file's option), the default files', then the first other
    /// place's. Always one of <paramref name="copies"/>, which must not be empty.
    /// </summary>
    public ResourceNode Winner(IReadOnlyList<ResourceNode> copies, OptionRef? viewed = null, OptionRef? near = null)
    {
        if (InUse(copies, viewed) is { } used)
            return used;
        // A file swap only stands in when no file does, as the graph links.
        var files = copies.Where(c => c.Origin != OriginKind.Swap).ToList();
        var pool = files.Count > 0 ? files : copies;
        near ??= viewed;
        return pool.FirstOrDefault(c => near is { } n && c.IsModContent && c.Option == n)
            ?? pool.FirstOrDefault(c => c.IsModContent && c.Option.IsDefault)
            ?? pool.OrderBy(c => Order(c.Option)).First();
    }

    /// <summary>A place's position in the mod: the default files, then each option in order.</summary>
    public int Order(OptionRef option) => _order.TryGetValue(option, out var index) ? index : int.MaxValue;
}

/// <summary>
/// What a kept <see cref="OptionPrecedence"/> was built from: the mod, its meta.json and the revision of that.
/// meta.json read again is a new object whose revision starts at 0 again, so the object counts as well as
/// its revision. Dalamud-free.
/// </summary>
internal sealed class PrecedenceKey
{
    private object? _project;
    private PenumbraModMeta? _meta;
    private int _revision = -1;

    /// <summary>Whether the precedence has to be built again for this mod and meta.json; remembers them when it has.</summary>
    public bool Changed(object project, PenumbraModMeta meta)
    {
        // meta.json read again is a new object whose revision starts over, so the object counts too.
        if (ReferenceEquals(_project, project) && ReferenceEquals(_meta, meta) && _revision == meta.Revision)
            return false;
        _project = project;
        _meta = meta;
        _revision = meta.Revision;
        return true;
    }
}
