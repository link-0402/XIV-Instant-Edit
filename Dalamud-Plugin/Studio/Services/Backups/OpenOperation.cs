using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace InstantEdit.Studio.Services.Backups;

/// <summary>
/// The file that names what a running operation has kept, mod-backups/open/&lt;id&gt;.jsonl in the cache: the operation, then a line per
/// change of its file list. It is held open while the operation runs and deleted when it ends, so one nobody holds is what a crash cut off
/// (<see cref="ModBackupStore.RecoverInterrupted"/>). An operation dropped without being disposed takes its file with it when it is collected.
/// </summary>
internal sealed class OpenOperation : IDisposable
{
    public const string FolderName = "open";

    /// <summary>One change of an operation's file list: a file as it is listed now, or one taken off it again.</summary>
    public sealed record Line(BackupFile? File, string? Forgot = null);

    private static readonly JsonSerializerOptions JsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly string _path;
    private readonly SafeFileHandle _handle;
    private long _length;

    private OpenOperation(string path, SafeFileHandle handle)
    {
        _path   = path;
        _handle = handle;
    }

    ~OpenOperation() => End();

    public static OpenOperation Create(string cacheRoot, BackupEntry entry)
    {
        var folder = FolderIn(cacheRoot);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{entry.Id:N}.jsonl");
        // Others may read it (Expire), but not write, move or delete it.
        var open = new OpenOperation(path, File.OpenHandle(path, FileMode.Create, FileAccess.Write, FileShare.Read));
        try
        {
            open.Append(JsonSerializer.Serialize(entry, JsonOptions));
            return open;
        }
        catch
        {
            open.Dispose();
            throw;
        }
    }

    /// <summary>Adds a line; it is with the system when this returns, so a crash of the game doesn't lose it.</summary>
    public void Write(Line line) => Append(JsonSerializer.Serialize(line, JsonOptions));

    private void Append(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        RandomAccess.Write(_handle, bytes, _length);
        _length += bytes.Length;
    }

    public void Dispose()
    {
        End();
        GC.SuppressFinalize(this);
    }

    private void End()
    {
        if (_handle.IsClosed)
            return;
        // Emptied first: one that can't be deleted, or is found before it is, has nothing to recover.
        try { RandomAccess.SetLength(_handle, 0); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _handle.Dispose();
        try { File.Delete(_path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The files of the operations that run or were cut off, oldest first.</summary>
    public static IReadOnlyList<string> Files(string cacheRoot)
    {
        var folder = new DirectoryInfo(FolderIn(cacheRoot));
        return folder.Exists ? folder.EnumerateFiles("*.jsonl").OrderBy(file => file.LastWriteTimeUtc).Select(file => file.FullName).ToArray() : [];
    }

    /// <summary>The operation in a file with the files it listed last, or null when it was cut off before it kept any. A line cut off is left out.</summary>
    public static BackupEntry? Read(Stream stream)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        BackupEntry? entry = null;
        while (reader.ReadLine() is { } text)
        {
            try
            {
                if (entry is null)
                {
                    if (JsonSerializer.Deserialize<BackupEntry>(text, JsonOptions) is not { ModFolder: not null, Files: not null } start)
                        return null;
                    entry = start;
                }
                else if (JsonSerializer.Deserialize<Line>(text, JsonOptions) is { } line)
                {
                    var relPath = line.File?.RelPath ?? line.Forgot;
                    entry.Files.RemoveAll(file => string.Equals(file.RelPath, relPath, StringComparison.OrdinalIgnoreCase));
                    if (line.File is { } file)
                        entry.Files.Add(file);
                }
            }
            catch (JsonException)
            {
                if (entry is null)
                    return null;
            }
        }
        return entry;
    }

    /// <summary>The kept copies those operations need, or null when one can't be read.</summary>
    public static IReadOnlyList<string>? CopiesNeeded(string cacheRoot)
    {
        try
        {
            var needed = new List<string>();
            foreach (var path in Files(cacheRoot))
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    needed.AddRange((Read(stream)?.Files ?? []).Select(file => file.ShaBefore).OfType<string>());
                }
                catch (FileNotFoundException) { }   // it ended meanwhile
            }
            return needed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string FolderIn(string cacheRoot) => Path.Combine(cacheRoot, ModBackupStore.FolderName, FolderName);
}
