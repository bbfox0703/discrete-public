// WindowsRecycleBin.cs — move a file to the Recycle Bin, or refuse.
//
// AOT-safe: LibraryImport source generators, blittable structs.

using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using UnityDumpUI.Core.Platform;

namespace UnityDumpUI.Platform;

internal static partial class WindowsRecycleBin
{
    /// <summary>
    /// True when a file deleted at <paramref name="path"/> would land in the Recycle
    /// Bin. The volume is resolved by the file system, not from the drive letter: a
    /// volume can be mounted in a folder of another drive.
    /// </summary>
    public static bool IsAvailableFor(string path) => WouldRecycle(path, fileBytes: 0);

    private static bool WouldRecycle(string path, long fileBytes)
    {
        try
        {
            char[] root = new char[1024];
            if (!GetVolumePathNameW(Path.GetFullPath(path), root, root.Length)) return false;
            string volumeRoot = Terminated(root);
            if (GetDriveTypeW(volumeRoot) != DriveFixed) return false;

            char[] name = new char[64];
            string? guid = GetVolumeNameForVolumeMountPointW(volumeRoot, name, name.Length)
                ? RecycleBinPolicy.VolumeGuid(Terminated(name)) : null;
            const string bin = RecycleBinPolicy.BitBucketKey, policies = RecycleBinPolicy.PoliciesKey;
            string? volumeKey = guid is null ? null : bin + @"\Volume\" + guid;
            int? useGlobal = ReadDword(Registry.CurrentUser, bin, "UseGlobalSettings");
            if (RecycleBinPolicy.IsDisabled(
                    ReadDword(Registry.LocalMachine, policies, "NoRecycleFiles"),
                    ReadDword(Registry.CurrentUser,  policies, "NoRecycleFiles"),
                    useGlobal,
                    ReadDword(Registry.CurrentUser,  bin, "NukeOnDelete"),
                    volumeKnown: volumeKey is not null,
                    volumeKey is null ? null : ReadDword(Registry.CurrentUser, volumeKey, "NukeOnDelete")))
                return false;

            string? sizeKey = useGlobal == 1 ? bin : volumeKey;
            if (sizeKey is not null &&
                !RecycleBinPolicy.Fits(fileBytes, ReadDword(Registry.CurrentUser, sizeKey, "MaxCapacity")))
                return false;

            var info = new ShQueryRbInfo { cbSize = Marshal.SizeOf<ShQueryRbInfo>() };
            return SHQueryRecycleBinW(volumeRoot, ref info) == 0;
        }
        catch
        {
            return false;   // cannot tell → no promise that a delete is undoable
        }
    }

    /// <summary>Move one file to the Recycle Bin. False when it is still there or the
    /// volume has no working bin or one too small for it; never falls back to a permanent delete.</summary>
    public static unsafe bool MoveFile(string path)
    {
        string full = Path.GetFullPath(path);
        if (!File.Exists(full) || !WouldRecycle(full, new FileInfo(full).Length)) return false;

        // pFrom is a list of strings that ends with an empty one.
        fixed (char* from = full + "\0")
        {
            var op = new ShFileOpStruct
            {
                wFunc  = FoDelete,
                pFrom  = from,
                fFlags = FofAllowUndo | FofNoConfirmation | FofNoErrorUi | FofSilent,
            };
            return SHFileOperationW(ref op) == 0 && op.fAnyOperationsAborted == 0 && !File.Exists(full);
        }
    }

    private static string Terminated(char[] buffer)
    {
        int end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? buffer.Length : end);
    }

    // A key that exists but cannot be read throws, which IsAvailableFor turns into "no bin".
    private static int? ReadDword(RegistryKey hive, string subKey, string valueName)
    {
        using RegistryKey? key = hive.OpenSubKey(subKey);
        return key?.GetValue(valueName) as int?;
    }

    private const uint   DriveFixed        = 3;
    private const uint   FoDelete          = 3;
    private const ushort FofSilent         = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo      = 0x0040;
    private const ushort FofNoErrorUi      = 0x0400;

    // SHFILEOPSTRUCTW with the 64-bit packing (the 32-bit one is 1-byte packed); the UI is win-x64.
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint   wFunc;
        public char*  pFrom;
        public char*  pTo;
        public ushort fFlags;
        public int    fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public char*  lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public int  cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHFileOperationW(ref ShFileOpStruct op);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHQueryRecycleBinW(string rootPath, ref ShQueryRbInfo info);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetDriveTypeW(string rootPath);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathNameW(string fileName, [Out] char[] volumePathName, int length);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeNameForVolumeMountPointW(string mountPoint, [Out] char[] volumeName, int length);
}
