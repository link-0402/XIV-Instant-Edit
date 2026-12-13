using System.Text;
using InstantEdit.Services.PreviewMods;

namespace InstantEdit.Services.FaceAsymmetry;

/// <summary>
/// Which faces the automatic mode looks after. A face is its model's game path and the hash of its
/// source files: each one is checked once, and one whose preview the user discarded, or whose automatic
/// write was undone (in that write's collection), is left alone until Make asymmetric is pressed on it. Not thread-safe; the service locks around it. Dalamud-free.
/// </summary>
internal sealed class FaceAutomationState
{
    private readonly HashSet<string> _handled = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _leftAlone = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="leftAlone">Saved <see cref="LeftAloneKeys"/>: the "left alone" marks outlast a reload, the others don't.</param>
    public FaceAutomationState(IEnumerable<string>? leftAlone = null)
    {
        if (leftAlone is not null)
            _leftAlone.UnionWith(leftAlone.Where(key => !string.IsNullOrEmpty(key)));
    }

    /// <summary> The "left alone" marks, to save. </summary>
    public IReadOnlyList<string> LeftAloneKeys => _leftAlone.Order(StringComparer.OrdinalIgnoreCase).ToList();

    /// <param name="leftAloneAs">Other hashes a discard may have marked the face by: the hash of its skin's files, which
    /// keeps a discarded face alone whatever parts are ticked afterwards, and the one older discards used.</param>
    public bool ShouldRun(string modelPath, string sourceHash, params string[] leftAloneAs)
    {
        var key = Key(modelPath, sourceHash);
        return !_handled.Contains(key) && !_leftAlone.Contains(key) && !leftAloneAs.Any(hash => IsLeftAlone(modelPath, hash));
    }

    /// <summary> Whether the user's discard left the face alone under this hash; marks saved before the hash covered textures used the model's and material's only. </summary>
    public bool IsLeftAlone(string modelPath, string sourceHash) => _leftAlone.Contains(Key(modelPath, sourceHash));

    /// <summary> The face was checked and needs nothing more: found asymmetric or unsupported, or failed. </summary>
    public void Handled(string modelPath, string sourceHash) => _handled.Add(Key(modelPath, sourceHash));

    /// <summary>
    /// The user discarded the face's preview, or the automatic mode wrote the face (so undoing that write leaves it alone; marked
    /// <see cref="InCollection"/>). True when the mark is new.
    /// </summary>
    public bool LeftAlone(string modelPath, string sourceHash) => _leftAlone.Add(Key(modelPath, sourceHash));

    /// <summary>
    /// A hash that holds only in one Penumbra collection: an automatic write's fix mod may be enabled in that collection alone, so
    /// the same files drawn through another collection are still another face. <see cref="Cleared"/> removes it with the rest.
    /// </summary>
    public static string InCollection(string sourceHash, Guid collection) => sourceHash + "@" + collection.ToString("N");

    /// <summary>
    /// Forgets every mark of the model, whatever its files: Make asymmetric was pressed on it, or its
    /// preview went with a mod change. True when a "left alone" mark went.
    /// </summary>
    public bool Cleared(string modelPath)
    {
        var prefix = PathRules.NormalizeGamePath(modelPath) + "\n";
        _handled.RemoveWhere(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return _leftAlone.RemoveWhere(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    /// <summary> Whether a mod setting change can change the preview's face: the mod is one of its sources, or maps the face's model or material. </summary>
    public static bool Relevant(string changedMod, IReadOnlyCollection<string> previewSourceMods, bool modMapsFacePaths)
        => modMapsFacePaths || previewSourceMods.Contains(changedMod, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The face's source hash from its model's, main material's and that material's textures' sources, in that
    /// order. Mod files only, when one of them is a mod file, so a game-data file added beside a mod file doesn't
    /// change it. A preview keeps the hash of the skin's files it was made from, which a discard marks; older previews
    /// read it from their model and material records.
    /// Parts other than the skin alone are part of the hash: the same files with other parts ticked are another face
    /// to look at, also when the newly ticked part's files are game data, which the hash leaves out.
    /// </summary>
    public static string SourceHash(IEnumerable<PreviewSource> files, FaceParts parts = FaceParts.Skin)
    {
        var distinct = files.DistinctBy(file => PathRules.NormalizeGamePath(file.GamePath) + "\n" + file.ActualPath, StringComparer.OrdinalIgnoreCase).ToList();
        var mods = distinct.Where(file => file.IsModFile).ToList();
        var hashes = (mods.Count > 0 ? mods : distinct).Select(file => file.Sha256);
        if (parts != FaceParts.Skin)
            hashes = hashes.Append("parts " + (int)parts);
        return PreviewSource.Hash(Encoding.UTF8.GetBytes(string.Join("\n", hashes)));
    }

    private static string Key(string modelPath, string sourceHash) => PathRules.NormalizeGamePath(modelPath) + "\n" + sourceHash;
}
