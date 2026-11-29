// WindowsGamePipeDiscovery.cs — concrete IGamePipeDiscovery for Windows.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityDumpUI.Core.Platform;

namespace UnityDumpUI.Platform;

public sealed class WindowsGamePipeDiscovery : IGamePipeDiscovery
{
    private const string PipeRoot = @"\\.\pipe\";

    public IReadOnlyList<string> ListPipeNames()
    {
        var names = new List<string>();
        // A pipe name may hold characters no file name can, so it is cut off the path
        // by length and not parsed as one.
        foreach (string path in Directory.EnumerateFileSystemEntries(PipeRoot))
            names.Add(path.StartsWith(PipeRoot, StringComparison.OrdinalIgnoreCase) ? path[PipeRoot.Length..] : path);
        return names;
    }

    public GameProcessInfo? Describe(int pid)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
        using (process)
        {
            string name;
            try { name = process.ProcessName + ".exe"; }
            catch (InvalidOperationException) { return null; }
            string? title = null;
            try { title = process.MainWindowTitle; }
            catch { /* protected, or gone meanwhile: the name is enough */ }
            return new GameProcessInfo(name, string.IsNullOrWhiteSpace(title) ? null : title);
        }
    }
}
