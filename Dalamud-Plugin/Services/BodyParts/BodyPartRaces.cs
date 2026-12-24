using System.Text.RegularExpressions;
using InstantEdit.Services.GameFiles;

namespace InstantEdit.Services.BodyParts;

/// <summary> Which bodies get body parts: grown player races, never Lalafell, children or other NPC bodies. </summary>
internal static partial class BodyPartRaces
{
    [GeneratedRegex(@"/model/c(?<race>\d{4})e\d{4}_[a-z]{3}\.mdl$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GearModel();

    /// <param name="race">A race code, of a character or of the race a model is made for.</param>
    public static bool Allowed(int race) => race is not (1101 or 1201) && race is > 0 and <= ushort.MaxValue && GameRaces.Find((ushort)race) is { Player: true };

    /// <summary> The race a gear model is made for, from its game path; null for another path. </summary>
    public static int? OfPath(string gamePath) => GearModel().Match(gamePath) is { Success: true } match ? int.Parse(match.Groups["race"].Value) : null;
}
