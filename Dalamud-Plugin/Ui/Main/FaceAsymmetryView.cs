using System.Text.RegularExpressions;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.FaceAsymmetry;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.PreviewMods;

namespace InstantEdit.Ui.Main;

internal enum FaceCardState { NoFace, Ready, Working, Asymmetric, Unsupported, Preview, ConfirmApply }

/// <summary> What the Make face asymmetric card shows. No ImGui or Dalamud dependencies. </summary>
internal static partial class FaceAsymmetryView
{
    public const string UnsupportedDefault = "The face's UV map isn't mirrored at the centre, so it can't be split.";

    /// <summary> The card's state: no face wins over everything, then a running step, then the preview, then the last check. </summary>
    public static FaceCardState State(bool hasFace, bool busy, FaceCheck? last, bool hasPreview, bool confirming)
    {
        if (!hasFace)
            return FaceCardState.NoFace;
        if (busy)
            return FaceCardState.Working;
        if (hasPreview)
            return confirming ? FaceCardState.ConfirmApply : FaceCardState.Preview;
        return last?.Kind switch
        {
            FaceCheckKind.Asymmetric => FaceCardState.Asymmetric,
            FaceCheckKind.Unsupported => FaceCardState.Unsupported,
            _ => FaceCardState.Ready,
        };
    }

    /// <summary> "c0801 f0002 face · Face Mod": the race and face from the model path, and where the model comes from. </summary>
    public static string FaceLine(string modelGamePath, string? modName)
    {
        var source = string.IsNullOrEmpty(modName) ? "game data" : modName;
        var path = PathRules.NormalizeGamePath(modelGamePath);
        var match = FacePath().Match(path);
        var face = match.Success ? $"{match.Groups[1].Value} {match.Groups[2].Value} face" : path[(path.LastIndexOf('/') + 1)..];
        return $"{face} · {source}";
    }

    public static string PreviewLine(PreviewMod preview) => $"Preview mod {preview.ModDirectory} is active in {preview.CollectionName}.";

    public static string UnsupportedLine(FaceCheck check) => check.Reason.Length > 0 ? check.Reason : UnsupportedDefault;

    /// <summary>
    /// Whether a check or error belongs to the face drawn now: its face is unknown (null), or the drawn
    /// model has its game path and, unless it stands for any file there, resolves to its file.
    /// </summary>
    public static bool ForFace(FaceKey? owner, string? modelGamePath, string? actualPath)
    {
        if (owner is null)
            return true;
        return modelGamePath is not null &&
               string.Equals(PathRules.NormalizeGamePath(owner.ModelPath), PathRules.NormalizeGamePath(modelGamePath), StringComparison.OrdinalIgnoreCase) &&
               (owner.ActualPath is null || string.Equals(owner.ActualPath, actualPath, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary> The parts the card's ticks ask for. </summary>
    public static FaceParts Parts(bool skin, bool brows) => (skin ? FaceParts.Skin : FaceParts.None) | (brows ? FaceParts.Brows : FaceParts.None);

    /// <summary> Whether a check shows on the card: it is for the face drawn now (<see cref="ForFace"/>) and looked at the parts ticked now. </summary>
    public static bool ShowsCheck(FaceCheckResult check, FaceParts ticked, string? modelGamePath, string? actualPath)
        => check.Parts == ticked && ForFace(check.Face, modelGamePath, actualPath);

    /// <summary>
    /// What applying writes, per mod: "Face Mod: writes the face model and adds the face material", "Face Mod: writes
    /// the face model and adds the brows material", "Face Mod: adds 3 new textures", "Skin Mod: writes 3 textures", and
    /// one line for files that go into the new mod. Each record's source is where it lands; a new file is added, a
    /// changed one written, an unchanged one (a split face's model) left out.
    /// </summary>
    public static IReadOnlyList<string> ApplyLines(PreviewMod preview)
    {
        var lines = new List<string>();
        var files = preview.Files.Where(f => f.NewFile || !string.Equals(f.PreviewSha256, f.Source.Sha256, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var mod in files.Where(f => f.Source.IsModFile).GroupBy(f => f.Source.ModDirectory, StringComparer.OrdinalIgnoreCase))
        {
            var name = mod.First().Source.ModName;
            var faceFiles = mod.Where(f => f.Kind == FaceAsymmetryPlanner.ModelKind || FaceAsymmetryPlanner.IsMaterialKind(f.Kind)).ToList();
            string? Part(string verb, bool newFile)
            {
                var group = faceFiles.Where(f => f.NewFile == newFile).ToList();
                var names = new List<string>();
                var face = group.Where(f => f.Kind != FaceAsymmetryPlanner.BrowsMaterialKind)
                    .Select(f => f.Kind == FaceAsymmetryPlanner.ModelKind ? "model" : "material").Distinct().ToList();
                if (face.Count > 0)
                    names.Add("the face " + string.Join(" and ", face));
                var brows = group.Count(f => f.Kind == FaceAsymmetryPlanner.BrowsMaterialKind);
                if (brows > 0)
                    names.Add(brows == 1 ? "the brows material" : $"{brows} brows materials");
                return names.Count == 0 ? null : $"{verb} {string.Join(" and ", names)}";
            }
            var parts = new[] { Part("writes", false), Part("adds", true) }.OfType<string>().ToList();
            if (parts.Count > 0)
                lines.Add($"{name}: {string.Join(" and ", parts)}");
            var textures = mod.Where(f => f.Kind != FaceAsymmetryPlanner.ModelKind && !FaceAsymmetryPlanner.IsMaterialKind(f.Kind)).ToList();
            var added = textures.Count(f => f.NewFile);
            if (added > 0)
                lines.Add(added == 1 ? $"{name}: adds 1 new texture" : $"{name}: adds {added} new textures");
            var written = textures.Count - added;
            if (written > 0)
                lines.Add(written == 1 ? $"{name}: writes 1 texture" : $"{name}: writes {written} textures");
        }
        if (files.Any(f => !f.Source.IsModFile))
            lines.Add("Game data: goes into " + FaceAsymmetryService.FixModName);
        return lines;
    }

    [GeneratedRegex(@"chara/human/(c\d{4})/obj/face/(f\d{4})/", RegexOptions.IgnoreCase)]
    private static partial Regex FacePath();
}
