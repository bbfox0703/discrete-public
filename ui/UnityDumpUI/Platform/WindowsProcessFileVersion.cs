// WindowsProcessFileVersion.cs — the file version of a running program.

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UnityDumpUI.Platform;

internal static unsafe partial class WindowsProcessFileVersion
{
    // Enough for the path, and granted for a process of a higher integrity level too, where
    // Process.MainModule is refused.
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int  MaxPath = 32_768;

    /// <summary>Null when the process is gone, may not be asked, or its file has no version.</summary>
    internal static Version? Of(uint processId)
    {
        try
        {
            using SafeProcessHandle process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
            if (process.IsInvalid) return null;
            char[] path = new char[MaxPath];
            uint length = MaxPath;
            fixed (char* buffer = path)
                if (!QueryFullProcessImageName(process, 0, buffer, ref length)) return null;
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(new string(path, 0, (int)length));
            return info.FileVersion is null
                ? null : new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageName(
        SafeProcessHandle process, uint flags, char* path, ref uint length);
}
