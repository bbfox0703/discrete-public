// PipeClient.cs — async, single-flight wrapper around one connection to the
// DLL named pipe.
//
// The protocol is line-delimited JSON over a duplex named pipe. The DLL pipe
// server serves a few client connections at a time (kMaxClients) on
// independent worker threads; each PipeClient instance owns one connection,
// serializes concurrent callers on that connection with a SemaphoreSlim, and
// correlates every response by `id` (mismatches tear down the connection so
// subsequent callers reconnect cleanly instead of drifting out of sync).
//
// Surfaces pipe teardown to subscribers via the
// <see cref="Disconnected"/> event. When the target game exits, the next
// SendAsync read returns null / throws IOException; the client catches it,
// disposes streams, raises Disconnected, and rethrows as
// <see cref="PipeDisconnectedException"/> so callers can react (the
// MainWindowViewModel handler resets UI state + re-enables Connect).

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Services;

/// <summary>Per-call round-trip telemetry returned directly alongside
/// the RPC envelope so concurrent callers on a shared <see cref="PipeClient"/>
/// never race on mutable instance properties.</summary>
public readonly record struct RpcTelemetry(long ReadMs, long ParseMs, int ResponseChars);

public sealed class PipeClient : IAsyncDisposable
{
    private string                  _pipeName;
    private readonly SemaphoreSlim  _gate = new(1, 1);
    private NamedPipeClientStream?  _pipe;
    private StreamReader?           _reader;
    private StreamWriter?           _writer;
    private int                     _nextId;
    /// <summary>1 once we've already raised Disconnected for the current
    /// connection — guards against double-fires when both write and read
    /// fail in quick succession.</summary>
    private int                     _disconnectFired;
    private int                     _disposed;

    /// <summary>
    /// Optional per-request read timeout waiting for a response line from the
    /// DLL. Defaults to <see cref="Timeout.InfiniteTimeSpan"/> so long-running
    /// bulk commands (snapshots, scans) are never prematurely cut off; callers
    /// can configure a finite timeout globally or per call. On timeout the pipe
    /// is torn down and <see cref="PipeDisconnectedException"/> is thrown so a
    /// late response can never desynchronize subsequent requests.
    /// </summary>
    public TimeSpan ReadTimeout { get; set; } = Timeout.InfiniteTimeSpan;

    /// <summary>
    /// Raised exactly once per connection when the pipe is detected to be
    /// gone (server closed, IO error). Fired off-gate so subscribers can
    /// safely call back into the VM (and the VM can re-issue ConnectAsync).
    /// Subscribers should not assume any UI thread context — marshal as
    /// needed (MainWindowViewModel uses Dispatcher.UIThread.Post).
    /// </summary>
    public event EventHandler<PipeDisconnectedInfo>? Disconnected;

    public PipeClient(string pipeName = Constants.LegacyPipeName)
    {
        _pipeName = pipeName;
    }

    /// <summary>The named-pipe endpoint name this client connects to.</summary>
    public string PipeName => Volatile.Read(ref _pipeName);

    public bool IsConnected => _pipe is { IsConnected: true };

    /// <summary>Split of the most recent <see cref="SendAsync"/>
    /// round-trip: <see cref="LastReadMs"/> = ReadLineAsync wall-time (it blocks until
    /// the DLL writes the WHOLE response, so it also covers the server-side handler +
    /// pipe transfer); <see cref="LastParseMs"/> = JSON deserialize; and
    /// <see cref="LastResponseChars"/> = the raw response length. Prefer
    /// <see cref="SendWithTelemetryAsync{TResult}"/> when concurrent callers may share
    /// the same <see cref="PipeClient"/> so each caller observes its own call's
    /// telemetry without racing on these properties.</summary>
    public long LastReadMs        { get; private set; }
    public long LastParseMs       { get; private set; }
    public int  LastResponseChars { get; private set; }

    /// <summary>
    /// Resolve the PID of the process that owns the *server* end of this pipe.
    /// Our pipe server is the backend DLL running inside the target game, so
    /// the server PID == the game's PID. Tells the AOBMaker app which
    /// process to scan for <c>GenerateAob</c>, without depending on the
    /// inject-time PID (works for plain Connect too). Returns false when not
    /// connected or the query fails — callers then fall back to letting the
    /// AOBMaker app resolve the process itself (e.g. via CE).
    /// </summary>
    public bool TryGetServerProcessId(out uint pid)
    {
        pid = _pipe is { } pipe && ServerProcessId(pipe) is { } id ? id : 0;
        return pid != 0;
    }

    /// <summary>The process at the server end of a connected pipe; null when it cannot be told.</summary>
    internal static uint? ServerProcessId(NamedPipeClientStream pipe)
    {
        if (!pipe.IsConnected) return null;
        try
        {
            var handle = pipe.SafePipeHandle;
            if (handle is null || handle.IsInvalid || handle.IsClosed) return null;
            return GetNamedPipeServerProcessId(handle, out uint pid) && pid != 0 ? pid : null;
        }
        catch
        {
            // SafePipeHandle access can throw if the pipe tore down between the
            // IsConnected check and here — treat as "unknown PID".
            return null;
        }
    }

    // DllImport (not LibraryImport) so Core needn't enable AllowUnsafeBlocks —
    // matches WindowsProcessEnumerator's kernel32 P/Invoke style and stays
    // Native-AOT compatible (classic P/Invoke is fully supported under AOT).
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(
        Microsoft.Win32.SafeHandles.SafePipeHandle handle, out uint serverProcessId);

    /// <summary>Connect to <paramref name="pipeName"/>, which later connects reuse.</summary>
    public Task ConnectAsync(string pipeName, int timeoutMs, CancellationToken ct = default)
        => ConnectCoreAsync(pipeName, timeoutMs, ct);

    public Task ConnectAsync(int timeoutMs, CancellationToken ct = default)
        => ConnectCoreAsync(pipeName: null, timeoutMs, ct);

    private async Task ConnectCoreAsync(string? pipeName, int timeoutMs, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisposeStreamsAsync().ConfigureAwait(false);
            if (pipeName is not null) Volatile.Write(ref _pipeName, pipeName);
            // Reset the one-shot Disconnected guard so the next teardown
            // fires the event exactly once (the subscriber may have
            // re-Connected after a previous disconnect).
            Interlocked.Exchange(ref _disconnectFired, 0);
            var pipe = new NamedPipeClientStream(
                serverName:   ".",
                pipeName:     _pipeName,
                direction:    PipeDirection.InOut,
                options:      PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            _pipe   = pipe;
            // BufferedStream(true) -> leaveOpen on Dispose; we own the underlying pipe.
            _reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
                                       bufferSize: 4096, leaveOpen: true);
            _writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                                       bufferSize: 4096, leaveOpen: true)
            {
                NewLine    = "\n",
                AutoFlush  = true,
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Send a typed request and parse the typed response envelope. Throws
    /// <see cref="InvalidOperationException"/> if not connected,
    /// <see cref="PipeProtocolException"/> on protocol-level errors,
    /// or propagates I/O / cancellation exceptions.
    /// </summary>
    public async Task<RpcEnvelope<TResult>> SendAsync<TResult>(
        string cmd,
        Dictionary<string, JsonElement>? args,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<RpcEnvelope<TResult>> envelopeType,
        CancellationToken ct = default,
        TimeSpan? readTimeout = null)
        where TResult : class
    {
        var (envelope, _) = await SendWithTelemetryAsync(
            cmd, args, envelopeType, ct, readTimeout).ConfigureAwait(false);
        return envelope;
    }

    /// <summary>
    /// Send a typed request and return both the parsed envelope and this
    /// specific call's <see cref="RpcTelemetry"/> captured inside the
    /// single-flight <c>_gate</c>, avoiding any race with another caller
    /// interleaving before the properties are read.
    /// </summary>
    public async Task<(RpcEnvelope<TResult> Envelope, RpcTelemetry Telemetry)> SendWithTelemetryAsync<TResult>(
        string cmd,
        Dictionary<string, JsonElement>? args,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<RpcEnvelope<TResult>> envelopeType,
        CancellationToken ct = default,
        TimeSpan? readTimeout = null)
        where TResult : class
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(envelopeType);

        // Honour cancellation while waiting for the gate (caller can still
        // bail before they own the wire); once we own the gate we deliberately
        // run the actual write+read uncancellable by `ct` so we never abandon a
        // response in the pipe buffer for the next caller to misread. A finite
        // read timeout or DisconnectAsync/DisposeAsync tears down the pipe
        // outright so the next caller starts on a clean connection.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        // Set inside the gate when an IO failure, timeout, or desync tells us
        // the pipe is gone; the actual event fire happens after we release the
        // gate so handlers can call back into the client without deadlocking.
        PipeDisconnectedInfo? disconnectInfo = null;
        try
        {
            var pipe   = _pipe;
            var writer = _writer;
            var reader = _reader;
            if (pipe is null || writer is null || reader is null || !pipe.IsConnected)
            {
                throw new InvalidOperationException("PipeClient is not connected.");
            }

            // Last chance to bail without committing anything to the wire.
            ct.ThrowIfCancellationRequested();

            int id = Interlocked.Increment(ref _nextId);
            var request = new PipeRequest { Id = id, Cmd = cmd, Args = args };
            string requestLine = JsonSerializer.Serialize(
                request, ProtocolJsonContext.Default.PipeRequest);

            try
            {
                await writer.WriteLineAsync(requestLine.AsMemory()).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsPipeBrokenException(ex))
            {
                disconnectInfo = new PipeDisconnectedInfo("write failed: " + ex.Message);
                await DisposeStreamsAsync().ConfigureAwait(false);
                throw new PipeDisconnectedException(disconnectInfo.Reason, ex);
            }

            string? responseLine;
            var readSw = Stopwatch.StartNew();
            TimeSpan effectiveTimeout = readTimeout ?? ReadTimeout;
            CancellationTokenSource? readTimeoutCts =
                (effectiveTimeout > TimeSpan.Zero && effectiveTimeout != Timeout.InfiniteTimeSpan)
                    ? new CancellationTokenSource(effectiveTimeout)
                    : null;
            try
            {
                responseLine = readTimeoutCts is not null
                    ? await reader.ReadLineAsync(readTimeoutCts.Token).ConfigureAwait(false)
                    : await reader.ReadLineAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (readTimeoutCts is { IsCancellationRequested: true })
            {
                disconnectInfo = new PipeDisconnectedInfo(
                    $"read timed out after {(int)effectiveTimeout.TotalMilliseconds} ms for '{cmd}'");
                await DisposeStreamsAsync().ConfigureAwait(false);
                throw new PipeDisconnectedException(disconnectInfo.Reason, ex);
            }
            catch (Exception ex) when (IsPipeBrokenException(ex))
            {
                disconnectInfo = new PipeDisconnectedInfo("read failed: " + ex.Message);
                await DisposeStreamsAsync().ConfigureAwait(false);
                throw new PipeDisconnectedException(disconnectInfo.Reason, ex);
            }
            finally
            {
                readTimeoutCts?.Dispose();
            }
            readSw.Stop();
            if (responseLine is null)
            {
                disconnectInfo = new PipeDisconnectedInfo("server closed pipe before responding");
                await DisposeStreamsAsync().ConfigureAwait(false);
                throw new PipeDisconnectedException(disconnectInfo.Reason);
            }
            // Record the read-wait (covers DLL handler + transfer)
            // and response size, then time the deserialize separately, so a caller can
            // split a slow round-trip into wire/server vs JSON-parse vs payload size.
            long readMs = readSw.ElapsedMilliseconds;
            int responseChars = responseLine.Length;
            LastReadMs        = readMs;
            LastResponseChars = responseChars;
            var parseSw = Stopwatch.StartNew();
            RpcEnvelope<TResult>? envelope;
            try
            {
                envelope = JsonSerializer.Deserialize(responseLine, envelopeType);
            }
            catch (JsonException ex)
            {
                throw new PipeProtocolException("Invalid JSON response: " + ex.Message, ex);
            }
            parseSw.Stop();
            long parseMs = parseSw.ElapsedMilliseconds;
            LastParseMs = parseMs;
            var telemetry = new RpcTelemetry(readMs, parseMs, responseChars);
            if (envelope is null)
            {
                throw new PipeProtocolException("Empty response envelope.");
            }
            // JSON-RPC allows `"id": null` on parse / framing / fallback
            // error envelopes (e.g. -32700 / -32600 / -32603). Surface the
            // server's real error instead of treating null id as a mismatch.
            if (envelope.Id is null && envelope.Error is not null)
            {
                throw new PipeProtocolException(
                    $"Pipe error {envelope.Error.Code}: {envelope.Error.Message}");
            }
            if (envelope.Id != id)
            {
                // An out-of-sync response id means the stream is desynchronized;
                // tear down the pipe and fire Disconnected so callers reconnect cleanly
                // instead of failing every subsequent request with id mismatch.
                string got = envelope.Id?.ToString() ?? "null";
                disconnectInfo = new PipeDisconnectedInfo(
                    $"Response id mismatch: expected {id}, got {got}.");
                await DisposeStreamsAsync().ConfigureAwait(false);
                throw new PipeProtocolException(disconnectInfo.Reason);
            }
            // Honour the late cancel now — pipe is back in a clean state. The answer goes
            // along: it may name something the server now holds for this client.
            if (ct.IsCancellationRequested) throw new CancelledAfterReplyException(envelope, ct);
            return (envelope, telemetry);
        }
        finally
        {
            _gate.Release();
            // Off-gate: fire Disconnected exactly once. Subscribers may
            // re-enter the pipe (e.g. ConnectAsync) without deadlocking.
            if (disconnectInfo is not null
                && Interlocked.Exchange(ref _disconnectFired, 1) == 0)
            {
                Disconnected?.Invoke(this, disconnectInfo);
            }
        }
    }

    /// <summary>
    /// Recognises the exception shapes Windows raises when a peer pipe goes
    /// away mid-IO (target process exited, server thread closed handle, etc.)
    /// so the catch sites can distinguish "real" exceptions (caller bug,
    /// JSON deserialisation issue) from pipe teardown.
    /// </summary>
    private static bool IsPipeBrokenException(Exception ex) => ex is
        IOException or
        ObjectDisposedException or
        EndOfStreamException;

    /// <summary>
    /// Tear down the underlying pipe + reader + writer without disposing
    /// the client itself — caller can re-enter <see cref="ConnectAsync"/>
    /// afterwards. Intended for user-initiated Disconnect (DLL still alive
    /// in the target, user just wants to stop talking to it). Pairs with
    /// <see cref="DisposeAsync"/>, which is for final teardown only.
    ///
    /// Aborts the underlying <see cref="NamedPipeClientStream"/> BEFORE
    /// acquiring <c>_gate</c> so any in-flight <see cref="SendAsync"/> blocked
    /// on a stalled server handler wakes up immediately instead of deadlocking
    /// Disconnect / app shutdown.
    /// </summary>
    public async Task DisconnectAsync()
    {
        AbortUnderlyingPipe();
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await DisposeStreamsAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        AbortUnderlyingPipe();
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await DisposeStreamsAsync().ConfigureAwait(false); }
        finally { _gate.Release(); _gate.Dispose(); }
    }

    private void AbortUnderlyingPipe()
    {
        var pipe = Interlocked.Exchange(ref _pipe, null);
        if (pipe is not null)
        {
            try { pipe.Dispose(); } catch { /* best-effort abort */ }
        }
    }

    private async ValueTask DisposeStreamsAsync()
    {
        var writer = _writer; _writer = null;
        var reader = _reader; _reader = null;
        var pipe   = Interlocked.Exchange(ref _pipe, null);
        if (writer is not null) { try { await writer.DisposeAsync().ConfigureAwait(false); } catch { } }
        if (reader is not null) { try { reader.Dispose(); } catch { } }
        if (pipe   is not null) { try { await pipe.DisposeAsync().ConfigureAwait(false); } catch { } }
    }
}

public sealed class PipeProtocolException : Exception
{
    public PipeProtocolException(string message) : base(message) { }
    public PipeProtocolException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Thrown when the named pipe is detected to be gone mid-request (target
/// process exited, server handle closed). The corresponding
/// <see cref="PipeClient.Disconnected"/> event fires once before the
/// exception surfaces; subscribers should reset UI state.
/// </summary>
public sealed class PipeDisconnectedException : Exception
{
    public PipeDisconnectedException(string reason) : base(reason) { }
    public PipeDisconnectedException(string reason, Exception inner) : base(reason, inner) { }
}

/// <summary>
/// Payload for <see cref="PipeClient.Disconnected"/>: human-readable
/// reason captured at detection time.
/// </summary>
public sealed class PipeDisconnectedInfo
{
    public PipeDisconnectedInfo(string reason) { Reason = reason; }
    public string Reason { get; }
}

/// <summary>The caller cancelled while the server was answering. <see cref="Reply"/> is the
/// envelope that arrived.</summary>
public sealed class CancelledAfterReplyException(object reply, CancellationToken token)
    : OperationCanceledException(token)
{
    public object Reply { get; } = reply;
}
