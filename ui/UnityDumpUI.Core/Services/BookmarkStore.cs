// BookmarkStore.cs — persistent per-game Inspector bookmarks (UE5CEDumper port).
//
// Pins a live instance you're inspecting (class + last-seen address + a label)
// so you can jump back to it later, persisted per game across sessions. Mirrors
// TeleportHotkeyStore: a small plaintext file under %LOCALAPPDATA%\discrete,
// one bookmark per line, NO JSON / reflection so it's trivially Native-AOT safe
// and loads synchronously. Corrupt / partial lines are skipped; a missing file
// loads as an empty list.
//
// Per-game keying: the file name embeds the game identity (GameBuildId, the same
// key the snapshot DB uses) so two games' bookmarks never collide.
//
// Unity re-anchor note: unlike UE (which re-walks a GWorld chain), Unity has no
// universal root, so a saved Address is only a same-session hint — after a game
// restart the recall path re-anchors the bookmark's stable CLASS via
// findInstances (see LiveInspectionViewModel.RecallBookmarkAsync).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace UnityDumpUI.Core.Services;

/// <summary>One saved Inspector target: a class + a same-session address hint.</summary>
public sealed class InstanceBookmark
{
    public required string Label     { get; set; }
    public required string Assembly  { get; init; }
    public required string Namespace { get; init; }
    public required string Class     { get; init; }
    /// <summary>Last-seen instance address (hex). A same-session hint — re-anchored
    /// from the class on recall after a restart.</summary>
    public required string Address   { get; set; }
    public bool IsGameObject { get; init; }

    public string ClassDisplay =>
        string.IsNullOrEmpty(Namespace) ? Class : $"{Namespace}.{Class}";
    /// <summary>Label falling back to the class name when the user left it blank.</summary>
    public string DisplayLabel =>
        string.IsNullOrWhiteSpace(Label) ? ClassDisplay : Label;
}

/// <summary>
/// Loads / saves the per-game bookmark list. One instance serves every game —
/// the game identity is passed per call and selects the backing file.
/// </summary>
public sealed class BookmarkStore
{
    private const string FilePrefix = "bookmarks.";
    private const string FileSuffix = ".txt";
    private const char   Sep        = '|';
    private const string Header     =
        "# Discrete Inspector bookmarks (label|assembly|namespace|class|address|isGameObject)";

    private readonly string _dir;

    public BookmarkStore() : this(DefaultDir()) { }

    /// <summary>Test seam: point the store at an explicit directory.</summary>
    public BookmarkStore(string dir) => _dir = dir;

    /// <summary><c>%LOCALAPPDATA%\discrete</c> — same app-data root as
    /// <see cref="TeleportHotkeyStore"/> / the FileLogger.</summary>
    public static string DefaultDir() => AppDataPaths.AppFolder;

    public string PathFor(string? gameKey) =>
        Path.Combine(_dir, FilePrefix + Sanitize(gameKey) + FileSuffix);

    /// <summary>Files that exist but could not be read, each with the identities the
    /// caller has held since. Save() must not overwrite such a file: the caller's list
    /// lacks what is in it. The identities tell a bookmark the user removed from one
    /// the caller never saw. Absent files are not recorded here — "no file" really is
    /// "none".</summary>
    private readonly Dictionary<string, HashSet<string>> _unreadable = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True while the game's saved bookmarks exist but are not in the lists this
    /// store handed out; nothing is saved for the game as long as that holds.</summary>
    public bool IsUnreadable(string? gameKey) => _unreadable.ContainsKey(PathFor(gameKey));

    /// <summary>Lists that did not reach the disk, with the reason. They are handed out again
    /// instead of the older file until a save works.</summary>
    private readonly Dictionary<string, (string Why, List<InstanceBookmark> List)> _unsaved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Why the last save of the game's bookmarks failed; null when it did not. A file
    /// that <see cref="IsUnreadable"/> protects is not written at all, which is no failure.</summary>
    public string? SaveError(string? gameKey) =>
        _unsaved.TryGetValue(PathFor(gameKey), out var unsaved) ? unsaved.Why : null;

    /// <summary>Load the bookmarks for a game; empty list on absent / unreadable
    /// file (best-effort — a corrupt file must not break the Inspector).
    /// <see cref="IsUnreadable"/> tells the two apart.</summary>
    public List<InstanceBookmark> Load(string? gameKey)
    {
        string path = PathFor(gameKey);
        if (_unsaved.TryGetValue(path, out var unsaved)) return new List<InstanceBookmark>(unsaved.List);
        if (TryRead(path) is { } bookmarks)
        {
            _unreadable.Remove(path);
            return bookmarks;
        }
        _unreadable[path] = new HashSet<string>(StringComparer.Ordinal);
        return new List<InstanceBookmark>();
    }

    // Null when the file is there but cannot be read: a transient lock (AV scan,
    // backup agent, another process).
    private static List<InstanceBookmark>? TryRead(string path)
    {
        try { return File.Exists(path) ? Parse(File.ReadAllLines(path)) : new List<InstanceBookmark>(); }
        catch { return null; }
    }

    // What makes two bookmarks the same pin, in the form a field has after a round trip.
    private static string Identity(InstanceBookmark b) => string.Join(Sep,
        Clean(b.Assembly), Clean(b.Namespace), Clean(b.Class), Clean(b.Address).ToUpperInvariant());

    /// <summary>Rewrite the whole bookmark set for a game. Never throws: see
    /// <see cref="SaveError"/>.
    /// After a failed Load the file is read again first and what the caller does not
    /// know of is kept; while it stays unreadable nothing is written.</summary>
    /// <returns>The kept bookmarks: the caller adds them to its list, or its next save
    /// drops them.</returns>
    public IReadOnlyList<InstanceBookmark> Save(string? gameKey, IReadOnlyList<InstanceBookmark> bookmarks)
    {
        string path = PathFor(gameKey);
        var recovered = new List<InstanceBookmark>();
        if (_unreadable.TryGetValue(path, out HashSet<string>? known))
        {
            known.UnionWith(bookmarks.Select(Identity));
            if (TryRead(path) is not { } saved) return recovered;
            recovered.AddRange(saved.Where(b => !known.Contains(Identity(b))));
            _unreadable.Remove(path);
        }
        List<InstanceBookmark> all = bookmarks.Concat(recovered).ToList();
        try
        {
            Directory.CreateDirectory(_dir);
            // Write-then-replace instead of writing in place. File.WriteAllLines
            // truncates first, so a crash or a full disk mid-write left a
            // truncated or zero-byte bookmark file with no way back.
            string tmp = path + ".tmp";
            File.WriteAllLines(tmp, Format(all));
            if (File.Exists(path))
            {
                // Replace keeps a .bak of the previous good file, so even a
                // logically-wrong overwrite is recoverable by hand.
                File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmp, path);
            }
            _unsaved.Remove(path);
        }
        catch (Exception ex)
        {
            _unsaved[path] = (ex.Message, all);
        }
        return recovered;
    }

    // ── Pure (re)serialization — unit-tested, no IO ──────────────────────────

    internal static string[] Format(IReadOnlyList<InstanceBookmark> bookmarks)
    {
        var lines = new List<string>(bookmarks.Count + 1)
        {
            Header,
        };
        foreach (InstanceBookmark b in bookmarks)
        {
            lines.Add(string.Join(Sep,
                Clean(b.Label), Clean(b.Assembly), Clean(b.Namespace),
                Clean(b.Class), Clean(b.Address), b.IsGameObject ? "1" : "0"));
        }
        return lines.ToArray();
    }

    internal static List<InstanceBookmark> Parse(IReadOnlyList<string> lines)
    {
        var list = new List<InstanceBookmark>();
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            // Only the header is a comment: a label may start with '#', and the header
            // has as many fields as a bookmark.
            if (line.Length == 0 || line == Header) continue;
            string[] p = line.Split(Sep);
            if (p.Length != 6) continue;
            string assembly = p[1].Trim();
            string cls      = p[3].Trim();
            if (assembly.Length == 0 || cls.Length == 0) continue;   // must be re-inspectable
            list.Add(new InstanceBookmark
            {
                Label        = p[0].Trim(),
                Assembly     = assembly,
                Namespace    = p[2].Trim(),
                Class        = cls,
                Address      = p[4].Trim(),
                IsGameObject = p[5].Trim() == "1",
            });
        }
        return list;
    }

    // Strip the separator + newlines so a field can't break the line format.
    private static string Clean(string? s) =>
        string.IsNullOrEmpty(s) ? string.Empty
            : s.Replace(Sep, ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();

    // Make a game key safe as a file-name fragment.
    internal static string Sanitize(string? gameKey)
    {
        if (string.IsNullOrWhiteSpace(gameKey)) return "default";
        Span<char> buf = stackalloc char[Math.Min(gameKey.Length, 64)];
        int n = 0;
        foreach (char c in gameKey)
        {
            if (n >= buf.Length) break;
            buf[n++] = char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_';
        }
        return n == 0 ? "default" : new string(buf[..n]);
    }
}
