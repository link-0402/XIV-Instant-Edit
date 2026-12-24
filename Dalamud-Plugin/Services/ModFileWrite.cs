namespace InstantEdit.Services;

/// <summary>
/// Replaces a file of a mod by writing a temporary one into its folder and moving it into place, so the mod never holds half a file.
/// The callers check the path, make the folder and hold the mod files' gate.
/// </summary>
internal static class ModFileWrite
{
    /// <summary>For the regression suites: hears of each file step before it runs ("write", "move" or "delete", and the file) and may throw.</summary>
    internal static Action<string, string>? StepForRegression;

    /// <summary>Writes <paramref name="bytes"/> to <paramref name="target"/>; with <paramref name="flush"/> they are on disk before the move (<see cref="DurableFile"/>).</summary>
    internal static void Replace(string target, byte[] bytes, bool overwrite = true, bool flush = false)
        => Replace(target, overwrite, temporary =>
        {
            if (flush)
                DurableFile.WriteAllBytes(temporary, bytes);
            else
                File.WriteAllBytes(temporary, bytes);
        });

    /// <summary>Writes a copy of <paramref name="source"/> to <paramref name="target"/>.</summary>
    internal static void ReplaceWithCopy(string source, string target)
        => Replace(target, true, temporary => File.Copy(source, temporary, false));

    private static void Replace(string target, bool overwrite, Action<string> write)
    {
        LeftoverTemps.SweepOnce(Path.GetDirectoryName(target));
        var temporary = Path.Combine(Path.GetDirectoryName(target) ?? string.Empty, $".instant-edit-{Guid.NewGuid():N}.tmp");
        try
        {
            Step("write", target);
            write(temporary);
            Move(temporary, target, overwrite);
        }
        finally
        {
            if (File.Exists(temporary))
                Delete(temporary);
        }
    }

    internal static void Move(string temporary, string target, bool overwrite)
    {
        Step("move", target);
        File.Move(temporary, target, overwrite);
    }

    internal static void Delete(string path)
    {
        Step("delete", path);
        File.Delete(path);
    }

    /// <summary>Deletes a file; false when something holds it or it can't be deleted.</summary>
    internal static bool TryDelete(string path)
    {
        try
        {
            Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Announces a step a caller takes itself.</summary>
    internal static void Step(string kind, string path) => StepForRegression?.Invoke(kind, path);
}
