// WindowsProxyLeftoverCleaner.cs — the disk side of the leftover cleanup; the
// rules are in ProxyLeftoverPolicy.
//
// Two rules keep it from deleting live data. A directory listing that fails
// blocks the folder: it is never read as "nothing else in there". And a folder
// is only ever deleted with the NON-recursive Directory.Delete, which the file
// system refuses unless the folder is truly empty.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Platform;

namespace UnityDumpUI.Platform;

public sealed class WindowsProxyLeftoverCleaner : IProxyLeftoverCleaner
{
    private readonly Func<IEnumerable<string>> _libraries;
    private readonly Func<string, bool>        _isOurDll;
    private readonly Func<string, string?>     _readVersion;
    private readonly Func<string, bool>        _hasRecycleBin;
    private readonly Func<string, bool>        _recycle;
    private readonly Action<string>            _log;

    public WindowsProxyLeftoverCleaner(Action<string>? log = null)
        : this(SteamGameScanner.EnumerateSteamLibraries,
               WindowsProxyInstaller.DefaultIsOurDll, WindowsProxyInstaller.DefaultReadFileVersion,
               WindowsRecycleBin.IsAvailableFor, WindowsRecycleBin.MoveFile, log)
    { }

    /// <summary>Test seam: fake libraries, DLL identities and Recycle Bin over real folders.</summary>
    internal WindowsProxyLeftoverCleaner(
        Func<IEnumerable<string>> libraries,
        Func<string, bool>        isOurDll,
        Func<string, string?>     readVersion,
        Func<string, bool>        hasRecycleBin,
        Func<string, bool>        recycle,
        Action<string>?           log = null)
    {
        _libraries     = libraries;
        _isOurDll      = isOurDll;
        _readVersion   = readVersion;
        _hasRecycleBin = hasRecycleBin;
        _recycle       = recycle;
        _log           = log ?? (_ => { });
    }

    public Task<ProxyLeftoverScan> FindAsync(CancellationToken ct = default) =>
        Task.Run(() => Find(ct), ct);

    public Task<ProxyLeftoverRemoval> RemoveAsync(ProxyLeftover item, CancellationToken ct = default) =>
        Task.Run(() => Remove(item, ct), CancellationToken.None);

    private ProxyLeftoverScan Find(CancellationToken ct)
    {
        var items      = new List<ProxyLeftover>();
        var unreadable = new List<string>();
        int examined   = 0;
        foreach (string common in CommonFolders())
        {
            ct.ThrowIfCancellationRequested();
            string[] folders;
            try { folders = Directory.GetDirectories(common); }
            catch { unreadable.Add(common); continue; }

            // One read of the library's manifests serves every folder in it.
            var installed = new Lazy<InstalledGames>(() => ReadInstalled(common));
            foreach (string folder in folders)
            {
                ct.ThrowIfCancellationRequested();
                ++examined;
                FolderSnapshot? snapshot = List(folder);
                if (snapshot is null) { unreadable.Add(folder); continue; }
                if (Judge(folder, snapshot, installed) is { } item) items.Add(item);
            }
        }
        _log($"[leftovers] {examined} folder(s) examined, {items.Count} leftover(s), {unreadable.Count} unreadable");
        return new ProxyLeftoverScan(items, examined, unreadable);
    }

    private ProxyLeftoverRemoval Remove(ProxyLeftover item, CancellationToken ct)
    {
        string? parent = Path.GetDirectoryName(item.Folder);
        string? common = CommonFolders().FirstOrDefault(
            c => string.Equals(c, parent, StringComparison.OrdinalIgnoreCase));
        if (common is null) return Refused(item, "the folder is not in a Steam library");

        FolderSnapshot? snapshot = List(item.Folder);
        if (snapshot is null) return Refused(item, "the folder is gone or cannot be read");
        ProxyLeftover? now = Judge(item.Folder, snapshot, new Lazy<InstalledGames>(() => ReadInstalled(common)));
        if (now is null) return Refused(item, "our files are gone, or the game is installed again");
        if (now.BlockedReason is { } reason) return Refused(item, reason);

        List<string> files = now.FileNames.Intersect(item.FileNames, StringComparer.OrdinalIgnoreCase).ToList();
        int recycled = 0;
        var kept = new List<string>();
        foreach (string name in files)
        {
            if (ct.IsCancellationRequested) return Result(false, $"Interrupted: {recycled} of {files.Count} file(s) moved to the Recycle Bin.");
            string path = Path.Combine(item.Folder, name);
            string? problem = RecycleOne(path, name);
            if (problem is null) { ++recycled; _log($"[leftovers] recycled {path}"); }
            else                 { kept.Add($"{name} ({problem})"); _log($"[leftovers] kept {path}: {problem}"); }
        }
        if (kept.Count > 0)
            return Result(false, $"{recycled} file(s) moved to the Recycle Bin. Not removed: {string.Join(", ", kept)}.");
        if (recycled == 0) return Refused(item, "none of the listed files are there any more");

        string done = $"{recycled} file(s) moved to the Recycle Bin";
        if (!item.RemovesFolder || !now.RemovesFolder) return Result(true, done + "; the folder stays.");
        try
        {
            Directory.Delete(item.Folder, recursive: false);
            _log($"[leftovers] removed empty folder {item.Folder}");
            return Result(true, done + " and the empty folder removed.", folderRemoved: true);
        }
        catch (Exception ex)
        {
            _log($"[leftovers] folder kept {item.Folder}: {ex.Message}");
            return Result(true, $"{done}; the folder stays: {ex.Message}");
        }

        ProxyLeftoverRemoval Result(bool ok, string message, bool folderRemoved = false) =>
            new(ok, message, recycled, folderRemoved);
    }

    private ProxyLeftoverRemoval Refused(ProxyLeftover item, string why)
    {
        _log($"[leftovers] skipped {item.Folder}: {why}");
        return new ProxyLeftoverRemoval(false, $"Skipped: {why}", 0, false);
    }

    /// <summary>Null when the file was moved, otherwise why it was not.</summary>
    private string? RecycleOne(string path, string name)
    {
        try
        {
            // Someone protected this file on purpose; clearing the flag is not ours to decide.
            if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0) return "read-only";
            // The name can have been taken over by another tool's DLL since the listing.
            if (!ProxyFiles.IsStagedOrParked(name) && !_isOurDll(path)) return "no longer ours";
            return _recycle(path) ? null : "in use or refused by Windows";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private ProxyLeftover? Judge(string folder, FolderSnapshot snapshot, Lazy<InstalledGames> installed) =>
        ProxyLeftoverPolicy.Judge(folder, snapshot, _isOurDll, _readVersion,
            presence:      () => FindGame(folder, installed.Value),
            hasRecycleBin: () => _hasRecycleBin(folder));

    // ---------- Is the game still there? ---------------------------------

    /// <summary>What a library's appmanifests say. <see cref="Problem"/> is set when one of
    /// them could not be understood: it may be the one that names the folder in question.</summary>
    private sealed record InstalledGames(HashSet<string> Folders, string? Problem);

    private static InstalledGames ReadInstalled(string common)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? problem = null;
        try
        {
            foreach (string manifest in Directory.GetFiles(Path.GetDirectoryName(common)!, "appmanifest_*.acf"))
            {
                string? dir = null;
                try
                {
                    // Steam keeps manifests open for writing while it downloads.
                    using var fs = new FileStream(manifest, FileMode.Open, FileAccess.Read,
                                                  FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(fs);
                    dir = ProxyLeftoverPolicy.InstallDirOf(reader.ReadToEnd());
                }
                catch { /* reported below */ }
                if (dir is null) problem ??= $"Steam's {Path.GetFileName(manifest)} could not be read, so the game may still be installed.";
                else             folders.Add(dir);
            }
        }
        catch (Exception ex)
        {
            problem = $"Steam's list of installed games could not be read: {ex.Message}";
        }
        return new InstalledGames(folders, problem);
    }

    private static GamePresenceResult FindGame(string folder, InstalledGames installed)
    {
        if (installed.Folders.Contains(Path.GetFileName(folder)))
            return new GamePresenceResult(GamePresence.Present, string.Empty);
        if (installed.Problem is not null)
            return new GamePresenceResult(GamePresence.Unknown, installed.Problem);

        // Judge has already looked at the folder itself. An executable further down is either
        // a game Steam does not know about or a mod tool's helper, so the user has to look.
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            FolderSnapshot? level = List(dir);
            if (level is null)
                return new GamePresenceResult(GamePresence.Unknown, $"{dir} could not be read, so the game may still be there.");
            if (level.IsLink && dir != folder)
                return new GamePresenceResult(GamePresence.Unknown, $"{dir} is a junction or symbolic link.");
            if (level.Files.FirstOrDefault(ProxyLeftoverPolicy.IsExecutable) is { } exe)
                return new GamePresenceResult(GamePresence.Unknown,
                    $"{Path.Combine(dir, exe)} is still there, so the game may be too. Delete it yourself if it is not, then search again.");
            foreach (string sub in level.SubFolders) pending.Push(Path.Combine(dir, sub));
        }
        return new GamePresenceResult(GamePresence.Gone, string.Empty);
    }

    // ---------- Disk reads ------------------------------------------------

    private IEnumerable<string> CommonFolders() =>
        _libraries()
            .Select(lib => Path.GetFullPath(Path.Combine(lib, "steamapps", "common")))
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One directory level, hidden and system entries included (the EnumerationOptions
    /// overloads skip those by default). Null on any failure, a partial listing too.
    /// </summary>
    private static FolderSnapshot? List(string folder)
    {
        try
        {
            var info  = new DirectoryInfo(folder);
            var files = new List<string>();
            var dirs  = new List<string>();
            foreach (FileSystemInfo entry in info.GetFileSystemInfos())
                ((entry.Attributes & FileAttributes.Directory) != 0 ? dirs : files).Add(entry.Name);
            return new FolderSnapshot(files, dirs, (info.Attributes & FileAttributes.ReparsePoint) != 0);
        }
        catch
        {
            return null;
        }
    }
}
