using System.Globalization;

namespace InstantEdit.Services.ModelParts;

/// <summary> An option that switches parts. </summary>
/// <param name="Tag">The attribute: atr_tv_a for a regular toggle, atrx_belt for a custom one.</param>
/// <param name="Name">The option's name.</param>
/// <param name="On">Whether the option is on by default.</param>
/// <param name="Ours">Instant Edit writes the option, so its default can be changed here.</param>
internal sealed record ModelToggle(string Tag, string Name, bool On, bool Ours)
{
    /// <summary> Added in this window and not saved yet. </summary>
    public bool New { get; init; }
}

/// <summary> A part in the window: a submesh, or a piece of a split one. </summary>
internal sealed record DraftPart(int Mesh, int Number, string Letter, int[]? Triangles, int TriangleCount, string Material, IReadOnlyList<string> Attributes, bool Removed)
{
    public string Id => string.Create(CultureInfo.InvariantCulture, $"{Mesh}.{Number}{Letter}");
}

/// <summary> The Model parts window's state: the parts, their toggles, what is selected, and undo. Dalamud-free. </summary>
internal sealed class ModelPartsDraft
{
    private const string CustomPrefix = "atrx_";
    private const int MaxTag = 30, MaxName = 60;

    private sealed record State(IReadOnlyList<DraftPart> Parts, IReadOnlyList<ModelToggle> Toggles);

    private readonly Dictionary<(int Mesh, int Number), List<int[]>> _pieces = [];
    private readonly HashSet<string> _takenTags;
    private readonly Stack<State> _undo = new(), _redo = new();
    private readonly State _first;
    private State _state;
    private HashSet<string> _selected = [];
    private readonly HashSet<string> _hidden = [];

    public ModelPartsFile File { get; }

    /// <summary> What this slot's regular toggles start with (atr_tv_), or null when the model can't have any (hair). </summary>
    public string? RegularPrefix { get; }

    public bool Supported { get; }

    /// <summary> Why no regular toggle can be added, or null. </summary>
    public string? RegularProblem { get; }

    /// <summary> Goes up with every change of what is shown or saved. </summary>
    public int Revision { get; private set; }

    /// <summary> Goes up with every change of what is saved. </summary>
    public int EditRevision { get; private set; }

    /// <param name="toggles">What is known about the toggles the model has already, by the mod's options.</param>
    /// <param name="takenTags">Custom tags the mod uses for this item elsewhere.</param>
    /// <param name="supported">Whether the model can have toggles at all.</param>
    public ModelPartsDraft(ModelPartsFile file, IReadOnlyList<ModelToggle> toggles, string? regularPrefix, string? regularProblem, IEnumerable<string> takenTags,
        bool supported = true)
    {
        File = file;
        Supported = supported;
        RegularPrefix = regularPrefix;
        RegularProblem = regularPrefix == null ? "Regular needs gear" : regularProblem;
        _takenTags = [.. takenTags.Concat(file.Attributes)];
        foreach (var part in file.Parts.Where(part => part.Triangles > 0))
            _pieces[(part.Mesh, part.Number)] = ModelPieces.Split(file.Geometry(part.Mesh), part.Corners);
        var own = file.Parts.SelectMany(part => part.Attributes).Where(IsToggle).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        _first = _state = new State(
            [.. file.Parts.Select(part => new DraftPart(part.Mesh, part.Number, string.Empty, null, part.Triangles, part.Material, part.Attributes, false))],
            [.. own.Select(tag => toggles.FirstOrDefault(toggle => toggle.Tag == tag) ?? new ModelToggle(tag, DefaultName(tag), true, false))]);
    }

    public bool IsToggle(string tag)
        => tag.StartsWith(CustomPrefix, StringComparison.Ordinal) ||
           RegularPrefix is { } prefix && tag.Length == prefix.Length + 1 && tag.StartsWith(prefix, StringComparison.Ordinal) && tag[^1] is >= 'a' and <= 'j';

    /// <summary> The toggle tags the parts of a model file of the item have. </summary>
    public IReadOnlyCollection<string> TogglesOf(ModelPartsFile file) => [.. file.Parts.SelectMany(part => part.Attributes).Where(IsToggle).Distinct(StringComparer.Ordinal)];

    /// <summary> Tags other files of the item have, which no new toggle may get. </summary>
    public void Take(IEnumerable<string> tags) => _takenTags.UnionWith(tags);

    private string DefaultName(string tag) => tag.StartsWith(CustomPrefix, StringComparison.Ordinal) ? tag : tag[^1..].ToUpperInvariant();

    // ── What the window shows ────────────────────────────────────────────────

    /// <summary> The parts with triangles. </summary>
    public IEnumerable<DraftPart> Parts => _state.Parts.Where(part => part.TriangleCount > 0);

    public IReadOnlyList<ModelToggle> Toggles => _state.Toggles;

    public bool Changed => !ReferenceEquals(_state, _first) && (!_state.Toggles.SequenceEqual(_first.Toggles) || !SameParts());

    private bool SameParts() => _state.Parts.Count == _first.Parts.Count &&
        _state.Parts.Zip(_first.Parts).All(pair => !pair.First.Removed && pair.First.Triangles == null && pair.First.Attributes.ToHashSet().SetEquals(pair.Second.Attributes));

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public bool Selected(DraftPart part) => _selected.Contains(part.Id);
    public bool Hidden(DraftPart part) => _hidden.Contains(part.Id);

    public IReadOnlyList<DraftPart> Selection => [.. Parts.Where(Selected)];

    /// <summary> How many pieces a split would make of the part; 1 when it is one already. </summary>
    public int Pieces(DraftPart part) => part.Triangles == null && _pieces.TryGetValue((part.Mesh, part.Number), out var pieces) ? pieces.Count : 1;

    /// <summary> The part's triangles, three of its mesh's vertices each. </summary>
    public int[] Corners(DraftPart part)
    {
        var corners = File.Parts.First(other => other.Mesh == part.Mesh && other.Number == part.Number).Corners;
        return part.Triangles == null ? corners : [.. part.Triangles.SelectMany(triangle => new[] { corners[triangle * 3], corners[triangle * 3 + 1], corners[triangle * 3 + 2] })];
    }

    public IEnumerable<DraftPart> PartsOf(ModelToggle toggle) => Parts.Where(part => !part.Removed && part.Attributes.Contains(toggle.Tag));

    /// <summary> Why the game hides the part by itself, or null when it doesn't. </summary>
    public string? AutoHides(DraftPart part)
        => part.Attributes.Where(tag => ModelPartsFile.Switches(tag) && !IsToggle(tag)).ToList() switch
        {
            [] => null,
            var tags when tags.Any(tag => tag is "atr_ude" or "atr_hij") => "Hides under long gloves",
            var tags when tags.Any(tag => tag is "atr_hiz" or "atr_sne") => "Hides under long boots",
            _ => "The game hides this part itself",
        };

    // ── Selection and view ───────────────────────────────────────────────────

    public void Click(DraftPart part, bool add)
    {
        if (!add)
            _selected = _selected.Count == 1 && Selected(part) ? [] : [part.Id];
        else if (!_selected.Remove(part.Id))
            _selected.Add(part.Id);
    }

    public void Select(IEnumerable<DraftPart> parts) => _selected = [.. parts.Select(part => part.Id)];

    public void SetHidden(DraftPart part, bool hidden)
    {
        if (hidden ? _hidden.Add(part.Id) : _hidden.Remove(part.Id))
            Revision++;
    }

    // ── Edits ────────────────────────────────────────────────────────────────

    private void Apply(State next)
    {
        _undo.Push(_state);
        _redo.Clear();
        Show(next);
    }

    private void Show(State state)
    {
        _state = state;
        _selected.IntersectWith(Parts.Select(part => part.Id));
        Revision++;
        EditRevision++;
    }

    public void Undo()
    {
        if (!_undo.TryPop(out var last))
            return;
        _redo.Push(_state);
        Show(last);
    }

    public void Redo()
    {
        if (!_redo.TryPop(out var next))
            return;
        _undo.Push(_state);
        Show(next);
    }

    private State With(Func<DraftPart, DraftPart> change) => _state with { Parts = [.. _state.Parts.Select(part => Selected(part) ? change(part) : part)] };

    public bool CanSplit => Selection.Any(part => !part.Removed && Pieces(part) > 1);

    public void Split()
    {
        if (!CanSplit)
            return;
        var selected = new HashSet<string>();
        var parts = new List<DraftPart>();
        foreach (var part in _state.Parts)
        {
            if (!Selected(part) || part.Removed || Pieces(part) <= 1)
            {
                parts.Add(part);
                if (Selected(part))
                    selected.Add(part.Id);
                continue;
            }
            foreach (var (piece, i) in _pieces[(part.Mesh, part.Number)].Select((piece, i) => (piece, i)))
            {
                var split = part with { Letter = ((char)('a' + i)).ToString(), Triangles = piece, TriangleCount = piece.Length };
                parts.Add(split);
                selected.Add(split.Id);
                if (Hidden(part))
                    _hidden.Add(split.Id);
            }
        }
        _selected = selected;
        Apply(_state with { Parts = parts });
    }

    /// <summary> Every selected part is removed already, so Remove gives them back instead. </summary>
    public bool SelectionRemoved => Selection is { Count: > 0 } parts && parts.All(part => part.Removed);

    /// <summary> Why the selected parts can't be removed, or null. </summary>
    public string? RemoveProblem => Parts.All(part => part.Removed || Selected(part)) ? "One part has to stay" : null;

    public void Remove()
    {
        if (Selection.Any(part => !part.Removed) && RemoveProblem == null)
            Apply(With(part => part with { Removed = true }));
    }

    public void Restore()
    {
        if (Selection.Any(part => part.Removed))
            Apply(With(part => part with { Removed = false }));
    }

    /// <summary> The letters a new regular toggle can have. </summary>
    public IReadOnlyList<char> FreeLetters
        => RegularPrefix is not { } prefix || RegularProblem != null ? []
            : [.. Enumerable.Range('a', 10).Select(letter => (char)letter).Where(letter => !_takenTags.Contains(prefix + letter) && Toggles.All(toggle => toggle.Tag != prefix + letter))];

    /// <summary> The tag a new custom toggle of this name gets. </summary>
    public string CustomTag(string name)
    {
        var word = new string([.. name.Trim().ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '_')]);
        word = string.Join('_', word.Split('_', StringSplitOptions.RemoveEmptyEntries));
        if (word.Length == 0)
            word = "toggle";
        for (var number = 1; ; number++)
        {
            var end = number == 1 ? string.Empty : $"_{number}";
            var tag = CustomPrefix + word[..Math.Min(word.Length, MaxTag - CustomPrefix.Length - end.Length)].TrimEnd('_') + end;
            if (!_takenTags.Contains(tag) && Toggles.All(toggle => toggle.Tag != tag))
                return tag;
        }
    }

    /// <summary> Why a new toggle can't have this name, or null. </summary>
    public string? NameProblem(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            return "Enter a name";
        if (name.Length > MaxName || name.Any(char.IsControl))
            return "Use a shorter name";
        return Toggles.Any(toggle => string.Equals(toggle.Name, name, StringComparison.OrdinalIgnoreCase)) ? "That name is taken" : null;
    }

    /// <summary> Why the selected parts can't get a new toggle, or null. </summary>
    public string? ToggleProblem
        => !Supported ? "This model can't have toggles"
            : !Selection.Any(part => !part.Removed) ? "Select a part first"
            : _state.Parts.Where(part => !part.Removed).SelectMany(part => part.Attributes).Concat(File.Attributes.Where(name => !ModelPartsFile.Switches(name)))
                .Distinct(StringComparer.Ordinal).Count() >= ModelPartsFile.MaxAttributes ? "This model has no room for another toggle" : null;

    /// <summary> Gives the selected parts a new toggle. </summary>
    /// <param name="letter">The letter of a regular toggle; null for a custom one.</param>
    public void AddToggle(string name, char? letter, bool on)
    {
        if (NameProblem(name) != null || ToggleProblem != null || letter is { } wanted && !FreeLetters.Contains(wanted))
            return;
        var tag = letter is { } regular ? RegularPrefix + regular : CustomTag(name);
        Apply(Tagged(tag) with { Toggles = [.. Toggles, new ModelToggle(tag, name.Trim(), on, true) { New = true }] });
    }

    /// <summary> Gives the selected parts a toggle the model has. </summary>
    public void UseToggle(ModelToggle toggle)
    {
        if (Selection.Any(part => !part.Removed && !part.Attributes.Contains(toggle.Tag)))
            Apply(Tagged(toggle.Tag));
    }

    private State Tagged(string tag) => With(part => part.Removed || part.Attributes.Contains(tag) ? part : part with { Attributes = [.. part.Attributes, tag] });

    /// <summary> Takes a toggle off one part; one no part has left goes. </summary>
    public void TakeOff(DraftPart part, ModelToggle toggle)
    {
        var parts = _state.Parts.Select(other => other.Id == part.Id ? other with { Attributes = [.. other.Attributes.Where(tag => tag != toggle.Tag)] } : other).ToList();
        Apply(new State(parts, [.. Toggles.Where(other => other.Tag != toggle.Tag || parts.Any(left => left.Attributes.Contains(other.Tag)))]));
    }

    public void DeleteToggle(ModelToggle toggle)
        => Apply(new State([.. _state.Parts.Select(part => part.Attributes.Contains(toggle.Tag) ? part with { Attributes = [.. part.Attributes.Where(tag => tag != toggle.Tag)] } : part)],
            [.. Toggles.Where(other => other.Tag != toggle.Tag)]));

    public void SetOn(ModelToggle toggle, bool on)
        => Apply(_state with { Toggles = [.. Toggles.Select(other => other.Tag == toggle.Tag ? other with { On = on } : other)] });

    // ── What is written ──────────────────────────────────────────────────────

    /// <summary> The model's parts as they are saved. </summary>
    public IReadOnlyList<ModelPartWrite> Writes() => [.. _state.Parts.Where(part => !part.Removed).Select(part => Write(part, part.Attributes))];

    /// <summary> The toggles parts still have. </summary>
    public IReadOnlyList<ModelToggle> SavedToggles => [.. Toggles.Where(toggle => PartsOf(toggle).Any())];

    /// <summary>
    /// What the character shows: without hidden and removed parts, and without the new toggles' tags, as no option enables them yet. Null
    /// when that is the model as it is.
    /// </summary>
    public IReadOnlyList<ModelPartWrite>? PreviewWrites()
    {
        var fresh = Toggles.Where(toggle => toggle.New).Select(toggle => toggle.Tag).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<string> Tags(DraftPart part) => [.. part.Attributes.Where(tag => !fresh.Contains(tag))];
        var shown = _state.Parts.Where(part => !part.Removed && !Hidden(part)).ToList();
        if (shown.Count == _state.Parts.Count &&
            shown.All(part => Tags(part).ToHashSet().SetEquals(_first.Parts.First(first => first.Mesh == part.Mesh && first.Number == part.Number).Attributes)))
            return null;
        if (shown.Any(part => part.TriangleCount > 0))
            return [.. shown.Select(part => Write(part, Tags(part)))];
        // A model needs something to draw, so one triangle stays when every part is hidden.
        return Parts.FirstOrDefault() is { } last ? [Write(last with { Triangles = [last.Triangles?[0] ?? 0] }, Tags(last))] : null;
    }

    private static ModelPartWrite Write(DraftPart part, IReadOnlyList<string> attributes) => new(part.Mesh, part.Number, part.Triangles, attributes);
}
