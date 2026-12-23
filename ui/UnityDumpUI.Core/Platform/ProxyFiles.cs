// ProxyFiles.cs — the names of the files a proxy deployment puts in a game
// folder, shared by the installer and the leftover cleanup.

using System;
using System.Collections.Generic;

namespace UnityDumpUI.Core.Platform;

public static class ProxyFiles
{
    // The proxy names are what a game looks up at startup, so they cannot be renamed.
    public const string VersionDll = "version.dll";
    public const string WinmmDll   = "winmm.dll";
    public const string MonoDll    = "Discrete-Mono.dll";
    public const string Il2cppDll  = "Discrete-IL2CPP.dll";

    public static IReadOnlyList<string> All { get; } = new[] { VersionDll, WinmmDll, MonoDll, Il2cppDll };

    // An install writes "<dll>.discrete.tmp" and parks what it replaces as
    // "<dll>.discrete.bak". A DLL a running game has mapped can be renamed but
    // not deleted, so a backup may have to stay behind until the game is closed.
    public const string StagedSuffix = ".discrete.tmp";
    public const string BackupSuffix = ".discrete.bak";

    /// <summary>The Nth backup name of <paramref name="path"/>, for when the plain one is taken.</summary>
    public static string NumberedBackup(string path, int n) => $"{path}.discrete.{n}.bak";

    /// <summary>
    /// True for a name an install stages or parks under. Ownership goes by the name
    /// alone: a half-written staged copy has no version resource left to read.
    /// </summary>
    public static bool IsStagedOrParked(string fileName)
    {
        foreach (string dll in All)
        {
            if (!fileName.StartsWith(dll, StringComparison.OrdinalIgnoreCase)) continue;
            string rest = fileName[dll.Length..];
            if (rest.Equals(StagedSuffix, StringComparison.OrdinalIgnoreCase) ||
                rest.Equals(BackupSuffix, StringComparison.OrdinalIgnoreCase)) return true;

            const string head = ".discrete.", tail = ".bak";
            if (rest.Length > head.Length + tail.Length &&
                rest.StartsWith(head, StringComparison.OrdinalIgnoreCase) &&
                rest.EndsWith(tail, StringComparison.OrdinalIgnoreCase) &&
                uint.TryParse(rest.AsSpan(head.Length, rest.Length - head.Length - tail.Length),
                              System.Globalization.NumberStyles.None,
                              System.Globalization.CultureInfo.InvariantCulture, out _)) return true;
        }
        return false;
    }

    /// <summary>True when <paramref name="fileName"/> is one of the DLL names we deploy. The
    /// proxy names are shared with other tools, so this alone does not make a file ours.</summary>
    public static bool IsDeployedName(string fileName)
    {
        foreach (string dll in All)
            if (fileName.Equals(dll, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
