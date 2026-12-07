using InstantEdit.Services.Materials;

namespace InstantEdit.Services.TextureEditor;

/// <summary> Compares a loaded texture's file name with the paths the edited texture may be loaded under. </summary>
internal static class TexturePathMatch
{
    /// <summary> Without Penumbra's "|collection|" prefix, with forward slashes and no leading slash. </summary>
    public static string Normalize(string fileName) => MaterialPathMatch.Normalize(fileName);

    /// <summary> Whether the name equals one of the paths, ignoring case; an empty name matches nothing. </summary>
    public static bool Matches(string handleFileName, IReadOnlyCollection<string> paths)
        => MaterialPathMatch.MatchesAny(handleFileName, paths);
}
