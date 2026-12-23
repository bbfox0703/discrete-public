// RecycleBinPolicy.cs — reads the Recycle Bin's own settings to tell whether a
// delete on a volume would really be undoable. No registry access here: the
// values are parameters, so every combination is unit-testable.
//
// The settings have to be asked because the shell does not say: on a volume whose
// bin is switched off, SHQueryRecycleBin still answers S_OK and SHFileOperation
// with FOF_ALLOWUNDO destroys the file and returns success.

namespace UnityDumpUI.Core.Platform;

public static class RecycleBinPolicy
{
    /// <summary>Under HKLM and HKCU: the Explorer policies.</summary>
    public const string PoliciesKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    /// <summary>Under HKCU: the Recycle Bin settings.</summary>
    public const string BitBucketKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket";

    /// <summary>
    /// True when deletes on the volume bypass the Recycle Bin. A null value is one that
    /// is absent, which Windows reads as "bin enabled"; a volume whose identity could not
    /// be resolved is <paramref name="volumeKnown"/> = false and counts as disabled.
    /// </summary>
    public static bool IsDisabled(
        int? machineNoRecycleFiles, int? userNoRecycleFiles,
        int? useGlobalSettings, int? globalNukeOnDelete,
        bool volumeKnown, int? volumeNukeOnDelete)
    {
        if (machineNoRecycleFiles == 1 || userNoRecycleFiles == 1) return true;
        // Explorer ignores the per-volume values while the global switch is on.
        if (useGlobalSettings == 1) return globalNukeOnDelete == 1;
        return !volumeKnown || volumeNukeOnDelete == 1;
    }

    /// <summary>
    /// True when a file of this size fits the bin. The shell destroys a larger one and
    /// still returns success. A null <paramref name="maxCapacityMb"/> is an absent
    /// setting: the Windows default, a share of the volume.
    /// </summary>
    public static bool Fits(long fileBytes, int? maxCapacityMb) =>
        maxCapacityMb is not { } mb || fileBytes <= (long)(uint)mb * 1024 * 1024;

    /// <summary>The <c>{guid}</c> in a <c>\\?\Volume{guid}\</c> name, or null.</summary>
    public static string? VolumeGuid(string? volumeName)
    {
        if (volumeName is null) return null;
        int open = volumeName.IndexOf('{');
        int close = open < 0 ? -1 : volumeName.IndexOf('}', open);
        return close < 0 ? null : volumeName[open..(close + 1)];
    }
}
