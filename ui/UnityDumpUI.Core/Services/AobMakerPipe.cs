// AobMakerPipe.cs — transport for AOBMaker's named pipes (CE plugin and
// standalone app).
//
// Wire format: 4-byte little-endian uint32 length prefix + UTF-8 JSON payload,
// one request and one reply per connection. Each server has ONE pipe instance.
//
// An exchange is only reachable through a Lease, and a Lease holds the gate, so
// two requests of this process can never overlap. The stream is local to its
// exchange: nothing else can dispose it while a reply is still on its way.

using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Services;

/// <summary>Why an exchange produced no reply.</summary>
internal enum AobMakerPipeFailure
{
    None,
    /// <summary>No server on the pipe.</summary>
    Absent,
    /// <summary>The pipe exists, but another client holds its single instance.</summary>
    Busy,
    /// <summary>Windows refused the connection.</summary>
    AccessDenied,
    /// <summary>The request is over the message limit; nothing was sent.</summary>
    TooLarge,
    /// <summary>No reply within the deadline.</summary>
    TimedOut,
    /// <summary>The connection ended, or the reply was not a frame.</summary>
    NoReply,
    /// <summary>The caller gave up.</summary>
    Cancelled,
}

/// <param name="Payload">The reply's JSON bytes; null when <paramref name="Failure"/> is set.</param>
/// <param name="Delivered">The whole request reached the pipe, so the server may
/// have acted on it even though no reply came.</param>
internal readonly record struct AobMakerPipeReply(
    byte[]? Payload, AobMakerPipeFailure Failure, string? Detail, bool Delivered);

internal sealed class AobMakerPipe : IDisposable
{
    internal const int MaxMessageSize = 10 * 1024 * 1024;
    internal const int DefaultConnectTimeoutMs = 1500;

    private readonly string _pipeName;
    private readonly int _connectTimeoutMs;
    private readonly Func<string, bool> _pipeExists;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private int _disposed;
    private volatile bool _isAvailable;

    internal AobMakerPipe(string pipeName, int connectTimeoutMs = DefaultConnectTimeoutMs,
                          Func<string, bool>? pipeExists = null)
    {
        _pipeName = pipeName;
        _connectTimeoutMs = connectTimeoutMs;
        _pipeExists = pipeExists ?? PipeExists;
    }

    internal bool IsAvailable => _isAvailable;

    /// <summary>Whether a server of this name is running, busy or not. Never connects.</summary>
    internal bool Exists => _pipeExists(_pipeName);

    /// <summary>Fires once per <see cref="IsAvailable"/> transition; the argument is the new value.</summary>
    internal event Action<bool>? AvailabilityChanged;

    /// <summary>Wait for the pipe to be free of this process's other requests.
    /// Null when the caller gave up (or the pipe was disposed) while waiting.</summary>
    internal async Task<Lease?> EnterAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        try
        {
            await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        return new Lease(this);
    }

    /// <summary>One request on its own connection, under its own lease.</summary>
    internal async Task<AobMakerPipeReply> ExchangeAsync(byte[] payload, int timeoutMs, CancellationToken ct)
    {
        using Lease? lease = await EnterAsync(ct).ConfigureAwait(false);
        return lease is null
            ? new AobMakerPipeReply(null, AobMakerPipeFailure.Cancelled, null, Delivered: false)
            : await lease.ExchangeAsync(payload, timeoutMs, ct).ConfigureAwait(false);
    }

    /// <summary>Connect and disconnect at once, to refresh <see cref="IsAvailable"/>.
    /// A busy pipe counts as available: its server is running.</summary>
    internal async Task<AobMakerPipeFailure> ProbeAsync(CancellationToken ct)
    {
        using Lease? lease = await EnterAsync(ct).ConfigureAwait(false);
        return lease is null
            ? AobMakerPipeFailure.Cancelled
            : await lease.ProbeAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Does any instance of this pipe exist, busy or not? Waiting for a free
    /// instance does not open it, so this cannot take the server's single one. The list of
    /// <c>\\.\pipe\</c> is no way to ask: it skips names while other pipes close. False
    /// when it cannot be told.</summary>
    internal static bool PipeExists(string name) =>
        WaitNamedPipe(@"\\.\pipe\" + name, ShortestWaitMs)
        || System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == ErrorSemTimeout;

    private const uint ShortestWaitMs  = 1;     // 0 is the wait the server chose
    private const int  ErrorSemTimeout = 121;   // the pipe is there, without a free instance

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", SetLastError = true,
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool WaitNamedPipe(string name, uint timeoutMs);

    private void SetAvailable(bool value)
    {
        if (_isAvailable == value) return;
        _isAvailable = value;
        AvailabilityChanged?.Invoke(value);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // The gate and the token source stay undisposed: a request that is still
        // unwinding releases the one and reads the other.
        _shutdown.Cancel();
    }

    /// <summary>The right to use the pipe. Disposing it lets the next request in.</summary>
    internal sealed class Lease : IDisposable
    {
        private AobMakerPipe? _owner;

        internal Lease(AobMakerPipe owner) => _owner = owner;

        private AobMakerPipe Owner => _owner ?? throw new ObjectDisposedException(nameof(Lease));

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?._gate.Release();

        internal async Task<AobMakerPipeFailure> ProbeAsync(CancellationToken ct)
        {
            AobMakerPipe owner = Owner;
            using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(ct, owner._shutdown.Token);
            await using var pipe = owner.NewStream();
            var (failure, _) = await owner.ConnectAsync(pipe, giveUp.Token).ConfigureAwait(false);
            if (failure == AobMakerPipeFailure.None) owner.SetAvailable(true);
            return failure;
        }

        /// <summary>The process that serves the pipe; null when it cannot be told.
        /// Connects and sends nothing.</summary>
        internal async Task<uint?> ServerProcessIdAsync(CancellationToken ct)
        {
            AobMakerPipe owner = Owner;
            using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(ct, owner._shutdown.Token);
            await using var pipe = owner.NewStream();
            var (failure, _) = await owner.ConnectAsync(pipe, giveUp.Token).ConfigureAwait(false);
            if (failure != AobMakerPipeFailure.None) return null;
            owner.SetAvailable(true);
            return PipeClient.ServerProcessId(pipe);
        }

        /// <param name="timeoutMs">Deadline for sending the request and reading the
        /// reply together; the connect has its own.</param>
        internal async Task<AobMakerPipeReply> ExchangeAsync(byte[] payload, int timeoutMs, CancellationToken ct)
        {
            AobMakerPipe owner = Owner;
            if (payload.Length > MaxMessageSize)
                return new AobMakerPipeReply(null, AobMakerPipeFailure.TooLarge,
                    $"the request is {payload.Length:N0} bytes and AOBMaker takes at most {MaxMessageSize:N0}",
                    Delivered: false);

            using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(ct, owner._shutdown.Token);
            await using var pipe = owner.NewStream();
            var (failure, detail) = await owner.ConnectAsync(pipe, giveUp.Token).ConfigureAwait(false);
            if (failure != AobMakerPipeFailure.None)
                return new AobMakerPipeReply(null, failure, detail, Delivered: false);

            bool delivered = false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(giveUp.Token);
            deadline.CancelAfter(timeoutMs);
            try
            {
                await pipe.WriteAsync(BitConverter.GetBytes((uint)payload.Length), deadline.Token).ConfigureAwait(false);
                await pipe.WriteAsync(payload, deadline.Token).ConfigureAwait(false);
                delivered = true;
                await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);

                byte[]? reply = await ReadFrameAsync(pipe, deadline.Token).ConfigureAwait(false);
                owner.SetAvailable(reply is not null);
                return reply is null
                    ? new AobMakerPipeReply(null, AobMakerPipeFailure.NoReply, null, delivered)
                    : new AobMakerPipeReply(reply, AobMakerPipeFailure.None, null, delivered);
            }
            catch (OperationCanceledException)
            {
                return new AobMakerPipeReply(null,
                    giveUp.IsCancellationRequested ? AobMakerPipeFailure.Cancelled : AobMakerPipeFailure.TimedOut,
                    null, delivered);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                owner.SetAvailable(false);
                return new AobMakerPipeReply(null, AobMakerPipeFailure.NoReply, ex.Message, delivered);
            }
        }
    }

    private NamedPipeClientStream NewStream() =>
        new(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

    private async Task<(AobMakerPipeFailure Failure, string? Detail)> ConnectAsync(
        NamedPipeClientStream pipe, CancellationToken ct)
    {
        try
        {
            await pipe.ConnectAsync(_connectTimeoutMs, ct).ConfigureAwait(false);
            return (AobMakerPipeFailure.None, null);
        }
        catch (OperationCanceledException)
        {
            return (AobMakerPipeFailure.Cancelled, null);
        }
        catch (TimeoutException)
        {
            // The connect waits for a FREE instance, so a pipe that another client
            // holds times out exactly like one that does not exist.
            bool busy = _pipeExists(_pipeName);
            SetAvailable(busy);
            return (busy ? AobMakerPipeFailure.Busy : AobMakerPipeFailure.Absent, null);
        }
        catch (UnauthorizedAccessException ex)
        {
            SetAvailable(false);
            return (AobMakerPipeFailure.AccessDenied, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            SetAvailable(false);
            return (AobMakerPipeFailure.Absent, ex.Message);
        }
    }

    private static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        byte[] prefix = new byte[4];
        if (!await ReadFullyAsync(stream, prefix, ct).ConfigureAwait(false)) return null;
        uint length = BitConverter.ToUInt32(prefix, 0);
        if (length == 0 || length > MaxMessageSize) return null;
        byte[] payload = new byte[length];
        return await ReadFullyAsync(stream, payload, ct).ConfigureAwait(false) ? payload : null;
    }

    private static async Task<bool> ReadFullyAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0) return false;
            total += read;
        }
        return true;
    }
}
