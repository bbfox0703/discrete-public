// DllDirBreadcrumb.cs — tell Cheat Engine's scripts where DiscreteUI's backend
// DLLs are.
//
// A cheat-table script cannot ask CE which folder its own .CT came from, so
// discrete_utils.lua reads this file: %LOCALAPPDATA%\discrete\dll-dir.txt, UTF-8
// without a BOM, one absolute folder path. The DLL folder's own name may hold any
// character, being only the file's content. The path OF the file is under the
// user's profile: Lua's io.open reads it when the ANSI code page can hold that
// path, and the script goes through CE's UTF-8 file functions when it cannot.

using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace UnityDumpUI.Core.Services;

public static class DllDirBreadcrumb
{
    /// <summary>File name under the app-data folder; discrete_utils.lua names it too.</summary>
    public const string FileName = "dll-dir.txt";

    /// <summary>The folder of the running executable. Not AppContext.BaseDirectory, which
    /// is a per-launch temp folder in a self-extracting build.</summary>
    public static string? ExecutableDirectory() =>
        Environment.ProcessPath is { Length: > 0 } exe ? Path.GetDirectoryName(exe) : null;

    /// <summary>
    /// Record <paramref name="dllDir"/> when it holds a backend DLL. A folder without one
    /// (a development build) leaves the recorded folder alone. The file is replaced in one
    /// step, so a reader never sees half of it. Best effort: returns whether the file names
    /// the folder now, and never throws.
    /// </summary>
    /// <param name="dllDir">The folder the backend DLLs are in.</param>
    /// <param name="localAppDataOverride">Tests: stands in for %LOCALAPPDATA%.</param>
    public static bool Write(string? dllDir, string? localAppDataOverride = null)
    {
        try
        {
            if (string.IsNullOrEmpty(dllDir) || !HoldsBackendDll(dllDir)) return false;
            string local = localAppDataOverride
                ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appDir = Path.Combine(local, Constants.AppDataFolderName);
            string path = Path.Combine(appDir, FileName);
            string content = Path.GetFullPath(dllDir) + "\n";
            if (File.Exists(path) && File.ReadAllText(path) == content) return true;

            Directory.CreateDirectory(appDir);
            string temp = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
            try
            {
                File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool HoldsBackendDll(string dir) =>
        File.Exists(Path.Combine(dir, "Discrete-Mono.dll"))
        || File.Exists(Path.Combine(dir, "Discrete-IL2CPP.dll"));
}
