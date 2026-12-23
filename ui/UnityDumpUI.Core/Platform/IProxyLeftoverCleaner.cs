// IProxyLeftoverCleaner.cs — finds and removes the proxy + backend DLLs that
// stay behind when a game is uninstalled. Steam does not delete files it did
// not install, so our DLLs keep the game's folder alive, and with the .exe gone
// neither the game scan nor the uninstaller can reach them.

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Platform;

/// <summary>
/// One game folder that still holds our files. The file list and
/// <see cref="RemovesFolder"/> are also the limit of what a removal may touch.
/// </summary>
/// <param name="Folder">Full path of the game folder.</param>
/// <param name="FileNames">Names of our files in it.</param>
/// <param name="FileVersion">Version of the first file that has one, or null.</param>
/// <param name="RemovesFolder">Nothing else is in the folder, so it can go too.</param>
/// <param name="BlockedReason">Why nothing may be removed, or null when it may.</param>
/// <param name="Note">What stays behind and why, or null.</param>
public sealed record ProxyLeftover(
    string Folder,
    IReadOnlyList<string> FileNames,
    string? FileVersion,
    bool RemovesFolder,
    string? BlockedReason,
    string? Note);

/// <param name="Items">Folders that hold our files and whose game is gone.</param>
/// <param name="FoldersExamined">How many game folders were looked at.</param>
/// <param name="Unreadable">Folders that could not be listed, so nothing is known about them.</param>
public sealed record ProxyLeftoverScan(
    IReadOnlyList<ProxyLeftover> Items,
    int FoldersExamined,
    IReadOnlyList<string> Unreadable);

/// <param name="Ok">Every confirmed file was removed.</param>
public sealed record ProxyLeftoverRemoval(bool Ok, string Message, int FilesRecycled, bool FolderRemoved);

public interface IProxyLeftoverCleaner
{
    /// <summary>Look through every Steam library. Reads only.</summary>
    Task<ProxyLeftoverScan> FindAsync(CancellationToken ct = default);

    /// <summary>
    /// Move the item's files to the Recycle Bin, then delete its folder when that
    /// leaves it empty. Everything is judged again first, so the result can be
    /// smaller than <paramref name="item"/> but never larger. A cancellation is
    /// reported in the result, not thrown, so files already moved stay accounted for.
    /// </summary>
    Task<ProxyLeftoverRemoval> RemoveAsync(ProxyLeftover item, CancellationToken ct = default);
}
