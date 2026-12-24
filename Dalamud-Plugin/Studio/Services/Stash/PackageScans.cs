using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace InstantEdit.Studio.Services.Stash;

/// <summary>Packages scanned one after another: a scan of each that could be read, and the others with why not.</summary>
internal sealed record PackageScans<T>(IReadOnlyList<T> Read, IReadOnlyList<(string Path, Exception Error)> Failed)
{
    /// <summary>Scans each package in turn, on the worker; the progress line names the package when there are several. Stopping it throws.</summary>
    public static PackageScans<T> Of(IReadOnlyList<string> paths, Func<string, Action<string>, CancellationToken, T> scan, Action<string> progress,
        CancellationToken cancel)
    {
        var read = new List<T>();
        var failed = new List<(string, Exception)>();
        for (int i = 0; i < paths.Count; i++)
        {
            var prefix = paths.Count > 1 ? $"{Path.GetFileName(paths[i])} ({i + 1} of {paths.Count}): " : string.Empty;
            try
            {
                read.Add(scan(paths[i], s => progress(prefix + s), cancel));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed.Add((paths[i], ex));
            }
        }
        return new(read, failed);
    }

    /// <summary>The packages that could not be read, by name, with the reason for a single one; empty when all were.</summary>
    public string Problem => Failed.Count switch
    {
        0 => string.Empty,
        1 => $"Could not read {Path.GetFileName(Failed[0].Path)}: {Failed[0].Error.Message}",
        _ => $"Could not read {Failed.Count} packages: {string.Join(", ", Failed.Select(f => Path.GetFileName(f.Path)))}",
    };
}
