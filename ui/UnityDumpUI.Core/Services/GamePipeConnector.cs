// GamePipeConnector.cs — finds the game to connect to and connects to it.
//
// Each game serves a pipe named after its process id, so the games are found by
// listing pipe names, and a connection to a game's own name cannot reach another one.
// The legacy name leads to whichever game owns it. It is used for a game with an older
// DLL: when it is all there is, when the user picks it, or when the wanted game has no
// pipe of its own and the process at the other end turns out to be that game.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Platform;

namespace UnityDumpUI.Core.Services;

/// <summary>A connect that failed for a reason the user can act on.</summary>
public sealed class PipeConnectException : Exception
{
    public PipeConnectException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed class GamePipeConnector
{
    private readonly BackendAdapter     _backend;
    private readonly IGamePipeDiscovery _discovery;
    private readonly Action<string>     _log;

    public GamePipeConnector(BackendAdapter backend, IGamePipeDiscovery discovery, Action<string> log)
    {
        _backend   = backend;
        _discovery = discovery;
        _log       = log;
    }

    /// <summary>How long to wait for a first pipe to show up in the listing.</summary>
    public TimeSpan FindTimeout { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>How long one attempt waits for a pipe to appear and have room.</summary>
    public int ConnectTimeoutMs { get; init; } = 3000;
    /// <summary>The wait for the first answer on each connection. A game that is suspended
    /// takes a connection and never answers.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Retries cover a proxy DLL that looks for the engine for up to 5 s before it
    /// loads the backend, and a pipe of a process on its way out that still takes
    /// connections and breaks on the first I/O.</summary>
    public int MaxAttempts { get; init; } = 12;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(600);

    /// <summary>The name to open for the legacy pipe.</summary>
    public string LegacyPipeName { get; init; } = Constants.LegacyPipeName;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>The connected game: executable and process id.</summary>
    public string? ConnectedGame { get; private set; }

    /// <summary>The games that serve a pipe now, the legacy pipe last.</summary>
    public async Task<IReadOnlyList<PipeTarget>> ListAsync(CancellationToken ct)
        => await Task.Run(List, ct).ConfigureAwait(false);

    private List<PipeTarget> List()
    {
        PipeScan scan = PipeTargets.Scan(_discovery.ListPipeNames());
        var found = new List<PipeTarget>(scan.Pids.Count + 1);
        foreach (int pid in scan.Pids)
        {
            // A process on its way out may still be listed.
            if (_discovery.Describe(pid) is { } info)
                found.Add(PipeTarget.ForProcess(pid, info.ExeName, info.WindowTitle));
        }
        if (scan.LegacyPresent) found.Add(PipeTarget.Legacy);
        return found;
    }

    /// <summary>
    /// What to connect to: the one game there is, or the user's choice among several (or
    /// among any, with <paramref name="alwaysPick"/>). Null when the user cancelled.
    /// </summary>
    public async Task<PipeTarget?> FindTargetAsync(
        bool alwaysPick, Func<IReadOnlyList<PipeTarget>, Task<PipeTarget?>>? pick, CancellationToken ct)
    {
        IReadOnlyList<PipeTarget> targets;
        try
        {
            targets = await WaitForTargetsAsync(ct).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"listing the pipes failed: {ex.GetType().Name}: {ex.Message}");
            throw new PipeConnectException("Could not list the pipes of this machine: " + ex.Message, ex);
        }
        if (targets.Count == 0)
        {
            throw new PipeConnectException(
                "No game has a Discrete DLL loaded. Use \"Pick & inject…\", or wait a few seconds if a game with " +
                "the proxy DLL is just starting.");
        }
        if (!alwaysPick)
        {
            // A DLL with a pipe of its own serves the legacy name as well, so beside one
            // game the legacy name says nothing.
            PipeTarget first = targets[0];
            if (targets.Count(t => !t.IsLegacy) <= 1) return first;
        }
        return pick is null ? null : await pick(targets).ConfigureAwait(true);
    }

    private async Task<IReadOnlyList<PipeTarget>> WaitForTargetsAsync(CancellationToken ct)
    {
        long start = Environment.TickCount64;
        bool legacySeen = false;
        while (true)
        {
            IReadOnlyList<PipeTarget> targets = await ListAsync(ct).ConfigureAwait(false);
            bool onlyLegacy = targets.Count == 1 && targets[0].IsLegacy;
            // A DLL that just started may have the legacy name up a moment before its own.
            if (targets.Count > 0 && (!onlyLegacy || legacySeen)) return targets;
            legacySeen = onlyLegacy;
            if (Environment.TickCount64 - start >= FindTimeout.TotalMilliseconds) return targets;
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Connect to <paramref name="target"/> and shake hands, with retries. Returns only
    /// when the process that answers is the one that was asked for.
    /// </summary>
    /// <param name="retrying">Told the attempt that failed and how many there are.</param>
    public async Task<HandshakeResult> ConnectAsync(
        PipeTarget target, Action<int, int>? retrying, CancellationToken ct)
    {
        ConnectedGame = null;
        Exception? last = null;
        for (int attempt = 1; attempt <= MaxAttempts; ++attempt)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                HandshakeResult hs = await ConnectOnceAsync(target, ct).ConfigureAwait(true);
                if (attempt > 1) _log($"connect attempt {attempt}/{MaxAttempts} succeeded");
                return hs;
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < MaxAttempts)
            {
                last = ex;
                retrying?.Invoke(attempt, MaxAttempts);
                _log($"connect attempt {attempt}/{MaxAttempts} failed transiently: " +
                     $"{ex.GetType().Name}: {ex.Message}; retrying after {RetryDelay.TotalMilliseconds}ms");
                await Task.Delay(RetryDelay, ct).ConfigureAwait(true);
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                last = ex;
            }
        }
        throw new PipeConnectException(
            $"Could not connect after {MaxAttempts} attempts. " +
            "If the game just launched, give the proxy DLL a few more seconds to initialize and click Connect again. " +
            $"Underlying error: {last?.Message ?? "unknown"}", last);
    }

    private async Task<HandshakeResult> ConnectOnceAsync(PipeTarget target, CancellationToken ct)
    {
        try
        {
            return await OpenAsync(target.IsLegacy ? LegacyPipeName : target.PipeName, target, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            if (target.Pid is not { } pid)
                throw new PipeConnectException("The legacy pipe is gone or every connection of it is in use.", ex);
            PipeScan now = await Task.Run(() => PipeTargets.Scan(_discovery.ListPipeNames()), ct).ConfigureAwait(false);
            if (now.Pids.Contains(pid))
            {
                throw new PipeConnectException(
                    $"Every connection of the game's pipe (PID {pid}) is in use, or the game is not responding. " +
                    "Close other programs that use it and try again.", ex);
            }
            if (_discovery.Describe(pid) is null)
                throw new PipeConnectException($"The game (PID {pid}) is no longer running.", ex);
            if (!now.LegacyPresent)
            {
                throw new PipeConnectException(
                    $"The game (PID {pid}) has no Discrete pipe. The DLL did not start; its log is under " +
                    $@"%LOCALAPPDATA%\discrete\Logs\{pid}\init.", ex);
            }
            _log($"pipe {target.PipeName} did not come up; trying the legacy name");
            return await OpenLegacyForAsync(target, pid, ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new PipeConnectException(
                "Windows refused access to the game's pipe. If the game runs as administrator, start DiscreteUI as " +
                "administrator too.", ex);
        }
    }

    private async Task<HandshakeResult> OpenLegacyForAsync(PipeTarget target, int pid, CancellationToken ct)
    {
        try
        {
            return await OpenAsync(LegacyPipeName, target, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new PipeConnectException(
                $"The game (PID {pid}) has no pipe of its own, and the legacy pipe is in use.", ex);
        }
    }

    /// <summary>Connect to one name, and refuse any process but the wanted one.</summary>
    private async Task<HandshakeResult> OpenAsync(string pipeName, PipeTarget target, CancellationToken ct)
    {
        await _backend.ConnectAsync(pipeName, ConnectTimeoutMs, ct).ConfigureAwait(false);
        try
        {
            uint? server = _backend.ServerProcessId(out bool split);
            if (split)
                throw new PipeConnectException("The pipe leads to two different processes. Close one of the games.");
            HandshakeResult hs;
            try
            {
                hs = await _backend.HandshakeAsync(HandshakeTimeout, ct).ConfigureAwait(false);
                await _backend.PingBulkAsync(HandshakeTimeout, ct).ConfigureAwait(false);
            }
            catch (PipeDisconnectedException ex) when (ex.InnerException is OperationCanceledException)
            {
                throw new PipeConnectException(
                    "The game does not answer: it is not responding, or every connection of the DLL is in use.", ex);
            }
            // Two independent answers to the same question; a newer DLL's own one is the
            // second.
            uint? answered = server ?? hs.Pid;
            bool disagree = server is { } s && hs.Pid is { } h && s != h;
            if (disagree || (target.Pid is { } wanted && answered is { } got && got != (uint)wanted))
            {
                throw new PipeConnectException(
                    $"The pipe {pipeName} was answered by process {answered}, not by the game " +
                    (target.Pid is { } w ? $"(PID {w})." : "that owns it.") +
                    (pipeName == LegacyPipeName
                        ? " The game has no pipe of its own: its DLL is an older one, or did not start."
                        : " Another program created that pipe."));
            }
            if (answered is null && target.Pid is not null && pipeName == LegacyPipeName)
                throw new PipeConnectException("Cannot tell which game the legacy pipe leads to.");

            ConnectedGame = DescribeGame(answered, target, hs) +
                            (pipeName == LegacyPipeName ? " on the legacy pipe" : "");
            return hs;
        }
        catch
        {
            await _backend.DisconnectAsync().ConfigureAwait(false);
            throw;
        }
    }

    private string DescribeGame(uint? pid, PipeTarget target, HandshakeResult hs)
    {
        string? exe = pid is { } p && p <= int.MaxValue ? _discovery.Describe((int)p)?.ExeName : null;
        exe ??= target.IsLegacy ? hs.GameModule ?? "unknown game" : target.ExeName;
        return pid is null ? exe : $"{exe} (PID {pid})";
    }

    /// <summary>Failures a later attempt may not see. A <see cref="TimeoutException"/> is not
    /// one: there is no server to reach.</summary>
    private static bool IsTransient(Exception ex) => ex is PipeDisconnectedException or IOException;
}
