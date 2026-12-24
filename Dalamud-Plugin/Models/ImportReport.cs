namespace InstantEdit.Models;

/// <summary>
/// What Blender says of one import it ran, from the add-on's <c>/import/status</c> request: that it failed, or that it
/// went through, with the parts it couldn't read.
/// </summary>
public sealed record ImportReport(string ImportId, bool Failed, IReadOnlyList<string> SkippedParts, int SkippedPartCount)
{
    /// <summary> Sent with an import, so the add-on knows this plugin takes more than failures. </summary>
    public const string Capability = "instant-edit.import-report.v1";

    public const string FailedStatus = "failed";
    public const string ImportedStatus = "imported";
    public const string WarnedStatus = "imported_with_warnings";

    // What the add-on keeps to (MAX_REPORTED_* in Blender-Addon/instant_edit/server.py).
    public const int MaxSkippedParts = 32;
    public const int MaxPartNameLength = 64;
    private const int ShownParts = 8;

    public static bool IsStatus(string? status) => status is FailedStatus or ImportedStatus or WarnedStatus;

    public static ImportReport FailedImport(string importId) => new(importId, true, [], 0);

    /// <summary> The report of an import that went through, or null when it breaks the bounds or contradicts its status. </summary>
    public static ImportReport? Read(string importId, string status, IReadOnlyList<string?>? skippedParts, int skippedPartCount)
    {
        skippedParts ??= [];
        if (status != (skippedParts.Count > 0 ? WarnedStatus : ImportedStatus) || skippedParts.Count > MaxSkippedParts ||
            skippedPartCount < skippedParts.Count || (skippedPartCount > 0 && skippedParts.Count == 0) ||
            skippedParts.Any(part => string.IsNullOrWhiteSpace(part) || part.Length > MaxPartNameLength))
            return null;
        return new ImportReport(importId, false, skippedParts.Select(Clean).ToArray(), skippedPartCount);
    }

    /// <summary> What the user should know of the import, empty when it went through whole. </summary>
    public string Note
    {
        get
        {
            if (SkippedPartCount == 0)
                return string.Empty;
            var shown = SkippedParts.Take(ShownParts).ToArray();
            var more = SkippedPartCount - shown.Length;
            return $"Blender left out {(SkippedPartCount == 1 ? "1 part" : $"{SkippedPartCount} parts")} it couldn't read: " +
                   $"{string.Join(", ", shown)}{(more > 0 ? $" and {more} more" : "")}.";
        }
    }

    private static string Clean(string? text)
        => string.Concat(BridgeFailure.Safe(text, MaxPartNameLength).Select(c => char.IsControl(c) ? ' ' : c)).Trim();
}
