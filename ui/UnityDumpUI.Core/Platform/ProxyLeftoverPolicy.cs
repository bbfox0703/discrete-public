// ProxyLeftoverPolicy.cs — decides what may be removed from a folder an
// uninstalled game left behind. No IO: the folder arrives as data and the
// questions about the disk as delegates, so every rule is unit-testable.

using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityDumpUI.Core.Platform;

/// <summary>One directory level. Names, not paths. A listing that failed is a null
/// snapshot, never an empty one.</summary>
public sealed record FolderSnapshot(
    IReadOnlyList<string> Files, IReadOnlyList<string> SubFolders, bool IsLink);

public enum GamePresence
{
    /// <summary>No sign of the game is left.</summary>
    Gone,
    /// <summary>Steam lists it, or an executable is still there.</summary>
    Present,
    /// <summary>Something could not be read.</summary>
    Unknown,
}

public readonly record struct GamePresenceResult(GamePresence Presence, string Reason);

public static class ProxyLeftoverPolicy
{
    /// <summary>
    /// Judge one game folder. Returns null when it is not a leftover: none of our
    /// files are in it, or the game is still there (then Uninstall handles it).
    /// Whatever cannot be established blocks the removal.
    /// </summary>
    /// <param name="isOurDll">Positive identification by full path; false when unsure.</param>
    public static ProxyLeftover? Judge(
        string folder,
        FolderSnapshot snapshot,
        Func<string, bool> isOurDll,
        Func<string, string?> readVersion,
        Func<GamePresenceResult> presence,
        Func<bool> hasRecycleBin)
    {
        string PathOf(string name) => folder.TrimEnd('\\') + "\\" + name;

        List<string> ours = snapshot.Files
            .Where(f => ProxyFiles.IsStagedOrParked(f) ||
                        (ProxyFiles.IsDeployedName(f) && isOurDll(PathOf(f))))
            .ToList();
        if (ours.Count == 0) return null;

        GamePresenceResult game = snapshot.Files.Any(IsExecutable)
            ? new GamePresenceResult(GamePresence.Present, string.Empty)
            : presence();
        if (game.Presence == GamePresence.Present) return null;

        string? version = ours.Select(f => readVersion(PathOf(f))).FirstOrDefault(v => !string.IsNullOrEmpty(v));

        string? blocked =
            snapshot.IsLink                          ? "The folder is a junction or symbolic link." :
            game.Presence == GamePresence.Unknown    ? game.Reason :
            !hasRecycleBin()                         ? "This drive has no working Recycle Bin, so a removal would be permanent." :
                                                       null;
        if (blocked is not null)
            return new ProxyLeftover(folder, ours, version, RemovesFolder: false, blocked, Note: null);

        List<string> others = snapshot.Files.Except(ours, StringComparer.OrdinalIgnoreCase)
            .Concat(snapshot.SubFolders.Select(d => d + "\\")).ToList();
        string? note = others.Count == 0
            ? null
            : "The folder stays, it also holds: " + string.Join(", ", others.Take(4)) +
              (others.Count > 4 ? $" and {others.Count - 4} more" : string.Empty);
        return new ProxyLeftover(folder, ours, version, RemovesFolder: others.Count == 0, null, note);
    }

    public static bool IsExecutable(string fileName) =>
        fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The folder name under <c>steamapps\common</c> that a Steam appmanifest claims,
    /// or null when the text does not name one (a truncated or damaged manifest).
    /// </summary>
    public static string? InstallDirOf(string manifestText)
    {
        const string key = "\"installdir\"";
        int k = manifestText.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (k < 0) return null;
        int open = manifestText.IndexOf('"', k + key.Length);
        int close = open < 0 ? -1 : manifestText.IndexOf('"', open + 1);
        if (close < 0) return null;
        string first = manifestText[(open + 1)..close]
            .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? string.Empty;
        return string.IsNullOrWhiteSpace(first) ? null : first;
    }
}
