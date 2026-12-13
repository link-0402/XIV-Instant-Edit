using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace InstantEdit.Studio.Services.Backups;

/// <summary>Deleting files the game or another program may be holding: a few tries with growing pauses, each under <see cref="Project.ModFiles.Gate"/>.</summary>
internal static class FileRetry
{
    /// <summary>Deletes a file; false when it is still locked after the last try. A missing file counts as deleted.</summary>
    public static async Task<bool> DeleteAsync(string path, CancellationToken token, int attempts = 5)
    {
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                // Under the mod files' lock, like every other write into a mod.
                lock (Project.ModFiles.Gate)
                {
                    if (!File.Exists(path))
                        return true;
                    File.Delete(path);
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i + 1 >= attempts)
                    return false;
                await Task.Delay(100 * (1 << i), token).ConfigureAwait(false);
            }
        }
        return !File.Exists(path);
    }

    /// <summary>Whether a file operation failed because another program has the file open (a sharing or lock violation, or access refused).</summary>
    public static bool IsLock(Exception ex)
        => ex is UnauthorizedAccessException
        || ex is IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) }
        || ex is IOException { InnerException: UnauthorizedAccessException or IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) } };

    /// <summary>
    /// Runs <paramref name="action"/> until it gets past a lock: waits of 50 ms doubling up to about 2 s, each taken from
    /// <paramref name="budget"/>. False once the file is still held after the last wait, or at once when the budget is spent.
    /// <paramref name="firstLock"/> hears of the first lock. Any other failure is thrown.
    /// </summary>
    public static async Task<bool> RetryLockedAsync(Action action, LockBudget budget, CancellationToken token, Action? firstLock = null)
    {
        var wait = 50;
        var locked = false;
        while (true)
        {
            try
            {
                action();
                return true;
            }
            catch (Exception ex) when (IsLock(ex))
            {
                if (!locked)
                {
                    locked = true;
                    firstLock?.Invoke();
                }
                if (wait > 2000 || budget.Take(wait) is not { } delay)
                    return false;
                await Task.Delay(delay, token).ConfigureAwait(false);
                wait *= 2;
            }
        }
    }

    /// <summary>Removes the empty folders under <paramref name="root"/>, deepest first.</summary>
    public static void DeleteEmptyDirectories(string root)
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(p => p.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(directory).Any())
                        Directory.Delete(directory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// How long one operation waits, in all, for files other programs hold open (a sync plugin hashing a file it just saw
/// change, say). Once it is spent, a held file is given up on at once. Thread-safe.
/// </summary>
internal sealed class LockBudget
{
    private readonly Lock _lock = new();
    private TimeSpan _left;

    public LockBudget(TimeSpan total) => _left = total;

    /// <summary>What a clean-up waits by default.</summary>
    public static LockBudget Standard() => new(TimeSpan.FromSeconds(15));

    /// <summary>Takes up to <paramref name="milliseconds"/> from what is left; null when nothing is left.</summary>
    public TimeSpan? Take(int milliseconds)
    {
        lock (_lock)
        {
            if (_left <= TimeSpan.Zero)
                return null;
            var wait = TimeSpan.FromMilliseconds(Math.Min(milliseconds, _left.TotalMilliseconds));
            _left -= wait;
            return wait;
        }
    }
}
