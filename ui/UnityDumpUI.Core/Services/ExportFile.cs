// ExportFile.cs — how a file the user exports to a place of their choice is written.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Services;

/// <summary>Writes a file beside the target and moves it over the target when it is complete. A
/// write into the target truncates it first, so a full disk, or the program closing meanwhile,
/// would leave a cut-off file that looks like a good one. <see cref="StateFile"/> does the same
/// for the app's own small files; here the folder and its files belong to the user, and the
/// text can be large.</summary>
public static class ExportFile
{
    // Not ".tmp": a file of that name beside the target can be the user's. A fixed name, so that
    // what a killed program left is taken over by the next export to the same target.
    private const string TempSuffix    = ".discrete-tmp";
    private const int    MaxNameLength = 255;

    // A virus scanner opens a new file as soon as it is closed.
    private const int MoveAttempts = 10;
    private const int MoveRetryMs  = 100;

    /// <summary>The bytes are those of <see cref="File.WriteAllTextAsync(string, string, CancellationToken)"/>.
    /// Runs off the caller's thread. When it throws, the target is as it was and no other file is
    /// left. A target that cannot be replaced is an error and not written in place: the old file
    /// is worth more than an export that can go to another name.</summary>
    public static Task WriteAllTextAsync(string path, string text, CancellationToken ct = default) => Task.Run(async () =>
    {
        // A move would put the file in the place of a link, and not where the link leads.
        string target = File.Exists(path) ? File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path : path;
        string temp   = TempFor(target);
        try
        {
            try
            {
                await File.WriteAllTextAsync(temp, text, ct).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException($"No new file can be made in {Path.GetDirectoryName(target)}. Choose another folder. ({ex.Message})", ex);
            }
            await MoveOverAsync(temp, target, ct).ConfigureAwait(false);
        }
        catch
        {
            try { File.Delete(temp); } catch { /* the next export to this target overwrites it */ }
            throw;
        }
    }, ct);

    private static async Task MoveOverAsync(string temp, string target, CancellationToken ct)
    {
        for (int attempt = 1; ; ++attempt)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                File.Move(temp, target, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == MoveAttempts)
                    throw new IOException(File.Exists(target)
                        ? $"{target} cannot be replaced: it is read-only or open in another program. The old file is unchanged. ({ex.Message})"
                        : $"{target} cannot be made. ({ex.Message})", ex);
            }
            await Task.Delay(MoveRetryMs, ct).ConfigureAwait(false);
        }
    }

    internal static string TempFor(string target)
    {
        string name = Path.GetFileName(target);
        int room = MaxNameLength - TempSuffix.Length;
        return Path.Combine(Path.GetDirectoryName(target) ?? string.Empty,
                            (name.Length > room ? name[..room] : name) + TempSuffix);
    }
}
