// StateFile.cs — how the small text files that hold user state are written and found again.

using System.Collections.Generic;
using System.IO;

namespace UnityDumpUI.Core.Services;

/// <summary>Write-then-replace for a state file: a write in place truncates first, so a
/// crash or a full disk half way leaves a cut-off file.</summary>
public static class StateFile
{
    private const string TempSuffix   = ".tmp";
    private const string BackupSuffix = ".bak";

    /// <summary>The file to read for <paramref name="path"/>: its backup when the file itself
    /// is not there, null when neither is. <see cref="File.Replace(string, string, string, bool)"/>
    /// renames the old file to the backup before the new one takes the name, and when it ends in
    /// between, what the user saved is in the backup. A file deleted by hand looks the same, so
    /// starting over means to delete the backup too: old data that comes back is a smaller harm
    /// than data that is gone.</summary>
    public static string? Find(string path)
    {
        if (File.Exists(path)) return path;
        string backup = path + BackupSuffix;
        return File.Exists(backup) ? backup : null;
    }

    /// <summary>Replace the file with <paramref name="lines"/>, its folder created when needed.
    /// Throws what the file system throws; the old content is then still what
    /// <see cref="Find"/> gives, and no temp file is left.</summary>
    /// <param name="keepBackup">Keep the previous file as <c>.bak</c>.</param>
    public static void WriteAllLines(string path, IEnumerable<string> lines, bool keepBackup)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = path + TempSuffix;
        try
        {
            File.WriteAllLines(temp, lines);
            if (keepBackup && File.Exists(path)) File.Replace(temp, path, path + BackupSuffix, ignoreMetadataErrors: true);
            else                                 File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { /* the next save overwrites it */ }
            throw;
        }
    }
}
